using System.Runtime.InteropServices;
using System.Text;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Persistência do índice em disco (equivalente ao Everything.db): permite abrir o programa
/// instantaneamente e, no NTFS, recuperar só as mudanças desde o último fechamento pelo USN Journal.
/// Formato 3: uma coluna por campo e cada nome distinto uma vez, já em ordem alfabética.
/// </summary>
public static class IndexStore
{
    private const string Magic = "SPCIDX";
    private const int FormatVersion = 3;
    private const int EndMark = 0x51DEC0DE;

    public static void Save(IEnumerable<VolumeIndex> volumes, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var w = new BinaryWriter(fs, Encoding.UTF8))
        {
            var list = volumes.ToList();
            w.Write(Magic);
            w.Write(FormatVersion);
            w.Write(list.Count);
            foreach (var v in list) WriteVolume(w, v);
            w.Write(EndMark);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteVolume(BinaryWriter w, VolumeIndex v)
    {
        var sorted = v.NameTable.Sorted(); // fora do lock: pode demorar na primeira vez
        int live = 0;
        ulong rootId, journal;
        long usn;
        bool metadata;
        int[] parents, names;
        EntryFlags[] flags;
        long[] sizes, modified, created;
        ulong[]? ids;

        // com o lock só copia a memória; a gravação em disco não segura pesquisas nem o monitoramento
        v.Lock.EnterReadLock();
        try
        {
            int n = v.Count;
            (rootId, journal, usn, metadata) = (v.RootId, v.JournalId, v.NextUsn, v.MetadataComplete);
            var map = new int[n]; // compacta: remove entradas excluídas e remapeia os pais
            for (int i = 0; i < n; i++) map[i] = v.IsDeleted(i) ? -1 : live++;
            parents = new int[live];
            for (int i = 1; i < n; i++)
            {
                if (map[i] < 0) continue;
                int p = v.Parents[i];
                parents[map[i]] = p >= 0 && p < n && map[p] >= 0 ? map[p] : 0;
            }
            T[] Column<T>(T[] source)
            {
                if (live == n) return source.AsSpan(0, n).ToArray();
                var c = new T[live];
                for (int i = 0; i < n; i++) if (map[i] >= 0) c[map[i]] = source[i];
                return c;
            }
            names = Column(v.NameIds);
            flags = Column(v.Flags);
            sizes = Column(v.Sizes);
            modified = Column(v.Modified);
            created = Column(v.Created);
            ids = v.Ids != null ? Column(v.Ids) : null;
        }
        finally { v.Lock.ExitReadLock(); }

        // nomes em uso, na ordem alfabética; os criados depois de "sorted" vão para o fim
        int nameCount = Math.Max(sorted.Length, names.Max() + 1);
        var used = new bool[nameCount];
        foreach (int id in names) used[id] = true;
        var newId = new int[nameCount];
        var order = new List<int>(nameCount);
        foreach (int id in sorted) if (used[id]) { newId[id] = order.Count; order.Add(id); }
        for (int id = sorted.Length; id < nameCount; id++) if (used[id]) { newId[id] = order.Count; order.Add(id); }
        for (int i = 0; i < names.Length; i++) names[i] = newId[names[i]];

        w.Write(v.Root);
        w.Write((byte)v.Mode);
        w.Write(ids != null);
        w.Write(rootId);
        w.Write(journal);
        w.Write(usn);
        w.Write(metadata);
        w.Write(live);
        w.Write(order.Count);
        var lengths = new int[order.Count];
        long chars = 0;
        for (int i = 0; i < lengths.Length; i++) chars += lengths[i] = v.NameTable[order[i]].Length;
        w.Write(chars);
        Write(w, lengths);
        var buffer = new char[1 << 15];
        int at = 0;
        foreach (int id in order)
        {
            string name = v.NameTable[id];
            if (at + name.Length > buffer.Length) { Write(w, buffer.AsSpan(0, at)); at = 0; }
            if (name.Length > buffer.Length) { Write(w, name.AsSpan()); continue; }
            name.CopyTo(buffer.AsSpan(at));
            at += name.Length;
        }
        Write(w, buffer.AsSpan(0, at));
        Write(w, parents);
        Write(w, names);
        w.Write(MemoryMarshal.AsBytes(flags.AsSpan()));
        Write(w, sizes);
        Write(w, modified);
        Write(w, created);
        if (ids != null) Write(w, ids);
    }

    private static void Write<T>(BinaryWriter w, T[] data) where T : unmanaged => w.Write(MemoryMarshal.AsBytes(data.AsSpan()));
    private static void Write(BinaryWriter w, ReadOnlySpan<char> data) => w.Write(MemoryMarshal.AsBytes(data));

    public static List<VolumeIndex> Load(string path)
    {
        var result = new List<VolumeIndex>();
        if (!File.Exists(path)) return result;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        using var r = new BinaryReader(fs, Encoding.UTF8);
        if (r.ReadString() != Magic) return result;
        int version = r.ReadInt32();
        if (version is not (2 or FormatVersion)) return result;
        int count = r.ReadInt32();
        for (int k = 0; k < count; k++) result.Add(version == 2 ? ReadVolumeV2(r) : ReadVolume(r, fs));
        if (version == FormatVersion && r.ReadInt32() != EndMark) throw new InvalidDataException("arquivo truncado");
        return result;
    }

    private static VolumeIndex ReadVolume(BinaryReader r, FileStream fs)
    {
        string root = r.ReadString();
        var mode = (VolumeMode)r.ReadByte();
        bool tracks = r.ReadBoolean();
        ulong rootId = r.ReadUInt64();
        ulong journal = r.ReadUInt64();
        long nextUsn = r.ReadInt64();
        bool metadata = r.ReadBoolean();
        int live = r.ReadInt32();
        int nameCount = r.ReadInt32();
        long chars = r.ReadInt64();
        // tamanhos conferidos antes de alocar: um arquivo corrompido não pode pedir gigabytes
        long need = nameCount * 4L + chars * 2 + live * (4L + 4 + 1 + 8 + 8 + 8 + (tracks ? 8 : 0));
        if (live < 1 || nameCount < 1 || chars < 0 || need > fs.Length - fs.Position) throw new InvalidDataException("arquivo truncado");

        var lengths = Read<int>(r, nameCount, nameCount);
        var table = new NameTable(nameCount + 1024);
        var buffer = new char[1 << 15];
        int at = 0, have = 0;
        long left = chars;
        foreach (int len in lengths)
        {
            if (len < 0 || len > have - at + left) throw new InvalidDataException("nomes inválidos");
            if (len > have - at)
            {
                // traz mais texto, mantendo o pedaço que sobrou
                var rest = buffer.AsSpan(at, have - at);
                var target = len > buffer.Length ? new char[len] : buffer;
                rest.CopyTo(target);
                have -= at;
                at = 0;
                buffer = target;
                int more = (int)Math.Min(left, buffer.Length - have);
                r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(buffer.AsSpan(have, more)));
                have += more;
                left -= more;
            }
            table.Append(new string(buffer, at, len));
            at += len;
        }
        table.MarkSorted();

        int capacity = live + 1024;
        var parents = Read<int>(r, live, capacity);
        var names = Read<int>(r, live, capacity);
        var flags = Read<EntryFlags>(r, live, capacity);
        var sizes = Read<long>(r, live, capacity);
        var modified = Read<long>(r, live, capacity);
        var created = Read<long>(r, live, capacity);
        var ids = tracks ? Read<ulong>(r, live, capacity) : null;
        parents[0] = -1;
        for (int i = 0; i < live; i++)
            if ((uint)names[i] >= (uint)nameCount || (i > 0 && (uint)parents[i] >= (uint)live)) throw new InvalidDataException("referências inválidas");
        if (ids != null) ids[0] = rootId;
        return new VolumeIndex(root, mode, live, table, names, parents, flags, sizes, modified, created, ids)
        {
            JournalId = journal, NextUsn = nextUsn, MetadataComplete = metadata,
        };
    }

