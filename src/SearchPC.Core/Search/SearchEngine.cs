using System.Diagnostics;
using System.Numerics;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Search;

public enum SortKey { Name, Path, Size, Extension, DateModified, DateCreated }

public sealed record SearchRequest
{
    public string Query { get; init; } = "";
    /// <summary>Filtro adicional (ex.: "audio:"), combinado com E — igual aos "Filtros" do Everything.</summary>
    public string? Filter { get; init; }
    public SearchOptions Options { get; init; } = SearchOptions.Default;
    public SortKey Sort { get; init; } = SortKey.Name;
    public bool Descending { get; init; }
    public int MaxResults { get; init; } = int.MaxValue;
}

public sealed class SearchResult
{
    public static readonly SearchResult Empty = new(Array.Empty<VolumeIndex>(), Array.Empty<long>(), 0, TimeSpan.Zero, MatchAllNode.Instance);

    public SearchResult(VolumeIndex[] volumes, long[] items, int count, TimeSpan elapsed, QueryNode query)
    {
        Volumes = volumes; Items = items; Count = count; Elapsed = elapsed; Query = query;
    }

    public VolumeIndex[] Volumes { get; }
    /// <summary>Referências compactadas (volume &lt;&lt; 32 | slot), só leitura. Use <see cref="FileIndex.VolumeOf"/> / <see cref="FileIndex.SlotOf"/>.</summary>
    public long[] Items { get; }
    public int Count { get; }
    public TimeSpan Elapsed { get; }
    public QueryNode Query { get; }

    public (VolumeIndex volume, int slot) Resolve(int index)
    {
        long r = Items[index];
        return (Volumes[FileIndex.VolumeOf(r)], FileIndex.SlotOf(r));
    }

    /// <summary>Mesmos itens na mesma ordem (a tela não precisa ser refeita).</summary>
    public bool SameItems(SearchResult other)
        => Count == other.Count && Volumes.AsSpan().SequenceEqual(other.Volumes)
           && (ReferenceEquals(Items, other.Items) || Items.AsSpan(0, Count).SequenceEqual(other.Items.AsSpan(0, Count)));
}

public static class SearchEngine
{
    private const int ChunkSize = 1 << 15;

    public static SearchResult Search(FileIndex index, SearchRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        QueryNode node = QueryParser.Parse(request.Query, request.Options);
        if (!string.IsNullOrWhiteSpace(request.Filter))
        {
            var f = QueryParser.Parse(request.Filter, SearchOptions.Default);
            if (f is not MatchAllNode) node = node is MatchAllNode ? f : new AndNode(new[] { f, node });
        }

        while (true)
        {
            var order = index.Order;
            var volumes = order.Volumes;
            if (volumes.Length == 0) return SearchResult.Empty;
            foreach (var v in volumes) v.Lock.EnterReadLock();
            try
            {
                // uma ordem mais nova foi publicada antes de pegarmos os locks: só ela acompanha os renomeados
                if (!ReferenceEquals(order, index.Order)) continue;
                var ctx = new SearchContext(volumes, ct);
                node.Prepare(ctx);
                long[] items;
                try { items = InNameOrder(order, node, ctx); }
                finally { node.Release(); }
                ct.ThrowIfCancellationRequested();
                items = Sort(items, order, request.Sort);
                if (request.Descending) items = Reversed(items);
                return new SearchResult(volumes, items, Math.Min(items.Length, request.MaxResults), sw.Elapsed, node);
            }
            finally
            {
                foreach (var v in volumes) v.Lock.ExitReadLock();
            }
        }
    }

    // ------------------------------------------------------------------ seleção

