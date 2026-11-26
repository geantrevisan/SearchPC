namespace SearchPC.Core.Indexing;

/// <summary>
/// Conjunto de volumes indexados + uma ordenação por nome pré-calculada
/// (igual ao "sort instantâneo" do Everything: os resultados já saem ordenados).
/// </summary>
public sealed class FileIndex : IDisposable
{
    private VolumeIndex[] _volumes = Array.Empty<VolumeIndex>();
    private readonly object _gate = new();
    private NameOrder? _order;
    private readonly Timer _orderTimer;
    private int _rebuilding;
    private int _orderScheduled;
    private long _version;

    public event EventHandler? Changed;

    public FileIndex()
    {
        _orderTimer = new Timer(_ => RebuildNameOrder(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public VolumeIndex[] Volumes => Volatile.Read(ref _volumes);
    public long Version => Interlocked.Read(ref _version);
    internal NameOrder? Order => Volatile.Read(ref _order);

    public long TotalCount
    {
        get { long n = 0; foreach (var v in Volumes) n += v.LiveCount; return n; }
    }

    /// <summary>Adiciona ou substitui (pela raiz) um volume.</summary>
    public void SetVolume(VolumeIndex volume)
    {
        lock (_gate)
        {
            var list = _volumes.ToList();
            int i = list.FindIndex(v => string.Equals(v.Root, volume.Root, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) list[i] = volume; else list.Add(volume);
            Volatile.Write(ref _volumes, list.ToArray());
        }
        RebuildNameOrder();
        NotifyChanged(scheduleOrder: false);
    }

    /// <summary>Publica vários volumes de uma vez (uma única reordenação).</summary>
    public void SetVolumes(IReadOnlyCollection<VolumeIndex> volumes)
    {
        if (volumes.Count == 0) return;
        lock (_gate)
        {
            var list = _volumes.ToList();
            foreach (var volume in volumes)
            {
                int i = list.FindIndex(v => string.Equals(v.Root, volume.Root, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) list[i] = volume; else list.Add(volume);
            }
            Volatile.Write(ref _volumes, list.ToArray());
        }
        RebuildNameOrder();
        NotifyChanged(scheduleOrder: false);
    }

    public void RemoveVolume(string root)
    {
        lock (_gate)
        {
            Volatile.Write(ref _volumes, _volumes.Where(v => !string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase)).ToArray());
        }
        RebuildNameOrder();
        NotifyChanged(scheduleOrder: false);
    }

    /// <summary>Chamado após mudanças incrementais (USN/watcher).</summary>
    public void NotifyChanged(bool scheduleOrder = true)
    {
        Interlocked.Increment(ref _version);
        // reordena no máximo a cada 30 s; entradas novas entram ordenadas pela "cauda" da pesquisa
        if (scheduleOrder && Interlocked.Exchange(ref _orderScheduled, 1) == 0) _orderTimer.Change(30_000, Timeout.Infinite);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reconstrói a ordem global por nome. Executa de forma síncrona (chame em segundo plano).</summary>
    public void RebuildNameOrder()
    {
        if (Interlocked.Exchange(ref _rebuilding, 1) == 1)
        {
            _orderTimer.Change(1000, Timeout.Infinite);
            return;
        }
        Volatile.Write(ref _orderScheduled, 0);
        try
        {
            var volumes = Volumes;
            var counts = new int[volumes.Length];
            int total = 0;
            for (int v = 0; v < volumes.Length; v++) total += volumes[v].Count;

            var keys = new string[total];
            var refs = new long[total];
            int n = 0;
            for (int v = 0; v < volumes.Length; v++)
            {
                var vol = volumes[v];
                vol.Lock.EnterReadLock();
                try
                {
                    int c = vol.Count;
                    counts[v] = c;
                    for (int s = 1; s < c; s++)
                    {
                        if (vol.IsDeleted(s)) continue;
                        if (n == keys.Length) { Array.Resize(ref keys, n * 2 + 16); Array.Resize(ref refs, n * 2 + 16); }
                        keys[n] = vol.Names[s];
                        refs[n] = Pack(v, s);
                        n++;
                    }
                }
                finally { vol.Lock.ExitReadLock(); }
            }
            Array.Sort(keys, refs, 0, n, NameComparer.Instance);
            if (refs.Length != n) Array.Resize(ref refs, n);
            var ranks = new int[volumes.Length][];
            for (int v = 0; v < volumes.Length; v++) ranks[v] = new int[counts[v]];
            for (int i = 0; i < n; i++) ranks[VolumeOf(refs[i])][SlotOf(refs[i])] = i;
            Volatile.Write(ref _order, new NameOrder(volumes, refs, counts, ranks));
        }
        finally
        {
            Volatile.Write(ref _rebuilding, 0);
        }
    }

    public static long Pack(int volume, int slot) => ((long)volume << 32) | (uint)slot;
    public static int VolumeOf(long r) => (int)(r >> 32);
    public static int SlotOf(long r) => (int)(r & 0xFFFFFFFF);

    public void Dispose() => _orderTimer.Dispose();

    internal sealed class NameOrder
    {
        public NameOrder(VolumeIndex[] volumes, long[] refs, int[] counts, int[][] ranks)
        {
            Volumes = volumes; Refs = refs; CountsAtBuild = counts; Ranks = ranks;
        }
        /// <summary>Posição de cada slot na ordem por nome (por volume).</summary>
        public int[][] Ranks { get; }
        public VolumeIndex[] Volumes { get; }
        public long[] Refs { get; }
        public int[] CountsAtBuild { get; }
    }
}

/// <summary>Comparação "natural" simples, sem diferenciar maiúsculas.</summary>
public sealed class NameComparer : IComparer<string>
{
    public static readonly NameComparer Instance = new();
    public int Compare(string? x, string? y)
    {
        int c = string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(x, y);
    }
}
