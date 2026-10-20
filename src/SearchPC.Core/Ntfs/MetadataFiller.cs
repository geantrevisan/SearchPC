using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SearchPC.Core.Indexing;
using static SearchPC.Core.Ntfs.NativeMethods;

namespace SearchPC.Core.Ntfs;

/// <summary>
/// A enumeração da MFT pelo USN não traz tamanho nem datas. Este passo em segundo plano lê cada pasta com
/// GetFileInformationByHandleEx(FileIdBothDirectoryInfo), que devolve FRN + tamanho + datas de todos os filhos
/// numa única chamada, e grava os valores no índice casando pelo FRN.
/// </summary>
[SupportedOSPlatform("windows")]
public static class MetadataFiller
{
    private readonly record struct Meta(ulong Id, long Size, long Modified, long Created);

    public static void Fill(VolumeIndex vol, CancellationToken ct, IProgress<(int done, int total)>? progress = null)
    {
        List<(int slot, string path)> dirs;
        vol.Lock.EnterReadLock();
        try
        {
            dirs = vol.DirectorySlots().Select(s => (s, vol.GetDirectoryPath(s))).ToList();
        }
        finally { vol.Lock.ExitReadLock(); }

        int done = 0;
        Parallel.ForEach(dirs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, () => new byte[64 * 1024], (d, _, buffer) =>
        {
            var metas = ReadDirectory(d.path, buffer);
            if (metas.Count > 0)
            {
                vol.Lock.EnterReadLock();
                try
                {
                    foreach (var m in metas)
                        if (vol.TryGetSlot(m.Id, out int slot)) vol.SetMetadata(slot, m.Size, m.Modified, m.Created);
                }
                finally { vol.Lock.ExitReadLock(); }
            }
            int n = Interlocked.Increment(ref done);
            if ((n & 1023) == 0) progress?.Report((n, dirs.Count));
            return buffer;
        }, _ => { });
        vol.MetadataComplete = true;
        progress?.Report((dirs.Count, dirs.Count));
    }

    private static List<Meta> ReadDirectory(string path, byte[] buffer)
    {
        var list = new List<Meta>();
        string p = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
        using var h = CreateFileW(p, FILE_LIST_DIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid) return list;

        int infoClass = FileIdBothDirectoryRestartInfo;
        while (GetFileInformationByHandleEx(h, infoClass, buffer, buffer.Length))
        {
            infoClass = FileIdBothDirectoryInfo;
            int offset = 0;
            while (true)
            {
                var e = buffer.AsSpan(offset);
                int next = (int)BinaryPrimitives.ReadUInt32LittleEndian(e);
                long created = BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
                long written = BinaryPrimitives.ReadInt64LittleEndian(e[24..]);
                long size = BinaryPrimitives.ReadInt64LittleEndian(e[40..]);
                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(e[96..]);
                int nameLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(e[60..]);
                bool dot = nameLen <= 4 && IsDotEntry(MemoryMarshal.Cast<byte, char>(e.Slice(104, nameLen)));
                if (!dot) list.Add(new Meta(id, size, written, created));
                if (next == 0) break;
                offset += next;
            }
        }
        return list;
    }

    private static bool IsDotEntry(ReadOnlySpan<char> name) => name is "." or "..";
}
