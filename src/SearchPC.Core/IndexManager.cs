using System.Diagnostics;
using System.Runtime;
using System.Runtime.Versioning;
using System.Security.Principal;
using SearchPC.Core.Indexing;
using SearchPC.Core.Ntfs;

namespace SearchPC.Core;

/// <summary>
/// Orquestra a indexação de todas as unidades:
///  1. carrega o índice salvo (abertura instantânea);
///  2. NTFS + administrador: recupera mudanças pelo USN Journal ou relê a MFT; depois monitora o journal;
///  3. demais casos: varredura de diretórios + FileSystemWatcher.
/// </summary>
public sealed class IndexManager : IDisposable
{
    private readonly AppSettings _settings;
    private readonly List<IDisposable> _monitors = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, string> _volumeStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reconciling = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rerun = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _autosave;

    public FileIndex Index { get; } = new();
    public bool IsElevated { get; } = CheckElevated();
    public event Action<string>? StatusChanged;
    public string Status { get; private set; } = "";
    public bool IsBusy { get; private set; }

    public IndexManager(AppSettings settings) => _settings = settings;

    private List<string> _excluded = new();

    public static bool CheckElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public Task StartAsync() => Task.Run(() =>
    {
        IsBusy = true;
        var cached = new List<VolumeIndex>();
        try
        {
            var sw = Stopwatch.StartNew();
            cached = IndexStore.Load(AppSettings.IndexPath);
            Index.SetVolumes(cached);
            if (cached.Count > 0) Report("*", $"Índice carregado do disco em {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            Report("*", "Índice salvo inválido, reindexando: " + ex.Message);
        }

        _excluded = _settings.ExcludedFoldersEffective();
        var drives = _settings.GetDrives().ToList();
        // remove unidades que não existem mais
        foreach (var v in Index.Volumes)
            if (!drives.Any(d => Same(d.RootDirectory.FullName, v.Root))) Index.RemoveVolume(v.Root);

        var tasks = drives.Select(d => Task.Run(() => IndexDrive(d, cached.FirstOrDefault(c => Same(c.Root, d.RootDirectory.FullName))))).ToArray();
        Task.WaitAll(tasks);
        IsBusy = false;
        Report("*", null);
        Save();
        cached.Clear();
        TrimMemory();
        _autosave = new Timer(_ => Save(), null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
    });

    /// <summary>Devolve ao Windows a memória temporária usada na indexação (listas, cópias de arrays).</summary>
    private static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private void IndexDrive(DriveInfo drive, VolumeIndex? cached)
    {
        string root = drive.RootDirectory.FullName;
        string format = "";
        try { format = drive.DriveFormat; } catch { }

        try
        {
            if (OperatingSystem.IsWindows() && IsElevated && format.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            {
                IndexNtfs(root, cached);
                return;
            }
        }
        catch (Exception ex)
        {
            Report(root, $"{root} NTFS indisponível ({ex.Message}); usando varredura");
        }
        IndexByScan(root, cached);
    }

    [SupportedOSPlatform("windows")]
    private void IndexNtfs(string root, VolumeIndex? cached)
    {
        var ct = _cts.Token;
        using var journal = NtfsJournal.Open(root);
        var info = journal.QueryOrCreate();
        VolumeIndex? vol = null;
        bool fill = true;

        if (cached is { Mode: VolumeMode.Ntfs, TracksIds: true } && cached.JournalId == info.JournalId
            && cached.NextUsn >= info.FirstUsn && cached.NextUsn <= info.NextUsn)
        {
            try
            {
                Report(root, $"Aplicando mudanças do USN Journal em {root}…");
                int n = UsnMonitor.CatchUp(journal, Index, cached);
                vol = cached;
                fill = !cached.MetadataComplete;
                Report(root, $"{root} atualizado ({n:N0} mudanças)");
            }
            catch (JournalResetException) { vol = null; }
        }

        if (vol == null)
        {
            var sw = Stopwatch.StartNew();
            Report(root, $"Lendo a MFT de {root}…");
            vol = journal.Enumerate(info, ct, new Progress<int>(n => Report(root, $"Lendo a MFT de {root}… {n:N0}")));
            Index.SetVolume(vol);
            Report(root, $"{root}: {vol.LiveCount:N0} itens em {sw.Elapsed.TotalSeconds:0.0} s");
        }

        var monitor = new UsnMonitor(Index, vol);
        monitor.Failed += (v, ex) =>
        {
            Report(v.Root, $"Monitor de {v.Root} parou: {ex.Message}. Reindexando…");
            Task.Run(() => { try { IndexNtfs(v.Root, null); } catch (Exception e) { Report(v.Root, e.Message); } });
        };
        lock (_monitors) _monitors.Add(monitor);
        monitor.Start();

        if (fill)
        {
            Report(root, $"Lendo tamanhos e datas de {root}…");
            MetadataFiller.Fill(vol, ct, new Progress<(int done, int total)>(p => Report(root, $"Tamanhos e datas de {root}: {p.done * 100 / Math.Max(1, p.total)}%")));
            Index.NotifyChanged();
        }
        Report(root, null);
    }

    private void IndexByScan(string root, VolumeIndex? cached)
    {
        var ct = _cts.Token;
        var sw = Stopwatch.StartNew();
        VolumeIndex vol;

        if (cached is { Mode: VolumeMode.Scan })
        {
            // índice salvo já está publicado e pesquisável: monitora desde já e só aplica as diferenças
            vol = cached;
            StartWatcher(vol);
            ReconcileVolume(vol);
        }
        else
        {
            Report(root, $"Varrendo {root}…");
            // o volume é publicado vazio e vai sendo preenchido: dá para pesquisar enquanto indexa
            long lastNotify = 0;
            vol = DirectoryScanner.Scan(root, _excluded, ct,
                new Progress<int>(n =>
                {
                    Report(root, $"Varrendo {root}… {n:N0}");
                    long now = Environment.TickCount64;
                    if (now - lastNotify < 1000) return;
                    lastNotify = now;
                    Index.NotifyChanged();
                }),
                published: v => Index.SetVolume(v));
            Index.SetVolume(vol); // reordena com tudo
            Report(root, $"{root}: {vol.LiveCount:N0} itens em {sw.Elapsed.TotalSeconds:0.0} s");
            StartWatcher(vol);
        }
        Report(root, null);
    }

    /// <summary>Compara o volume com o disco e aplica só as diferenças (uma passada por vez por volume).</summary>
    private void ReconcileVolume(VolumeIndex vol)
    {
        string root = vol.Root;
        lock (_reconciling)
        {
            // já existe uma verificação em andamento: ela repete a passada ao terminar
            if (!_reconciling.Add(root)) { _rerun.Add(root); return; }
        }
        try
        {
            var sw = Stopwatch.StartNew();
            int n = 0;
            bool again;
            do
            {
                Report(root, $"Verificando mudanças em {root}…");
                n += DirectoryScanner.Reconcile(vol, _excluded, _cts.Token,
                    new Progress<int>(d => Report(root, $"Verificando mudanças em {root}… {d:N0} pastas")));
                lock (_reconciling) again = _rerun.Remove(root);
            } while (again);
            if (n > 0) Index.NotifyChanged();
            Report(root, $"{root}: {n:N0} mudanças em {sw.Elapsed.TotalSeconds:0.0} s");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(root, $"Falha ao verificar {root}: {ex.Message}"); }
        finally
        {
            lock (_reconciling) _reconciling.Remove(root);
            Report(root, null);
        }
    }

    /// <summary>
    /// Windows/macOS: FileSystemWatcher recursivo (no macOS usa FSEvents, barato).
    /// Linux: o inotify precisa de uma "watch" por pasta e estoura o limite em discos grandes,
    /// então o volume é conferido periodicamente (só as diferenças, em segundo plano).
    /// </summary>
    private void StartWatcher(VolumeIndex vol)
    {
        if (OperatingSystem.IsLinux())
        {
            var timer = new Timer(_ => ReconcileVolume(vol), null, LinuxRecheck, LinuxRecheck);
            lock (_monitors) _monitors.Add(timer);
            return;
        }
        try
        {
            var watcher = new ScanWatcher(Index, vol, _excluded);
            watcher.RescanRequired += v => Task.Run(async () =>
            {
                lock (_monitors) { if (!_monitors.Remove(watcher)) return; }
                watcher.Dispose();
                // buffer do watcher estourou: confere o volume no lugar em vez de reindexar do zero
                // (no máximo uma vez por minuto, para não entrar em laço com muita atividade em disco)
                var wait = TimeSpan.FromMinutes(1) - (DateTime.UtcNow - _lastWatcherReset);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _cts.Token).ConfigureAwait(false);
                _lastWatcherReset = DateTime.UtcNow;
                StartWatcher(v);
                ReconcileVolume(v);
            });
            lock (_monitors) _monitors.Add(watcher);
            watcher.Start();
        }
        catch (Exception ex)
        {
            Report(vol.Root, $"Não foi possível monitorar {vol.Root}: {ex.Message}");
        }
    }

    private static readonly TimeSpan LinuxRecheck = TimeSpan.FromMinutes(10);
    private DateTime _lastWatcherReset = DateTime.MinValue;

    /// <summary>Descarta o índice e reindexa tudo.</summary>
    public Task RebuildAsync()
    {
        lock (_monitors)
        {
            foreach (var m in _monitors) m.Dispose();
            _monitors.Clear();
        }
        try { File.Delete(AppSettings.IndexPath); } catch { }
        foreach (var v in Index.Volumes) Index.RemoveVolume(v.Root);
        return StartAsync();
    }

    public void Save()
    {
        try { IndexStore.Save(Index.Volumes, AppSettings.IndexPath); }
        catch (Exception ex) { Report("*", "Falha ao salvar índice: " + ex.Message); }
    }

    private void Report(string key, string? message)
    {
        lock (_volumeStatus)
        {
            if (message == null) _volumeStatus.Remove(key); else _volumeStatus[key] = message;
            Status = string.Join("  ·  ", _volumeStatus.Values);
        }
        StatusChanged?.Invoke(Status);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _autosave?.Dispose();
        lock (_monitors)
        {
            foreach (var m in _monitors) m.Dispose();
            _monitors.Clear();
        }
        Save();
        Index.Dispose();
    }
}
