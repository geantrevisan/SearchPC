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

    /// <summary>Pastas lidas em paralelo por lote: limita a memória temporária e o tempo com o lock de escrita.</summary>
    private const int Batch = 2048;

    private static ParallelOptions Parallelism(CancellationToken ct)
        => new() { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };

    public static VolumeIndex Scan(string root, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
    {
        var vol = new VolumeIndex(root, VolumeMode.Scan, capacity: 1 << 18);
        ScanInto(vol, vol.Root, VolumeIndex.RootSlot, excludedFolders, ct, progress, new NamePool());
        return vol;
    }

    /// <summary>Varre <paramref name="path"/> e adiciona o conteúdo como filhos de <paramref name="slot"/>. Requer lock de escrita se o volume já estiver publicado.</summary>
    public static void ScanInto(VolumeIndex vol, string path, int slot, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct,
        IProgress<int>? progress = null, NamePool? names = null)
    {
        var excluded = Excluded(excludedFolders);
        var pending = new Stack<(string path, int slot)>();
        pending.Push((path, slot));
        int count = 0;

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = new List<(string path, int slot)>(Math.Min(Batch, pending.Count));
            while (batch.Count < Batch && pending.Count > 0) batch.Add(pending.Pop());
            var results = new List<Child>?[batch.Count];
            Parallel.For(0, batch.Count, Parallelism(ct), i => results[i] = ReadChildren(batch[i].path));

            for (int i = 0; i < batch.Count; i++)
            {
                var children = results[i];
                if (children == null) continue;
                var (parentPath, parentSlot) = batch[i];
                foreach (var c in children)
                {
                    string name = names?.Intern(c.Name) ?? c.Name;
                    int s = vol.Add((ulong)vol.Count, parentSlot, name, c.Flags, c.Size, c.Modified, c.Created);
                    count++;
                    if (ShouldDescend(c.Flags, parentPath, name, excluded, out var childPath)) pending.Push((childPath, s));
                }
            }
            progress?.Report(count);
        }
    }

    /// <summary>
    /// Atualiza um volume já indexado (carregado do disco) comparando-o com o sistema de arquivos:
    /// só adiciona o que é novo, remove o que sumiu e corrige tamanhos/datas — sem montar um segundo índice.
    /// O volume continua pesquisável durante o processo. Retorna o número de alterações.
    /// </summary>
    public static int Reconcile(VolumeIndex vol, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
    {
        var excluded = Excluded(excludedFolders);
        var pending = new Stack<(string path, int slot)>();
        pending.Push((vol.Root, VolumeIndex.RootSlot));
        var existing = new List<int>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int changes = 0, dirs = 0;
        bool removedDirs = false;

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = new List<(string path, int slot)>(Math.Min(Batch, pending.Count));
            while (batch.Count < Batch && pending.Count > 0) batch.Add(pending.Pop());
            var results = new List<Child>?[batch.Count];
            Parallel.For(0, batch.Count, Parallelism(ct), i => results[i] = ReadChildren(batch[i].path));

            vol.Lock.EnterWriteLock();
            try
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    var (dirPath, dirSlot) = batch[i];
                    // sem acesso ou pasta removida entre a leitura e agora: mantém como está
                    if (results[i] == null || vol.IsDeleted(dirSlot)) continue;

                    vol.GetChildren(dirSlot, existing);
                    byName.Clear();
                    foreach (int s in existing) byName.TryAdd(vol.Names[s], s);

                    foreach (var c in results[i]!)
                    {
                        bool isDir = (c.Flags & EntryFlags.Directory) != 0;
                        int s;
                        if (byName.Remove(c.Name, out s) && vol.IsDirectory(s) == isDir)
                        {
                            if (vol.Names[s] != c.Name) { vol.Move(s, dirSlot, c.Name); changes++; }
                            if (vol.FlagsOf(s) != c.Flags) vol.SetFlags(s, c.Flags);
                            if (!isDir && (vol.Sizes[s] != c.Size || vol.Modified[s] != c.Modified || vol.Created[s] != c.Created))
                            {
                                vol.SetMetadata(s, c.Size, c.Modified, c.Created);
                                changes++;
                            }
                            else if (isDir) vol.SetMetadata(s, -1, c.Modified, c.Created);
                        }
                        else
                        {
                            if (s > 0) { vol.Remove(s); removedDirs |= !isDir; changes++; } // trocou de arquivo para pasta ou vice-versa
                            s = vol.Add(0, dirSlot, c.Name, c.Flags, c.Size, c.Modified, c.Created);
                            changes++;
                        }
                        if (ShouldDescend(c.Flags, dirPath, c.Name, excluded, out var childPath)) pending.Push((childPath, s));
                    }

                    // o que sobrou não existe mais
                    foreach (int gone in byName.Values)
                    {
                        removedDirs |= vol.IsDirectory(gone);
                        vol.Remove(gone);
                        changes++;
                    }
                }
                if (removedDirs && pending.Count == 0) { vol.RemoveOrphans(); removedDirs = false; }
            }
            finally { vol.Lock.ExitWriteLock(); }

            dirs += batch.Count;
            progress?.Report(dirs);
        }
        return changes;
    }

    private static HashSet<string> Excluded(IReadOnlyCollection<string>? excludedFolders)
        => new((excludedFolders ?? Array.Empty<string>()).Select(Normalize), StringComparer.OrdinalIgnoreCase);

    private static bool ShouldDescend(EntryFlags flags, string parentPath, string name, HashSet<string> excluded, out string childPath)
    {
        childPath = "";
        if ((flags & EntryFlags.Directory) == 0 || (flags & EntryFlags.ReparsePoint) != 0) return false;
        childPath = VolumeIndex.Combine(parentPath, name);
        return excluded.Count == 0 || !excluded.Contains(Normalize(childPath));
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