    /// <summary>
    /// Varre os itens na ordem física (amigável ao cache) marcando um bit na posição de cada um na ordem por nome;
    /// ler os bits em sequência devolve o resultado já ordenado, sem ordenar nada.
    /// </summary>
    private static long[] InNameOrder(FileIndex.NameOrder order, QueryNode node, SearchContext ctx)
    {
        var volumes = order.Volumes;
        var tail = Tail(order, node); // itens novos/renomeados, ainda sem posição
        if (node is MatchAllNode && tail.Count == 0 && !order.Parts.Any(p => p.HasDeleted)) return order.Refs;

        var bits = new ulong[(order.Refs.Length + 63) / 64];
        var work = new List<(int vol, int start, int end)>();
        for (int vi = 0; vi < volumes.Length; vi++)
        {
            int n = order.Parts[vi].Ranks.Length;
            for (int s = 1; s < n; s += ChunkSize) work.Add((vi, s, Math.Min(n, s + ChunkSize)));
        }
        ctx.ForEach(work.Count, w =>
        {
            var (vi, start, end) = work[w];
            var vol = volumes[vi];
            var ranks = order.Parts[vi].Ranks;
            var flags = vol.Flags;
            for (int s = start; s < end; s++)
            {
                if ((flags[s] & EntryFlags.Deleted) != 0 || !node.Match(vi, vol, s)) continue;
                int rank = ranks[s];
                if (rank >= 0) Interlocked.Or(ref bits[rank >> 6], 1UL << (rank & 63));
            }
        });

        // bits → itens, em blocos paralelos (cada um sabe onde começa pela contagem dos anteriores)
        const int words = 1 << 12;
        int blocks = (bits.Length + words - 1) / words;
        var at = new int[blocks + 1];
        for (int b = 0; b < blocks; b++)
        {
            int n = 0;
            foreach (ulong w in bits.AsSpan(b * words, Math.Min(words, bits.Length - b * words))) n += BitOperations.PopCount(w);
            at[b + 1] = at[b] + n;
        }
        var refs = order.Refs;
        var items = new long[at[blocks]];
        ctx.ForEach(blocks, b =>
        {
            int o = at[b];
            for (int i = b * words, end = Math.Min(bits.Length, i + words); i < end; i++)
                for (ulong w = bits[i]; w != 0; w &= w - 1) items[o++] = refs[(i << 6) + BitOperations.TrailingZeroCount(w)];
        });
        return tail.Count == 0 ? items : Merge(items, SortByName(tail, volumes), volumes);
    }

    private static List<long> Tail(FileIndex.NameOrder order, QueryNode node)
    {
        var tail = new List<long>();
        for (int vi = 0; vi < order.Volumes.Length; vi++)
        {
            var vol = order.Volumes[vi];
            foreach (int s in order.Parts[vi].Moved) Add(s);
            for (int s = Math.Max(1, order.Parts[vi].Ranks.Length); s < vol.Count; s++) Add(s);
            void Add(int s)
            {
                if (!vol.IsDeleted(s) && node.Match(vi, vol, s)) tail.Add(FileIndex.Pack(vi, s));
            }
        }
        return tail;
    }

    private static long[] SortByName(List<long> refs, VolumeIndex[] volumes)
    {
        var names = new string[refs.Count];
        for (int i = 0; i < names.Length; i++) names[i] = NameOf(refs[i], volumes);
        var sorted = NameSort.Sort(names, 0, names.Length);
        var res = new long[names.Length];
        for (int i = 0; i < res.Length; i++) res[i] = refs[sorted[i]];
        return res;
    }

