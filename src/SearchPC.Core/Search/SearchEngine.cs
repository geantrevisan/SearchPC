using System.Diagnostics;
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
    /// <summary>Referências compactadas (volume &lt;&lt; 32 | slot). Use <see cref="FileIndex.VolumeOf"/> / <see cref="FileIndex.SlotOf"/>.</summary>
    public long[] Items { get; }
    public int Count { get; }
    public TimeSpan Elapsed { get; }
    public QueryNode Query { get; }

    public (VolumeIndex volume, int slot) Resolve(int index)
    {
        long r = Items[index];
        return (Volumes[FileIndex.VolumeOf(r)], FileIndex.SlotOf(r));
    }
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

        var order = index.Order;
        var volumes = index.Volumes;
        bool useOrder = request.Sort == SortKey.Name && order != null && ReferenceEquals(order.Volumes, volumes);
        if (volumes.Length == 0) return SearchResult.Empty;

        foreach (var v in volumes) v.Lock.EnterReadLock();
        try
        {
            List<long> results;
            if (useOrder)
            {
                List<long> tail;
                if (node is MatchAllNode)
                {
                    results = ScanRefs(order!.Refs, volumes, node, ct);
                    tail = new List<long>();
                    for (int vi = 0; vi < volumes.Length; vi++)
                        for (int s = order.CountsAtBuild[vi]; s < volumes[vi].Count; s++)
                            if (!volumes[vi].IsDeleted(s)) tail.Add(FileIndex.Pack(vi, s));
                }
                else
                {
                    // varre na ordem física (amigável ao cache) e ordena pelo "rank" pré-calculado
                    var found = ScanVolumes(volumes, node, ct);
                    var keys = new int[found.Count];
                    var arr = found.ToArray();
                    tail = new List<long>();
                    for (int i = 0; i < arr.Length; i++)
                    {
                        int vi = FileIndex.VolumeOf(arr[i]), s = FileIndex.SlotOf(arr[i]);
                        keys[i] = s < order!.CountsAtBuild[vi] ? order.Ranks[vi][s] : int.MaxValue;
                    }
                    Array.Sort(keys, arr);
                    int ranked = Array.IndexOf(keys, int.MaxValue);
                    if (ranked < 0) ranked = arr.Length;
                    results = new List<long>(arr.Length);
                    for (int i = 0; i < ranked; i++) results.Add(arr[i]);
                    for (int i = ranked; i < arr.Length; i++) tail.Add(arr[i]);
                }
                if (tail.Count > 0)
                {
                    SortRefs(tail, volumes, SortKey.Name);
                    results = Merge(results, tail, volumes);
                }
            }
            else
            {
                results = ScanVolumes(volumes, node, ct);
                SortRefs(results, volumes, request.Sort);
            }

            ct.ThrowIfCancellationRequested();
            if (request.Descending) results.Reverse();
            int count = Math.Min(results.Count, request.MaxResults);
            var items = count == results.Count ? results.ToArray() : results.GetRange(0, count).ToArray();
            return new SearchResult(volumes, items, count, sw.Elapsed, node);
        }
        finally
        {
            foreach (var v in volumes) v.Lock.ExitReadLock();
        }
    }

    private static List<long> ScanRefs(long[] refs, VolumeIndex[] volumes, QueryNode node, CancellationToken ct)
    {
        int chunks = (refs.Length + ChunkSize - 1) / ChunkSize;
        var parts = new List<long>[chunks];
        bool matchAll = node is MatchAllNode;
        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct }, c =>
        {
            var local = new List<long>();
            int end = Math.Min(refs.Length, (c + 1) * ChunkSize);
            for (int i = c * ChunkSize; i < end; i++)
            {
                long r = refs[i];
                var vol = volumes[FileIndex.VolumeOf(r)];
                int s = FileIndex.SlotOf(r);
                if (vol.IsDeleted(s)) continue;
                if (matchAll || node.Match(vol, s)) local.Add(r);
                if ((i & 4095) == 0 && ct.IsCancellationRequested) return;
            }
            parts[c] = local;
        });
        ct.ThrowIfCancellationRequested();
        return Concat(parts);
    }

    private static List<long> ScanVolumes(VolumeIndex[] volumes, QueryNode node, CancellationToken ct)
    {
        var work = new List<(int vol, int start, int end)>();
        for (int vi = 0; vi < volumes.Length; vi++)
        {
            int n = volumes[vi].Count;
            for (int s = 1; s < n; s += ChunkSize) work.Add((vi, s, Math.Min(n, s + ChunkSize)));
        }
        var parts = new List<long>[work.Count];
        Parallel.For(0, work.Count, new ParallelOptions { CancellationToken = ct }, w =>
        {
            var (vi, start, end) = work[w];
            var vol = volumes[vi];
            var local = new List<long>();
            for (int s = start; s < end; s++)
            {
                if (vol.IsDeleted(s)) continue;
                if (node.Match(vol, s)) local.Add(FileIndex.Pack(vi, s));
                if ((s & 4095) == 0 && ct.IsCancellationRequested) return;
            }
            parts[w] = local;
        });
        ct.ThrowIfCancellationRequested();
        return Concat(parts);
    }

    private static List<long> Concat(List<long>[] parts)
    {
        int total = 0;
        foreach (var p in parts) total += p?.Count ?? 0;
        var all = new List<long>(total);
        foreach (var p in parts) if (p != null) all.AddRange(p);
        return all;
    }

    private static List<long> Merge(List<long> a, List<long> b, VolumeIndex[] volumes)
    {
        var res = new List<long>(a.Count + b.Count);
        int i = 0, j = 0;
        while (i < a.Count && j < b.Count)
        {
            if (NameComparer.Instance.Compare(NameOf(a[i], volumes), NameOf(b[j], volumes)) <= 0) res.Add(a[i++]);
            else res.Add(b[j++]);
        }
        while (i < a.Count) res.Add(a[i++]);
        while (j < b.Count) res.Add(b[j++]);
        return res;
    }

    private static string NameOf(long r, VolumeIndex[] volumes) => volumes[FileIndex.VolumeOf(r)].Names[FileIndex.SlotOf(r)];

    public static void SortRefs(List<long> refs, VolumeIndex[] volumes, SortKey key)
    {
        if (refs.Count < 2) return;
        var arr = refs.ToArray();
        switch (key)
        {
            case SortKey.Size:
            case SortKey.DateModified:
            case SortKey.DateCreated:
            {
                // ordena por nome primeiro (estável para empates) e depois pela chave numérica
                SortByName(arr, volumes);
                var keys = new long[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                {
                    var v = volumes[FileIndex.VolumeOf(arr[i])];
                    int s = FileIndex.SlotOf(arr[i]);
                    keys[i] = key switch
                    {
                        SortKey.Size => v.Sizes[s],
                        SortKey.DateModified => v.Modified[s],
                        _ => v.Created[s],
                    };
                }
                var idx = Enumerable.Range(0, arr.Length).ToArray();
                Array.Sort(idx, (x, y) => { int c = keys[x].CompareTo(keys[y]); return c != 0 ? c : x.CompareTo(y); });
                var sorted = new long[arr.Length];
                for (int i = 0; i < idx.Length; i++) sorted[i] = arr[idx[i]];
                arr = sorted;
                break;
            }
            case SortKey.Path:
            {
                var keys = new string[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                {
                    var v = volumes[FileIndex.VolumeOf(arr[i])];
                    keys[i] = v.GetFullPath(FileIndex.SlotOf(arr[i]));
                }
                Array.Sort(keys, arr, NameComparer.Instance);
                break;
            }
            case SortKey.Extension:
            {
                SortByName(arr, volumes);
                var keys = new string[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                {
                    var v = volumes[FileIndex.VolumeOf(arr[i])];
                    int s = FileIndex.SlotOf(arr[i]);
                    keys[i] = v.IsDirectory(s) ? "" : FileTypes.ExtensionOf(v.Names[s]).ToString();
                }
                var idx = Enumerable.Range(0, arr.Length).ToArray();
                Array.Sort(idx, (x, y) => { int c = string.Compare(keys[x], keys[y], StringComparison.OrdinalIgnoreCase); return c != 0 ? c : x.CompareTo(y); });
                var sorted = new long[arr.Length];
                for (int i = 0; i < idx.Length; i++) sorted[i] = arr[idx[i]];
                arr = sorted;
                break;
            }
            default:
                SortByName(arr, volumes);
                break;
        }
        refs.Clear();
        refs.AddRange(arr);
    }

    private static void SortByName(long[] arr, VolumeIndex[] volumes)
    {
        var keys = new string[arr.Length];
        for (int i = 0; i < arr.Length; i++) keys[i] = NameOf(arr[i], volumes);
        Array.Sort(keys, arr, NameComparer.Instance);
    }
}
