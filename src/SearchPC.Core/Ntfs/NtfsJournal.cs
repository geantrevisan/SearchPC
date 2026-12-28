using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using SearchPC.Core.Indexing;
using static SearchPC.Core.Ntfs.NativeMethods;

namespace SearchPC.Core.Ntfs;

public readonly record struct UsnJournalInfo(ulong JournalId, long FirstUsn, long NextUsn, long LowestValidUsn);

public readonly record struct UsnRecord(ulong FileId, ulong ParentId, long Usn, uint Reason, uint Attributes, string Name)
{
    public bool IsDirectory => (Attributes & 0x10) != 0;

    public static EntryFlags ToFlags(uint attrs)
    {
        var f = EntryFlags.None;
        if ((attrs & 0x10) != 0) f |= EntryFlags.Directory;
        if ((attrs & 0x2) != 0) f |= EntryFlags.Hidden;
        if ((attrs & 0x4) != 0) f |= EntryFlags.System;
        if ((attrs & 0x400) != 0) f |= EntryFlags.ReparsePoint;
        return f;
    }
}

public sealed class JournalResetException : Exception
{
    public JournalResetException(string message) : base(message) { }
}

/// <summary>
/// Acesso de baixo nível a um volume NTFS: enumera a MFT inteira pelo FSCTL_ENUM_USN_DATA
/// (mesma técnica do Everything — milhões de arquivos em segundos) e lê o USN Journal para
/// acompanhar criações, exclusões e renomeações em tempo real. Requer administrador.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NtfsJournal : IDisposable
{
    private readonly SafeFileHandle _volume;
    // reaproveitados: o journal é lido duas vezes por segundo, sempre pela mesma thread
    private readonly byte[] _readInput = new byte[40];
    private readonly byte[] _readOutput = new byte[1 << 16];
    public string Root { get; }

    private NtfsJournal(string root, SafeFileHandle handle)
    {
        Root = root;
        _volume = handle;
    }

    /// <param name="root">Ex.: "C:\"</param>
    public static NtfsJournal Open(string root)
    {
        string device = @"\\.\" + root.TrimEnd('\\');
        var h = CreateFileW(device, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            throw new Win32Exception(err, $"Não foi possível abrir o volume {device} (execute como administrador).");
        }
        return new NtfsJournal(root.EndsWith('\\') ? root : root + "\\", h);
    }

    public UsnJournalInfo QueryOrCreate()
    {
        var output = new byte[80];
        if (!DeviceIoControl(_volume, FSCTL_QUERY_USN_JOURNAL, null, 0, output, output.Length, out _, IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_JOURNAL_NOT_ACTIVE && err != ERROR_JOURNAL_DELETE_IN_PROGRESS) throw new Win32Exception(err);
            // CREATE_USN_JOURNAL_DATA: MaximumSize, AllocationDelta (mesmos padrões do Everything: 32 MB / 4 MB)
            var create = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(create, 32UL * 1024 * 1024);
            BinaryPrimitives.WriteUInt64LittleEndian(create.AsSpan(8), 4UL * 1024 * 1024);
            if (!DeviceIoControl(_volume, FSCTL_CREATE_USN_JOURNAL, create, create.Length, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Falha ao criar o USN Journal.");
            if (!DeviceIoControl(_volume, FSCTL_QUERY_USN_JOURNAL, null, 0, output, output.Length, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return new UsnJournalInfo(
            BinaryPrimitives.ReadUInt64LittleEndian(output),
            BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(8)),
            BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(16)),
            BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(24)));
    }

    /// <summary>FRN da pasta raiz do volume.</summary>
    public ulong GetRootId()
    {
        using var h = CreateFileW(Root, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid || !GetFileInformationByHandle(h, out var info))
            return 0x0005000000000005UL; // FRN padrão da raiz no NTFS
        return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
    }

    /// <summary>Enumera todos os arquivos e pastas da MFT.</summary>
    public VolumeIndex Enumerate(UsnJournalInfo journal, CancellationToken ct, IProgress<int>? progress = null)
    {
        var vol = new VolumeIndex(Root, VolumeMode.Ntfs, capacity: 1 << 20, trackIds: true);
        vol.SetRootId(GetRootId());

        // MFT_ENUM_DATA_V0: StartFileReferenceNumber, LowUsn, HighUsn
        var input = new byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), journal.NextUsn);
        var output = new byte[1 << 20];
        int count = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!DeviceIoControl(_volume, FSCTL_ENUM_USN_DATA, input, input.Length, output, output.Length, out int returned, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_HANDLE_EOF) break;
                throw new Win32Exception(err, "FSCTL_ENUM_USN_DATA falhou.");
            }
            if (returned <= 8) break;

            ulong next = BinaryPrimitives.ReadUInt64LittleEndian(output);
            int offset = 8;
            while (offset < returned)
            {
                if (!TryParseRecord(output.AsSpan(offset, returned - offset), out var rec, out int len)) break;
                offset += len;
                if (rec.Name is null || rec.FileId == vol.RootId) continue;
                vol.AddPending(rec.FileId, rec.ParentId, rec.Name, ToFlags(rec.Attributes));
                count++;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(input, next);
            progress?.Report(count);
        }

        vol.ResolvePendingParents();
        vol.TrimExcess();
        vol.JournalId = journal.JournalId;
        vol.NextUsn = journal.NextUsn;
        return vol;
    }

    /// <summary>
    /// Lê as alterações do journal a partir de <paramref name="startUsn"/>.
    /// Lança <see cref="JournalResetException"/> se o journal foi recriado ou as entradas já foram descartadas.
    /// </summary>
    public List<UsnRecord> ReadChanges(ulong journalId, ref long startUsn, int maxRecords = 200_000)
    {
        var list = new List<UsnRecord>();
        // READ_USN_JOURNAL_DATA_V0: StartUsn, ReasonMask, ReturnOnlyOnClose, Timeout, BytesToWaitFor, UsnJournalID
        var input = _readInput;
        var output = _readOutput;

        while (list.Count < maxRecords)
        {
            BinaryPrimitives.WriteInt64LittleEndian(input, startUsn);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), 0xFFFFFFFF);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(12), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(16), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(24), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), journalId);

            if (!DeviceIoControl(_volume, FSCTL_READ_USN_JOURNAL, input, input.Length, output, output.Length, out int returned, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err is ERROR_JOURNAL_ENTRY_DELETED or ERROR_JOURNAL_NOT_ACTIVE or ERROR_JOURNAL_DELETE_IN_PROGRESS or ERROR_INVALID_PARAMETER)
                    throw new JournalResetException($"USN Journal reiniciado ({err}).");
                throw new Win32Exception(err, "FSCTL_READ_USN_JOURNAL falhou.");
            }
            if (returned < 8) break;
            long next = BinaryPrimitives.ReadInt64LittleEndian(output);
            int offset = 8;
            while (offset < returned)
            {
                if (!TryParseRecord(output.AsSpan(offset, returned - offset), out var rec, out int len)) break;
                offset += len;
                if (rec.Name is not null) list.Add(rec);
            }
            bool progressed = next != startUsn;
            startUsn = next;
            if (returned <= 8 || !progressed) break;
        }
        return list;
    }

    internal static bool TryParseRecord(ReadOnlySpan<byte> span, out UsnRecord rec, out int length)
    {
        rec = default;
        length = 0;
        if (span.Length < 60) return false;
        length = (int)BinaryPrimitives.ReadUInt32LittleEndian(span);
        if (length < 60 || length > span.Length) return false;
        ushort major = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);

        ulong fileId, parentId;
        long usn;
        uint reason, attrs;
        int nameLen, nameOff;
        if (major == 2)
        {
            fileId = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
            parentId = BinaryPrimitives.ReadUInt64LittleEndian(span[16..]);
            usn = BinaryPrimitives.ReadInt64LittleEndian(span[24..]);
            reason = BinaryPrimitives.ReadUInt32LittleEndian(span[40..]);
            attrs = BinaryPrimitives.ReadUInt32LittleEndian(span[52..]);
            nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span[56..]);
            nameOff = BinaryPrimitives.ReadUInt16LittleEndian(span[58..]);
        }
        else if (major == 3)
        {
            // FILE_ID_128: no NTFS os 64 bits baixos são o FRN
            fileId = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
            parentId = BinaryPrimitives.ReadUInt64LittleEndian(span[24..]);
            usn = BinaryPrimitives.ReadInt64LittleEndian(span[40..]);
            reason = BinaryPrimitives.ReadUInt32LittleEndian(span[56..]);
            attrs = BinaryPrimitives.ReadUInt32LittleEndian(span[68..]);
            nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span[72..]);
            nameOff = BinaryPrimitives.ReadUInt16LittleEndian(span[74..]);
        }
        else
        {
            return true; // versão desconhecida: pula o registro
        }

        if (nameOff + nameLen > length) return true;
        string name = new string(MemoryMarshal.Cast<byte, char>(span.Slice(nameOff, nameLen)));
        rec = new UsnRecord(fileId, parentId, usn, reason, attrs, name);
        return true;
    }

    public static EntryFlags ToFlags(uint attrs) => UsnRecord.ToFlags(attrs);

    public void Dispose() => _volume.Dispose();
}
