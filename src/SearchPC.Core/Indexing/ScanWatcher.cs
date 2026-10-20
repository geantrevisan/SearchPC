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
    private readonly FileSystemWatcher _watcher;
    private readonly ConcurrentQueue<Change> _queue = new();
    private readonly Timer _timer;
    private int _applying;

    /// <summary>Disparado quando o buffer do watcher estoura e é preciso reindexar o volume.</summary>
    public event Action<VolumeIndex>? RescanRequired;

    public ScanWatcher(FileIndex index, VolumeIndex volume, IReadOnlyCollection<string>? excluded = null)
    {
        _index = index;
        _volume = volume;
        _excluded = excluded;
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
        _queue.Enqueue(c);
        _timer.Change(400, Timeout.Infinite);
    }

    public void ApplyPending()
    {
        if (Interlocked.Exchange(ref _applying, 1) == 1) { _timer.Change(400, Timeout.Infinite); return; }
        try
        {
            int changes = 0;
            bool removedDirs = false;
            var refresh = new List<(int slot, string path)>();
            _volume.Lock.EnterWriteLock();
            try
            {
                while (_queue.TryDequeue(out var c))
                {
                    switch (c.Kind)
                    {
                        case Kind.Created:
                            changes += Create(c.Path, refresh);
                            break;
                        case Kind.Deleted:
                        {
                            int s = _volume.FindByPath(c.Path);
                            if (s > 0) { removedDirs |= _volume.IsDirectory(s); _volume.Remove(s); changes++; }
                            break;
                        }
                        case Kind.Changed:
                        {
                            int s = _volume.FindByPath(c.Path);
                            if (s > 0) refresh.Add((s, c.Path));
                            break;
                        }
                        case Kind.Renamed:
                        {
                            int s = c.OldPath != null ? _volume.FindByPath(c.OldPath) : -1;
                            int parent = _volume.FindByPath(Path.GetDirectoryName(c.Path) ?? "");
                            if (s > 0 && parent >= 0) { _volume.Move(s, parent, Path.GetFileName(c.Path)); changes++; }
                            else changes += Create(c.Path, refresh);
                            break;
                        }
                    }
                }
                if (removedDirs) _volume.RemoveOrphans();
            }
            finally { _volume.Lock.ExitWriteLock(); }

            foreach (var (s, p) in refresh)
            {
                var m = FileStat.Get(p);
                if (m != null) _volume.SetMetadata(s, m.Value.Size, m.Value.Modified, m.Value.Created);
            }
            if (changes > 0 || refresh.Count > 0) _index.NotifyChanged();
        }
        finally { Volatile.Write(ref _applying, 0); }
    }

    private int Create(string path, List<(int, string)> refresh)
    {
        int parent = _volume.FindByPath(Path.GetDirectoryName(path) ?? "");
        if (parent < 0) return 0;
        string name = Path.GetFileName(path);
        int existing = _volume.FindChild(parent, name);
        if (existing > 0) { refresh.Add((existing, path)); return 0; }
        var m = FileStat.Get(path);
        if (m == null) return 0;
        var flags = m.Value.IsDirectory ? EntryFlags.Directory : EntryFlags.None;
        int slot = _volume.Add((ulong)_volume.Count, parent, name, flags, m.Value.Size, m.Value.Modified, m.Value.Created);
        if (m.Value.IsDirectory)
        {
            try { DirectoryScanner.ScanInto(_volume, path, slot, _excluded, CancellationToken.None); }
            catch { /* pasta sumiu ou sem acesso */ }
        }
        return 1;
    }

    public void Dispose()
    {
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