    private static long[] Merge(long[] a, long[] b, VolumeIndex[] volumes)
    {
        var res = new long[a.Length + b.Length];
        int from = 0, at = 0;
        foreach (long r in b)
        {
            string name = NameOf(r, volumes);
            int lo = from, hi = a.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (NameComparer.Instance.Compare(NameOf(a[mid], volumes), name) <= 0) lo = mid + 1; else hi = mid;
            }
            Array.Copy(a, from, res, at, lo - from);
            at += lo - from;
            from = lo;
            res[at++] = r;
        }
        Array.Copy(a, from, res, at, a.Length - from);
        return res;
    }

    private static string NameOf(long r, VolumeIndex[] volumes) => volumes[FileIndex.VolumeOf(r)].Name(FileIndex.SlotOf(r));

    private static long[] Reversed(long[] items)
    {
        var res = new long[items.Length]; // cópia: items pode ser a própria ordem global
        for (int i = 0, j = items.Length - 1; j >= 0; i++, j--) res[i] = items[j];
        return res;
    }

    // ------------------------------------------------------------------ ordenação (items chega em ordem de nome, que desempata)

    private static long[] Sort(long[] items, FileIndex.NameOrder order, SortKey sort)
    {
        if (sort == SortKey.Name || items.Length < 2) return items;
        var volumes = order.Volumes;
        var keys = new ulong[items.Length];
        if (sort == SortKey.Extension) ExtensionKeys(items, volumes, keys);
        else
        {
            var path = sort == SortKey.Path ? PathRanks(order) : null;
            for (int i = 0; i < keys.Length; i++)
            {
                int vi = FileIndex.VolumeOf(items[i]), s = FileIndex.SlotOf(items[i]);
                var v = volumes[vi];
                long key = sort switch
                {
                    SortKey.Path => path![vi][s],
                    SortKey.Size => v.Sizes[s],
                    SortKey.DateModified => v.Modified[s],
                    _ => v.Created[s],
                };
                keys[i] = (ulong)key ^ (1UL << 63); // com sinal → ordem sem sinal
            }
        }
        return RadixSort(keys, items);
    }

    /// <summary>Ordenação estável por dígitos de 11 bits; dígitos iguais em todas as chaves são pulados.</summary>
    internal static long[] RadixSort(ulong[] keys, long[] items)
    {
        const int bits = 11, size = 1 << bits, passes = 6;
        int n = keys.Length;
        var counts = new int[passes * size];
        foreach (ulong k in keys)
            for (int p = 0; p < passes; p++) counts[p * size + (int)((k >> (p * bits)) & (size - 1))]++;

        ulong[] k0 = keys, k1 = new ulong[n];
        long[] v0 = items, v1 = new long[n];
        bool owned = false; // items não pode ser alterado
        for (int p = 0; p < passes; p++)
        {
            var c = counts.AsSpan(p * size, size);
            int shift = p * bits;
            if (c[(int)((k0[0] >> shift) & (size - 1))] == n) continue;
            int sum = 0;
            for (int i = 0; i < size; i++) { int x = c[i]; c[i] = sum; sum += x; }
            for (int i = 0; i < n; i++)
            {
                int o = c[(int)((k0[i] >> shift) & (size - 1))]++;
                k1[o] = k0[i];
                v1[o] = v0[i];
            }
            (k0, k1) = (k1, k0);
            (v0, v1) = (v1, owned ? v0 : new long[n]);
            owned = true;
        }
        return v0;
    }

    private static void ExtensionKeys(long[] items, VolumeIndex[] volumes, ulong[] keys)
    {
        // extensão de cada nome distinto (0 = ainda não vista, 1 = sem extensão)
        var byName = volumes.Select(v => new int[v.NameTable.Count]).ToArray();
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var shorts = new Dictionary<ulong, int>();
        var exts = new List<string> { "" };
        for (int i = 0; i < items.Length; i++)
        {
            int vi = FileIndex.VolumeOf(items[i]), s = FileIndex.SlotOf(items[i]);
            var v = volumes[vi];
            if (v.IsDirectory(s)) { keys[i] = 0; continue; }
            ref int id = ref byName[vi][v.NameIds[s]];
            if (id == 0)
            {
                var ext = FileTypes.ExtensionOf(v.Name(s));
                ulong pack = FileTypes.Pack(ext);
                if (ext.IsEmpty) id = 1;
                else if (pack == 0 || !shorts.TryGetValue(pack, out id))
                {
                    string text = ext.ToString();
                    if (!ids.TryGetValue(text, out id)) { exts.Add(text); id = ids[text] = exts.Count; }
                    if (pack != 0) shorts[pack] = id;
                }
            }
            keys[i] = (ulong)(id - 1);
        }
        var rank = new ulong[exts.Count];
        ulong r = 0;
        foreach (int e in Enumerable.Range(1, exts.Count - 1).OrderBy(e => exts[e], StringComparer.OrdinalIgnoreCase)) rank[e] = ++r;
        for (int i = 0; i < keys.Length; i++) keys[i] = rank[keys[i]];
    }

    /// <summary>
    /// Posição de cada item numa caminhada pela árvore com os irmãos em ordem de nome: é a ordem por caminho,
    /// pasta por pasta, sem montar nem comparar caminhos. Fica guardada até a estrutura mudar.
    /// </summary>
    private static int[][] PathRanks(FileIndex.NameOrder order)
    {
        var volumes = order.Volumes;
        long stamp = 1;
        foreach (var v in volumes) stamp += v.Version;
        lock (order)
        {
            if (order.PathRanks != null && order.PathStamp == stamp) return order.PathRanks;
            var all = InNameOrder(order, MatchAllNode.Instance, new SearchContext(volumes, CancellationToken.None));
            var first = volumes.Select(v => { var a = new int[v.Count]; Array.Fill(a, -1); return a; }).ToArray();
            var next = volumes.Select(v => new int[v.Count]).ToArray();
            for (int i = all.Length - 1; i >= 0; i--)
            {
                int vi = FileIndex.VolumeOf(all[i]), s = FileIndex.SlotOf(all[i]);
                int p = Math.Max(0, volumes[vi].Parents[s]);
                next[vi][s] = first[vi][p];
                first[vi][p] = s;
            }
            var ranks = new int[volumes.Length][];
            int rank = 0;
            foreach (int vi in Enumerable.Range(0, volumes.Length).OrderBy(i => volumes[i].Root, NameComparer.Instance))
            {
                var r = ranks[vi] = new int[volumes[vi].Count];
                var parents = volumes[vi].Parents;
                int cur = first[vi][VolumeIndex.RootSlot];
                while (cur > 0)
                {
                    r[cur] = rank++;
                    if (first[vi][cur] > 0) { cur = first[vi][cur]; continue; }
                    while (cur > 0 && next[vi][cur] < 0) cur = Math.Max(0, parents[cur]);
                    if (cur > 0) cur = next[vi][cur];
                }
            }
            order.PathRanks = ranks;
            order.PathStamp = stamp;
            return ranks;
        }
    }
}
