using System.Collections.Concurrent;
using SearchPC.Core.Ntfs;

namespace SearchPC.Core.Indexing;

/// <summary>Monitora volumes em modo varredura via FileSystemWatcher e aplica as mudanças em lotes.</summary>
public sealed class ScanWatcher : IDisposable
{
    private enum Kind { Created, Deleted, Changed, Renamed }
    private readonly record struct Change(Kind Kind, string Path, string? OldPath);

    private readonly FileIndex _index;
    private readonly VolumeIndex _volume;
    private readonly IReadOnlyCollection<string>? _excluded;
    private readonly string[] _excludedPrefixes;
    private readonly FileSystemWatcher _watcher;
    private readonly ConcurrentQueue<Change> _queue = new();
    private readonly Timer _timer;
    private readonly object _applying = new();
    private readonly CancellationTokenSource _stop = new();
    private int _scheduled;
    private const int BatchDelayMs = 400;

    /// <summary>Disparado quando o buffer do watcher estoura e é preciso reindexar o volume.</summary>
    public event Action<VolumeIndex>? RescanRequired;

    public ScanWatcher(FileIndex index, VolumeIndex volume, IReadOnlyCollection<string>? excluded = null)
    {
        _index = index;
        _volume = volume;
        _excluded = excluded;
        _excludedPrefixes = (excluded ?? Array.Empty<string>()).Select(p => p.TrimEnd('\\', '/') + VolumeIndex.Sep).ToArray();
        _watcher = new FileSystemWatcher(volume.Root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
        };
        _watcher.Created += (_, e) => Enqueue(new Change(Kind.Created, e.FullPath, null));
        _watcher.Deleted += (_, e) => Enqueue(new Change(Kind.Deleted, e.FullPath, null));
        _watcher.Changed += (_, e) => Enqueue(new Change(Kind.Changed, e.FullPath, null));
        _watcher.Renamed += (_, e) => Enqueue(new Change(Kind.Renamed, e.FullPath, e.OldFullPath));
        _watcher.Error += (_, _) => RescanRequired?.Invoke(_volume);
        _timer = new Timer(_ => ApplyPending(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() => _watcher.EnableRaisingEvents = true;

    private void Enqueue(Change c)
    {
        // dentro de pasta excluída nada é indexado (a pasta em si, sim)
        if (_excludedPrefixes.Any(p => c.Path.StartsWith(p, VolumeIndex.NameComparison)) && c.OldPath == null) return;
        _queue.Enqueue(c);
        // agenda uma vez e não adia: com o disco sempre ativo, adiar a cada evento faria nada ser aplicado
        if (Interlocked.Exchange(ref _scheduled, 1) == 0) Schedule();
    }

    private void Schedule()
    {
        try { _timer.Change(BatchDelayMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Aplica as mudanças acumuladas. O disco é consultado fora do lock do volume, que fica preso
    /// só o tempo de alterar a memória: as pesquisas não esperam por E/S.
    /// </summary>
    public void ApplyPending()
    {
        lock (_applying)
        {
            Volatile.Write(ref _scheduled, 0);
            if (_stop.IsCancellationRequested) return;
            var batch = new List<Change>();
            var touched = new HashSet<string>(); // um download dispara centenas de "alterado" para o mesmo arquivo
            for (int n = _queue.Count; n > 0 && _queue.TryDequeue(out var c); n--)
                if (c.Kind != Kind.Changed || touched.Add(c.Path)) batch.Add(c);
            if (batch.Count == 0) return;

            var stats = new Dictionary<string, FileStat.Meta?>();
            foreach (var c in batch)
                if (c.Kind != Kind.Deleted && !stats.ContainsKey(c.Path)) stats[c.Path] = FileStat.Get(c.Path);

            int changes = 0;
            bool removedDirs = false, metadata = false;
            var newFolders = new List<(string path, int slot)>();
            _volume.Lock.EnterWriteLock();
            try
            {
                foreach (var c in batch)
                {
                    switch (c.Kind)
                    {
                        case Kind.Created:
                        case Kind.Changed:
                            if (!Refresh(c.Path) && c.Kind == Kind.Created) Create(c.Path);
                            break;
                        case Kind.Deleted:
                        {
                            int s = _volume.FindByPath(c.Path);
                            if (s > 0) { removedDirs |= _volume.IsDirectory(s); _volume.Remove(s); changes++; }
                            break;
                        }
                        case Kind.Renamed:
                        {
                            int s = c.OldPath != null ? _volume.FindByPath(c.OldPath) : -1;
                            int parent = _volume.FindByPath(Path.GetDirectoryName(c.Path) ?? "");
                            if (s > 0 && parent >= 0)
                            {
                                // renomeado por cima de outro (salvar com arquivo temporário): o antigo deixa de existir
                                int replaced = _volume.FindChild(parent, Path.GetFileName(c.Path));
                                if (replaced > 0 && replaced != s) { removedDirs |= _volume.IsDirectory(replaced); _volume.Remove(replaced); }
                                _volume.Move(s, parent, Path.GetFileName(c.Path));
                                changes++;
                                Refresh(c.Path);
                            }
                            else if (!Refresh(c.Path)) Create(c.Path);
                            break;
                        }
                    }
                }
                if (removedDirs) _volume.RemoveOrphans();
            }
            finally { _volume.Lock.ExitWriteLock(); }

            // pastas que já chegaram com conteúdo (copiadas, extraídas): os itens de dentro não geram eventos confiáveis.
            // Reconcile em vez de Scan: parte deles pode ter chegado por eventos deste mesmo lote.
            foreach (var (path, slot) in newFolders)
            {
                try { changes += DirectoryScanner.Reconcile(_volume, path, slot, _excluded, _stop.Token); }
                catch (OperationCanceledException) { return; }
                catch { /* pasta sumiu ou sem acesso */ }
            }
            if (changes > 0 || metadata) _index.NotifyChanged();
            if (!_queue.IsEmpty && Interlocked.Exchange(ref _scheduled, 1) == 0) Schedule();

            bool Refresh(string path)
            {
                int s = _volume.FindByPath(path);
                if (s <= 0) return false;
                if (stats[path] is { } m && m.IsDirectory == _volume.IsDirectory(s))
                {
                    _volume.SetMetadata(s, m.Size, m.Modified, m.Created);
                    metadata = true;
                }
                return true;
            }

            void Create(string path)
            {
                int parent = _volume.FindByPath(Path.GetDirectoryName(path) ?? "");
                if (parent < 0 || stats[path] is not { } m) return;
                int slot = _volume.Add((ulong)_volume.Count, parent, Path.GetFileName(path), m.Flags, m.Size, m.Modified, m.Created);
                changes++;
                if (m.IsDirectory && (m.Flags & EntryFlags.ReparsePoint) == 0 && !DirectoryScanner.IsExcluded(path, _excluded)) newFolders.Add((path, slot));
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
