using System.IO.Enumeration;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Indexação por varredura de diretórios (usada em FAT/exFAT/ReFS/rede ou sem privilégio de administrador).
/// Percorre a árvore nível a nível, com as pastas de cada nível lidas em paralelo.
/// </summary>
public static class DirectoryScanner
{
    private readonly record struct Child(string Name, EntryFlags Flags, long Size, long Modified, long Created);

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
    };

    public static VolumeIndex Scan(string root, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
    {
        var vol = new VolumeIndex(root, VolumeMode.Scan, capacity: 1 << 18);
        ScanInto(vol, vol.Root, VolumeIndex.RootSlot, excludedFolders, ct, progress);
        return vol;
    }

    /// <summary>Varre <paramref name="path"/> e adiciona o conteúdo como filhos de <paramref name="slot"/>. Requer lock de escrita se o volume já estiver publicado.</summary>
    public static void ScanInto(VolumeIndex vol, string path, int slot, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
    {
        var excluded = new HashSet<string>((excludedFolders ?? Array.Empty<string>()).Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var level = new List<(string path, int slot)> { (path, slot) };
        int count = 0;

        while (level.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var results = new List<Child>?[level.Count];
            Parallel.For(0, level.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) },
                i => results[i] = ReadChildren(level[i].path));

            var next = new List<(string, int)>();
            for (int i = 0; i < level.Count; i++)
            {
                var children = results[i];
                if (children == null) continue;
                var (parentPath, parentSlot) = level[i];
                foreach (var c in children)
                {
                    int s = vol.Add((ulong)vol.Count, parentSlot, c.Name, c.Flags, c.Size, c.Modified, c.Created);
                    count++;
                    if ((c.Flags & EntryFlags.Directory) != 0 && (c.Flags & EntryFlags.ReparsePoint) == 0)
                    {
                        string childPath = VolumeIndex.Combine(parentPath, c.Name);
                        if (!excluded.Contains(Normalize(childPath))) next.Add((childPath, s));
                    }
                }
            }
            progress?.Report(count);
            level = next;
        }
    }

    private static List<Child>? ReadChildren(string path)
    {
        try
        {
            var e = new FileSystemEnumerable<Child>(path, (ref FileSystemEntry entry) =>
            {
                var a = entry.Attributes;
                var f = EntryFlags.None;
                if (entry.IsDirectory) f |= EntryFlags.Directory;
                if ((a & FileAttributes.Hidden) != 0) f |= EntryFlags.Hidden;
                if ((a & FileAttributes.System) != 0) f |= EntryFlags.System;
                if ((a & FileAttributes.ReparsePoint) != 0) f |= EntryFlags.ReparsePoint;
                return new Child(entry.FileName.ToString(), f,
                    entry.IsDirectory ? -1 : entry.Length,
                    Ft(entry.LastWriteTimeUtc), Ft(entry.CreationTimeUtc));
            }, Options);
            return e.ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static long Ft(DateTimeOffset d)
    {
        try { return d.Year < 1602 ? 0 : d.UtcDateTime.ToFileTimeUtc(); }
        catch { return 0; }
    }

    private static string Normalize(string p) => p.TrimEnd('\\', '/');
}
