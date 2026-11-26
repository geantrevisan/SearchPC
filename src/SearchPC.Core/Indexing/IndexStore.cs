using System.Text;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Persistência do índice em disco (equivalente ao Everything.db): permite abrir o programa
/// instantaneamente e, no NTFS, recuperar só as mudanças desde o último fechamento pelo USN Journal.
/// </summary>
public static class IndexStore
{
    private const string Magic = "SPCIDX";
    private const int FormatVersion = 2;

    public static void Save(IEnumerable<VolumeIndex> volumes, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        using (var w = new BinaryWriter(fs, Encoding.UTF8))
        {
            var list = volumes.ToList();
            w.Write(Magic);
            w.Write(FormatVersion);
            w.Write(list.Count);
            foreach (var v in list)
            {
                v.Lock.EnterReadLock();
                try { WriteVolume(w, v); }
                finally { v.Lock.ExitReadLock(); }
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteVolume(BinaryWriter w, VolumeIndex v)
    {
        int n = v.Count;
        // compacta: remove entradas excluídas e remapeia os pais
        var map = new int[n];
        int live = 0;
        for (int i = 0; i < n; i++) map[i] = v.IsDeleted(i) ? -1 : live++;

        w.Write(v.Root);
        w.Write((byte)v.Mode);
        w.Write(v.TracksIds);
        w.Write(v.RootId);
        w.Write(v.JournalId);
        w.Write(v.NextUsn);
        w.Write(v.MetadataComplete);
        w.Write(live);
        for (int i = 1; i < n; i++)
        {
            if (map[i] < 0) continue;
            int p = v.Parents[i];
            int np = p >= 0 && p < n && map[p] >= 0 ? map[p] : 0;
            w.Write(v.Id(i));
            w.Write(np);
            w.Write((byte)v.Flags[i]);
            w.Write(v.Sizes[i]);
            w.Write(v.Modified[i]);
            w.Write(v.Created[i]);
            w.Write(v.Names[i]);
        }
    }

    public static List<VolumeIndex> Load(string path)
    {
        var result = new List<VolumeIndex>();
        if (!File.Exists(path)) return result;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var r = new BinaryReader(fs, Encoding.UTF8);
        if (r.ReadString() != Magic || r.ReadInt32() != FormatVersion) return result;
        var names = new NamePool(); // nomes repetidos (index.js, README.md…) viram uma única string
        int count = r.ReadInt32();
        for (int k = 0; k < count; k++)
        {
            string root = r.ReadString();
            var mode = (VolumeMode)r.ReadByte();
            bool tracks = r.ReadBoolean();
            ulong rootId = r.ReadUInt64();
            ulong journal = r.ReadUInt64();
            long nextUsn = r.ReadInt64();
            bool metaComplete = r.ReadBoolean();
            int live = r.ReadInt32();

            var v = new VolumeIndex(root, mode, capacity: live + 1024, trackIds: tracks);
            if (tracks) v.SetRootId(rootId);
            for (int i = 1; i < live; i++)
            {
                ulong id = r.ReadUInt64();
                int parent = r.ReadInt32();
                var flags = (EntryFlags)r.ReadByte();
                long size = r.ReadInt64();
                long mt = r.ReadInt64();
                long ct = r.ReadInt64();
                string name = names.Intern(r.ReadString());
                v.Add(id, parent, name, flags, size, mt, ct);
            }
            v.JournalId = journal;
            v.NextUsn = nextUsn;
            v.MetadataComplete = metaComplete;
            result.Add(v);
        }
        return result;
    }
}
