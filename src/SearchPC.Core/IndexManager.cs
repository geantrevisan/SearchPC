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
    private readonly SemaphoreSlim _rebuilding = new(1, 1);
    private readonly object _saving = new();
    private CancellationTokenSource _cts = new();
    private Task _run = Task.CompletedTask;
    private volatile bool _disposed;
    /// <summary>O que está gravado em index.db: evita regravar o arquivo inteiro sem ter mudado nada.</summary>
    private (VolumeIndex volume, long version, ulong journal, long usn)[] _saved = Array.Empty<(VolumeIndex, long, ulong, long)>();
    private readonly Dictionary<string, string> _volumeStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reconciling = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rerun = new(StringComparer.OrdinalIgnoreCase);

    public FileIndex Index { get; } = new();
    public bool IsElevated { get; } = CheckElevated();
    public event Action<string>? StatusChanged;
    public string Status { get; private set; } = "";
    public bool IsBusy { get => _busy; private set => _busy = value; }
    private volatile bool _busy;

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

    public Task StartAsync()
    {
        var ct = _cts.Token;
        return _run = Task.Run(() => Run(ct));
    }

    private void Run(CancellationToken ct)
    {
        IsBusy = true;
        try
        {
            var cached = new List<VolumeIndex>();
            try
            {
                var sw = Stopwatch.StartNew();
                cached = IndexStore.Load(AppSettings.IndexPath);
                _excluded = _settings.ExcludedFoldersEffective();
                var drives = _settings.GetDrives().ToList();
                cached.RemoveAll(v => !drives.Any(d => Same(d.RootDirectory.FullName, v.Root))); // unidades que não existem mais
                Index.SetVolumes(cached);
                if (cached.Count > 0) Report("*", $"Índice carregado do disco em {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex)
            {
                cached.Clear();
                Report("*", "Índice salvo inválido, reindexando: " + ex.Message);
            }

            _excluded = _settings.ExcludedFoldersEffective();
            Parallel.ForEach(_settings.GetDrives().ToList(), new ParallelOptions { MaxDegreeOfParallelism = 16 }, d =>
                IndexDrive(d, cached.FirstOrDefault(c => Same(c.Root, d.RootDirectory.FullName)), ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Report("*", "Falha ao indexar: " + ex.Message);
            return;
        }
        finally { IsBusy = false; }

        if (ct.IsCancellationRequested) return;
        Report("*", null);
        Save();
        TrimMemory();
        // no máximo a cada 30 min: ao abrir, o que mudou depois da última gravação é recuperado de qualquer forma
        AddMonitor(new Timer(_ => Save(), null, AutosaveInterval, AutosaveInterval), ct);
    }

    private static readonly TimeSpan AutosaveInterval = TimeSpan.FromMinutes(30);

    /// <summary>Guarda para descartar depois; se a indexação foi cancelada nesse meio-tempo, descarta já.</summary>
    private bool AddMonitor(IDisposable monitor, CancellationToken ct)
    {
        lock (_monitors)
        {
            if (!ct.IsCancellationRequested) { _monitors.Add(monitor); return true; }
        }
        monitor.Dispose();
        return false;
    }

    /// <summary>Retira e descarta um monitor; falso se outra thread já o retirou.</summary>
    private bool RemoveMonitor(IDisposable monitor)
    {
        lock (_monitors) if (!_monitors.Remove(monitor)) return false;
        monitor.Dispose();
        return true;
    }

    private void DisposeMonitors()
    {
        IDisposable[] all;
        lock (_monitors) { all = _monitors.ToArray(); _monitors.Clear(); }
        foreach (var m in all) m.Dispose();
    }

    /// <summary>Repassa o andamento na hora (o Progress do .NET adia, e um aviso atrasado ficava preso na tela).</summary>
    private sealed class Progress<T> : IProgress<T>
    {
        private readonly Action<T> _action;
        public Progress(Action<T> action) => _action = action;
        public void Report(T value) => _action(value);
    }

    /// <summary>Devolve ao Windows a memória temporária usada na indexação (listas, cópias de arrays).</summary>
    private static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private void IndexDrive(DriveInfo drive, VolumeIndex? cached, CancellationToken ct)
    {
        string root = drive.RootDirectory.FullName;
        string format = "";
        try { format = drive.DriveFormat; } catch { }

        try
        {
            if (OperatingSystem.IsWindows() && IsElevated && format.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            {
                IndexNtfs(root, cached, ct);
                return;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Report(root, $"{root} NTFS indisponível ({ex.Message}); usando varredura");
        }
        try { IndexByScan(root, cached, ct); }
        catch (OperationCanceledException) { }
        // uma unidade com problema não impede as outras
        catch (Exception ex) { Report(root, $"Falha ao indexar {root}: {ex.Message}"); }
    }

    [SupportedOSPlatform("windows")]
    private void IndexNtfs(string root, VolumeIndex? cached, CancellationToken ct)
    {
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
            if (!RemoveMonitor(monitor)) return;
            Report(v.Root, $"Monitor de {v.Root} parou: {ex.Message}. Reindexando…");
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); // unidade com defeito não vira laço
                    IndexNtfs(v.Root, null, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { Report(v.Root, e.Message); }
            });
        };
        if (!AddMonitor(monitor, ct)) return;
        monitor.Start();

        if (fill)
        {
            Report(root, $"Lendo tamanhos e datas de {root}…");
            try
            {
                MetadataFiller.Fill(vol, ct, new Progress<(int done, int total)>(p => Report(root, $"Tamanhos e datas de {root}: {p.done * 100 / Math.Max(1, p.total)}%")));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* nomes já estão indexados e monitorados; tenta de novo na próxima abertura */ }
            Index.NotifyChanged();
        }
        Report(root, null);
    }

    private void IndexByScan(string root, VolumeIndex? cached, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        VolumeIndex vol;

        if (cached is { Mode: VolumeMode.Scan })
        {
            // índice salvo já está publicado e pesquisável: monitora desde já e só aplica as diferenças
            vol = cached;
            StartWatcher(vol, ct);
            ReconcileVolume(vol, ct);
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
            StartWatcher(vol, ct);
        }
        Report(root, null);
    }

    /// <summary>Compara o volume com o disco e aplica só as diferenças (uma passada por vez por volume).</summary>
    private void ReconcileVolume(VolumeIndex vol, CancellationToken ct)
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
                n += DirectoryScanner.Reconcile(vol, _excluded, ct,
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
            lock (_reconciling) { _reconciling.Remove(root); _rerun.Remove(root); }
            Report(root, null);
        }
    }

    /// <summary>
    /// Windows/macOS: FileSystemWatcher recursivo (no macOS usa FSEvents, barato).
    /// Linux: o inotify precisa de uma "watch" por pasta e estoura o limite em discos grandes,
    /// então o volume é conferido periodicamente (só as diferenças, em segundo plano).
    /// </summary>
    private void StartWatcher(VolumeIndex vol, CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            AddMonitor(new Timer(_ => ReconcileVolume(vol, ct), null, LinuxRecheck, LinuxRecheck), ct);
            return;
        }
        try
        {
            var watcher = new ScanWatcher(Index, vol, _excluded);
            watcher.RescanRequired += v => Task.Run(async () =>
            {
                if (!RemoveMonitor(watcher)) return;
                // buffer do watcher estourou: confere o volume no lugar em vez de reindexar do zero
                // (no máximo uma vez por minuto, para não entrar em laço com muita atividade em disco)
                var wait = TimeSpan.FromMinutes(1) - (DateTime.UtcNow - _lastWatcherReset);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                _lastWatcherReset = DateTime.UtcNow;
                StartWatcher(v, ct);
                ReconcileVolume(v, ct);
            });
            if (AddMonitor(watcher, ct)) watcher.Start();
        }
        catch (Exception ex)
        {
            Report(vol.Root, $"Não foi possível monitorar {vol.Root}: {ex.Message}");
        }
    }

    private static readonly TimeSpan LinuxRecheck = TimeSpan.FromMinutes(10);
    private DateTime _lastWatcherReset = DateTime.MinValue;

    /// <summary>Descarta o índice e reindexa tudo. Se houver uma indexação em andamento, ela é cancelada antes.</summary>
    public async Task RebuildAsync()
    {
        await _rebuilding.WaitAsync().ConfigureAwait(false);
        Task run;
        try
        {
            _cts.Cancel();
            try { await _run.ConfigureAwait(false); } catch { }
            await Task.Run(DisposeMonitors).ConfigureAwait(false);
            if (_disposed) return;
            lock (_volumeStatus) _volumeStatus.Clear();
            _cts = new CancellationTokenSource();
            lock (_saving)
            {
                try { File.Delete(AppSettings.IndexPath); } catch { }
                _saved = Array.Empty<(VolumeIndex, long, ulong, long)>();
            }
            foreach (var v in Index.Volumes) Index.RemoveVolume(v.Root);
            run = StartAsync();
        }
        finally { _rebuilding.Release(); }
        await run.ConfigureAwait(false);
    }

    /// <summary>Grava o índice, se algo mudou desde a última gravação.</summary>
    /// <param name="closing">Ao fechar, também vale gravar só para avançar a posição no USN Journal.</param>
    public void Save(bool closing = false)
    {
        lock (_saving)
        {
            try
            {
                var volumes = Index.Volumes;
                if (volumes.Length == 0) return;
                var state = volumes.Select(v => (v, v.ContentVersion, v.JournalId, closing ? v.NextUsn : 0)).ToArray();
                bool same = state.Length == _saved.Length;
                for (int i = 0; same && i < state.Length; i++)
                    same = ReferenceEquals(state[i].v, _saved[i].volume) && state[i].ContentVersion == _saved[i].version
                           && state[i].JournalId == _saved[i].journal && (!closing || state[i].Item4 == _saved[i].usn);
                if (same) return;
                var usns = volumes.Select(v => v.NextUsn).ToArray();
                IndexStore.Save(volumes, AppSettings.IndexPath);
                _saved = state.Select((x, i) => (x.v, x.ContentVersion, x.JournalId, usns[i])).ToArray();
            }
            catch (Exception ex) { Report("*", "Falha ao salvar índice: " + ex.Message); }
        }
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
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        DisposeMonitors();
        try { _run.Wait(3000); } catch { }
        Save(closing: true);
        Index.Dispose();
    }
}