    private static T[] Read<T>(BinaryReader r, int count, int capacity) where T : unmanaged
    {
        var a = new T[capacity];
        r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(a.AsSpan(0, count)));
        return a;
    }

    /// <summary>Índices gravados até a versão 1.1.x, um item por vez: lidos para não reindexar o disco ao atualizar.</summary>
    private static VolumeIndex ReadVolumeV2(BinaryReader r)
    {
        string root = r.ReadString();
        var mode = (VolumeMode)r.ReadByte();
        bool tracks = r.ReadBoolean();
        ulong rootId = r.ReadUInt64();
        ulong journal = r.ReadUInt64();
        long nextUsn = r.ReadInt64();
        bool metadata = r.ReadBoolean();
        int live = r.ReadInt32();
        var v = new VolumeIndex(root, mode, capacity: live + 1024, trackIds: tracks);
        if (tracks) v.SetRootId(rootId);
        for (int i = 1; i < live; i++)
        {
            ulong id = r.ReadUInt64();
            int parent = r.ReadInt32();
            var flags = (EntryFlags)r.ReadByte();
            long size = r.ReadInt64(), modified = r.ReadInt64(), created = r.ReadInt64();
            string name = r.ReadString();
            if ((uint)parent >= (uint)live) throw new InvalidDataException("referências inválidas");
            v.Add(id, parent, name, flags, size, modified, created);
        }
        v.BreakCycles();
        v.JournalId = journal;
        v.NextUsn = nextUsn;
        v.MetadataComplete = metadata;
        return v;
    }
}
