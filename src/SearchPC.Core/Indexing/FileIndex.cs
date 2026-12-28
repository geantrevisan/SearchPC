using System.Diagnostics;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Conjunto de volumes indexados + uma ordenação por nome pré-calculada
/// (igual ao "sort instantâneo" do Everything: os resultados já saem ordenados).
/// </summary>
public sealed class FileIndex : IDisposable
{
    /// <summary>Itens fora da ordem pré-calculada tolerados sem refazê-la (a pesquisa os intercala na hora).</summary>
    private const int MaxUnranked = 1000;

    private NameOrder _order = NameOrder.Empty;
    private readonly object _gate = new();
    private readonly Timer _orderTimer;
    private int _orderScheduled;
    private long _lastBuildMs;
    private long _version;
    private bool _disposed;

    public event EventHandler? Changed;

    public FileIndex()
    {
        _orderTimer = new Timer(_ => RebuildNameOrder(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public VolumeIndex[] Volumes => Order.Volumes;
    public long Version => Interlocked.Read(ref _version);
    /// <summary>Volumes e ordem publicados juntos: um nunca aparece sem o outro.</summary>
    internal NameOrder Order => Volatile.Read(ref _order);

    public long TotalCount
    {
        get { long n = 0; foreach (var v in Volumes) n += v.LiveCount; return n; }
    }

    /// <summary>Adiciona ou substitui (pela raiz) um volume.</summary>
    public void SetVolume(VolumeIndex volume) => SetVolumes(new[] { volume });

    /// <summary>Publica vários volumes de uma vez (uma única reordenação).</summary>
    public void SetVolumes(IReadOnlyCollection<VolumeIndex> volumes)
    {
        if (volumes.Count == 0) return;
        lock (_gate)
        {
            var list = Volumes.ToList();
            foreach (var volume in volumes)
            {
                int i = list.FindIndex(v => SameRoot(v, volume.Root));
                if (i >= 0) list[i] = volume; else list.Add(volume);
            }
            Publish(list.ToArray());
        }
        NotifyChanged(scheduleOrder: false);
    }

    public void RemoveVolume(string root)
    {
        lock (_gate) Publish(Volumes.Where(v => !SameRoot(v, root)).ToArray());
        NotifyChanged(scheduleOrder: false);
    }

    private static bool SameRoot(VolumeIndex v, string root) => string.Equals(v.Root, root, VolumeIndex.NameComparison);

    /// <summary>Chamado após mudanças incrementais (USN/watcher).</summary>
    public void NotifyChanged(bool scheduleOrder = true)
    {
        Interlocked.Increment(ref _version);
        if (scheduleOrder && Order.Unranked > MaxUnranked && Interlocked.Exchange(ref _orderScheduled, 1) == 0)
        {
            // no máximo ~5% do tempo reordenando
            try { _orderTimer.Change(Math.Clamp(Interlocked.Read(ref _lastBuildMs) * 20, 2_000, 30_000), Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reconstrói a ordem global por nome. Executa de forma síncrona (chame em segundo plano).</summary>
    public void RebuildNameOrder()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Publish(Volumes);
        }
    }

    private void Publish(VolumeIndex[] volumes)
    {
        var sw = Stopwatch.StartNew();
        Volatile.Write(ref _orderScheduled, 0);

        // 1) ordena os nomes distintos, fora do lock (a tabela só cresce)
        var sorted = new int[volumes.Length][];
        for (int v = 0; v < volumes.Length; v++) sorted[v] = volumes[v].NameTable.Sorted();
        var (positions, total) = Positions(volumes, sorted);

        // 2) distribui os itens pela posição do nome (ordenação por contagem: não compara nenhuma string)
        foreach (var v in volumes) v.Lock.EnterReadLock();
        try
        {
            var at = new int[total + 1];
            for (int v = 0; v < volumes.Length; v++)
            {
                var vol = volumes[v];
                var pos = positions[v];
                for (int s = 1, n = vol.Count; s < n; s++)
                    if (!vol.IsDeleted(s) && vol.NameIds[s] < pos.Length) at[pos[vol.NameIds[s]] + 1]++;
            }
            for (int i = 1; i < at.Length; i++) at[i] += at[i - 1];

            var refs = new long[at[^1]];
            var parts = new OrderPart[volumes.Length];
            for (int v = 0; v < volumes.Length; v++)
            {
                var vol = volumes[v];
                var pos = positions[v];
                int n = vol.Count;
                var part = parts[v] = new OrderPart(new int[n]);
                part.Ranks[VolumeIndex.RootSlot] = OrderPart.NoRank;
                for (int s = 1; s < n; s++)
                {
                    if (vol.IsDeleted(s)) { part.Ranks[s] = OrderPart.NoRank; continue; }
                    int id = vol.NameIds[s];
                    if (id >= pos.Length) { part.Unrank(s); continue; } // nome criado depois do passo 1
                    int rank = at[pos[id]]++;
                    part.Ranks[s] = rank;
                    refs[rank] = Pack(v, s);
                }
                vol.Order = part;
            }
            Volatile.Write(ref _order, new NameOrder(volumes, refs, parts));
        }
        finally
        {
            foreach (var v in volumes) v.Lock.ExitReadLock();
        }
        Interlocked.Exchange(ref _lastBuildMs, sw.ElapsedMilliseconds);
    }

    /// <summary>Posição de cada nome na ordem global, intercalando os volumes (por volume: id do nome → posição).</summary>
    private static (int[][] positions, int total) Positions(VolumeIndex[] volumes, int[][] sorted)
    {
        var positions = new int[volumes.Length][];
        int total = 0;
        for (int v = 0; v < volumes.Length; v++) { positions[v] = new int[sorted[v].Length]; total += sorted[v].Length; }
        if (volumes.Length == 1)
        {
            for (int i = 0; i < sorted[0].Length; i++) positions[0][sorted[0][i]] = i;
            return (positions, total);
        }
        var heads = new PriorityQueue<int, (string Name, int Volume)>(Comparer<(string Name, int Volume)>.Create((a, b) =>
        {
            int c = NameComparer.Instance.Compare(a.Name, b.Name);
            return c != 0 ? c : a.Volume.CompareTo(b.Volume);
        }));
        var next = new int[volumes.Length];
        for (int v = 0; v < volumes.Length; v++)
            if (sorted[v].Length > 0) heads.Enqueue(v, (volumes[v].NameTable[sorted[v][0]], v));
        for (int i = 0; i < total; i++)
        {
            int v = heads.Peek();
            positions[v][sorted[v][next[v]++]] = i;
            if (next[v] < sorted[v].Length) heads.DequeueEnqueue(v, (volumes[v].NameTable[sorted[v][next[v]]], v));
            else heads.Dequeue();
        }
        return (positions, total);
    }

    public static long Pack(int volume, int slot) => ((long)volume << 32) | (uint)slot;
    public static int VolumeOf(long r) => (int)(r >> 32);
    public static int SlotOf(long r) => (int)(r & 0xFFFFFFFF);

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _orderTimer.Dispose();
    }

    internal sealed class NameOrder
    {
        public static readonly NameOrder Empty = new(Array.Empty<VolumeIndex>(), Array.Empty<long>(), Array.Empty<OrderPart>());

        public NameOrder(VolumeIndex[] volumes, long[] refs, OrderPart[] parts)
        {
            Volumes = volumes; Refs = refs; Parts = parts;
        }
        public VolumeIndex[] Volumes { get; }
        /// <summary>Todos os itens em ordem de nome.</summary>
        public long[] Refs { get; }
        public OrderPart[] Parts { get; }
        /// <summary>Posição de cada item na ordem por caminho; calculada na primeira vez e válida para <see cref="PathStamp"/>.</summary>
        public int[][]? PathRanks;
        public long PathStamp;

        /// <summary>Itens novos ou renomeados desde a construção.</summary>
        public int Unranked
        {
            get
            {
                int n = 0;
                for (int v = 0; v < Volumes.Length; v++) n += Volumes[v].Count - Parts[v].Ranks.Length + Parts[v].Moved.Count;
                return n;
            }
        }
    }
}

/// <summary>Posição de cada slot de um volume na ordem global por nome. Alterado só com o lock de escrita do volume.</summary>
internal sealed class OrderPart
{
    public const int NoRank = -1;
    public OrderPart(int[] ranks) => Ranks = ranks;
    /// <summary>Slot → posição (<see cref="NoRank"/> = fora da ordem). Slots além do fim são novos.</summary>
    public int[] Ranks { get; }
    /// <summary>Slots renomeados depois que a ordem foi feita.</summary>
    public List<int> Moved { get; } = new();
    public bool HasDeleted { get; set; }

    public void Unrank(int slot)
    {
        if (slot >= Ranks.Length || Ranks[slot] == NoRank) return;
        Ranks[slot] = NoRank;
        Moved.Add(slot);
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
