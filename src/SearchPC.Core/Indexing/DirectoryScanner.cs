using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Indexação por varredura de diretórios (usada em FAT/exFAT/ReFS/rede ou sem privilégio de administrador).
/// Várias threads leem pastas continuamente; uma única thread aplica os resultados no índice.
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

    /// <summary>
    /// Leituras de pasta simultâneas. A leitura é dominada por E/S (principalmente com disco frio ou rede),
    /// então vale ter mais leituras em voo do que núcleos.
    /// </summary>
    private static readonly int Workers = Math.Clamp(Environment.ProcessorCount * 2, 8, 32);

    private sealed record DirResult(string Path, int Slot, List<Child>? Children);

    /// <summary>
    /// Percorre a árvore com leitores contínuos (sem barreira entre níveis/lotes): cada pasta lida
    /// vai para <paramref name="apply"/>, chamado sempre na mesma thread, que devolve as subpastas a visitar.
    /// </summary>
    private static void Walk(string path, int slot, CancellationToken ct, Action<List<DirResult>, List<(string path, int slot)>> apply,
        Action? tick = null)
    {
        var work = new ConcurrentStack<(string path, int slot)>(); // LIFO: em profundidade, pouca memória pendente
        var available = new SemaphoreSlim(0);
        var done = new BlockingCollection<DirResult>(new ConcurrentQueue<DirResult>());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        work.Push((path, slot));
        available.Release();
        int outstanding = 1;

        var threads = new List<Thread>();
        void Worker()
        {
            try
            {
                while (true)
                {
                    available.Wait(stop.Token);
                    if (!work.TryPop(out var item)) continue;
                    List<Child>? children = null;
                    try { children = ReadChildren(item.path); } catch { }
                    done.Add(new DirResult(item.path, item.slot, children));
                }
            }
            catch (OperationCanceledException) { }
        }
        // threads criadas sob demanda: uma pasta pequena (monitoramento) usa uma só
        void Grow()
        {
            while (threads.Count < Workers && threads.Count < outstanding)
            {
                var t = new Thread(Worker) { IsBackground = true, Name = "SearchPC scan", Priority = ThreadPriority.BelowNormal };
                threads.Add(t);
                t.Start();
            }
        }
        Grow();

        var batch = new List<DirResult>(256);
        var push = new List<(string path, int slot)>(1024);
        try
        {
            while (outstanding > 0)
            {
                batch.Clear();
                if (!done.TryTake(out var first, 250, ct)) { tick?.Invoke(); continue; }
                batch.Add(first);
                while (batch.Count < 512 && done.TryTake(out var more)) batch.Add(more);

                push.Clear();
                apply(batch, push);
                outstanding += push.Count - batch.Count;
                if (push.Count > 0)
                {
                    work.PushRange(push.ToArray());
                    available.Release(push.Count);
                    Grow();
                }
                tick?.Invoke();
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var t in threads) t.Join();
            available.Dispose();
            done.Dispose();
        }
        ct.ThrowIfCancellationRequested();
    }

    public static VolumeIndex Scan(string root, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null,
        Action<VolumeIndex>? published = null)
    {
        var vol = new VolumeIndex(root, VolumeMode.Scan, capacity: 1 << 18) { MetadataComplete = true };
        published?.Invoke(vol);
        ScanInto(vol, vol.Root, VolumeIndex.RootSlot, excludedFolders, ct, progress);
        vol.Lock.EnterWriteLock();
        try { vol.TrimExcess(); }
        finally { vol.Lock.ExitWriteLock(); }
        return vol;
    }

    /// <summary>
    /// Varre <paramref name="path"/> e adiciona o conteúdo como filhos de <paramref name="slot"/>.
    /// Toma o lock de escrita do volume a cada lote, então o volume pode estar publicado e sendo pesquisado.
    /// </summary>
    public static void ScanInto(VolumeIndex vol, string path, int slot, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct,
        IProgress<int>? progress = null)
    {
        var excluded = Excluded(excludedFolders);
        int count = 0;
        long lastReport = 0;

        Walk(path, slot, ct, (batch, push) =>
        {
            vol.Lock.EnterWriteLock();
            try
            {
                foreach (var (parentPath, parentSlot, children) in batch)
                {
                    if (children == null) continue;
                    foreach (var c in children)
                    {
                        int s = vol.Add((ulong)vol.Count, parentSlot, c.Name, c.Flags, c.Size, c.Modified, c.Created);
                        count++;
                        if (ShouldDescend(c.Flags, parentPath, c.Name, excluded, out var childPath)) push.Add((childPath, s));
                    }
                }
            }
            finally { vol.Lock.ExitWriteLock(); }
        }, () =>
        {
            long now = Environment.TickCount64;
            if (now - lastReport < 200) return;
            lastReport = now;
            progress?.Report(count);
        });
        progress?.Report(count);
    }

    /// <summary>
    /// Atualiza um volume já indexado (carregado do disco) comparando-o com o sistema de arquivos:
    /// só adiciona o que é novo, remove o que sumiu e corrige tamanhos/datas — sem montar um segundo índice.
    /// O volume continua pesquisável durante o processo. Retorna o número de alterações.
    /// </summary>
    public static int Reconcile(VolumeIndex vol, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
        => Reconcile(vol, vol.Root, VolumeIndex.RootSlot, excludedFolders, ct, progress);

    /// <summary>Igual, mas só para a subárvore de uma pasta já presente no índice.</summary>
    public static int Reconcile(VolumeIndex vol, string path, int slot, IReadOnlyCollection<string>? excludedFolders, CancellationToken ct, IProgress<int>? progress = null)
    {
        var excluded = Excluded(excludedFolders);
        var existing = new List<int>();
        var byName = new Dictionary<string, int>(VolumeIndex.NameComparer);
        int changes = 0, dirs = 0;
        bool removedDirs = false;
        long lastReport = 0;

        Walk(path, slot, ct, (batch, push) =>
        {
            vol.Lock.EnterWriteLock();
            try
            {
                foreach (var (dirPath, dirSlot, children) in batch)
                {
                    // sem acesso ou pasta removida entre a leitura e agora: mantém como está
                    if (children == null || vol.IsDeleted(dirSlot)) continue;

                    vol.GetChildren(dirSlot, existing);
                    byName.Clear();
                    foreach (int s in existing) byName.TryAdd(vol.Name(s), s);

                    foreach (var c in children)
                    {
                        bool isDir = (c.Flags & EntryFlags.Directory) != 0;
                        int s;
                        if (byName.Remove(c.Name, out s) && vol.IsDirectory(s) == isDir)
                        {
                            if (vol.Name(s) != c.Name) { vol.Move(s, dirSlot, c.Name); changes++; }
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
                        if (ShouldDescend(c.Flags, dirPath, c.Name, excluded, out var childPath)) push.Add((childPath, s));
                    }

                    // o que sobrou não existe mais
                    foreach (int gone in byName.Values)
                    {
                        removedDirs |= vol.IsDirectory(gone);
                        vol.Remove(gone);
                        changes++;
                    }
                }
            }
            finally { vol.Lock.ExitWriteLock(); }
            dirs += batch.Count;
        }, () =>
        {
            long now = Environment.TickCount64;
            if (now - lastReport < 200) return;
            lastReport = now;
            progress?.Report(dirs);
        });

        if (removedDirs)
        {
            vol.Lock.EnterWriteLock();
            try { vol.RemoveOrphans(); }
            finally { vol.Lock.ExitWriteLock(); }
        }
        progress?.Report(dirs);
        return changes;
    }

    internal static bool IsExcluded(string path, IReadOnlyCollection<string>? excludedFolders) => Excluded(excludedFolders).Contains(Normalize(path));

    private static HashSet<string> Excluded(IReadOnlyCollection<string>? excludedFolders)
        => new((excludedFolders ?? Array.Empty<string>()).Select(Normalize), VolumeIndex.NameComparer);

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
                f |= Ntfs.UsnRecord.ToFlags((uint)a) & ~EntryFlags.Directory;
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

    private static string Normalize(string p) => p.Length > 1 ? p.TrimEnd('\\', '/') : p;
}
