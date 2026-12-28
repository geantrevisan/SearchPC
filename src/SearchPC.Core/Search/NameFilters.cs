using System.Buffers;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Search;

/// <summary>
/// Condição que depende só do nome. Em vez de testar item por item, é avaliada uma vez por nome distinto
/// (em paralelo) e vira um mapa de bits; testar um item passa a ser ler um bit.
/// </summary>
public abstract class NameNode : QueryNode
{
    private ulong[][] _hits = Array.Empty<ulong[]>();
    private const int ChunkNames = 1 << 14; // múltiplo de 64: cada bloco escreve em palavras próprias

    internal override void Prepare(SearchContext ctx)
    {
        var volumes = ctx.Volumes;
        _hits = new ulong[volumes.Length][];
        var work = new List<(int vol, int start, int end)>();
        for (int v = 0; v < volumes.Length; v++)
        {
            int n = volumes[v].NameTable.Count;
            _hits[v] = new ulong[(n + 63) / 64];
            for (int i = 0; i < n; i += ChunkNames) work.Add((v, i, Math.Min(n, i + ChunkNames)));
        }
        ctx.ForEach(work.Count, w => Evaluate(volumes[work[w].vol].NameTable, work[w].start, work[w].end, _hits[work[w].vol]));
    }

    internal override void Release() => _hits = Array.Empty<ulong[]>();

    /// <summary>Marca em <paramref name="hits"/> os nomes de [start, end) que atendem à condição.</summary>
    internal abstract void Evaluate(NameTable names, int start, int end, ulong[] hits);

    protected static void Mark(ulong[] hits, int id) => hits[id >> 6] |= 1UL << (id & 63);

    internal bool NameMatches(int vi, VolumeIndex v, int slot)
    {
        int id = v.NameIds[slot];
        return (_hits[vi][id >> 6] & (1UL << (id & 63))) != 0;
    }

    public override bool Match(int vi, VolumeIndex v, int slot) => NameMatches(vi, v, slot);

    /// <summary>
    /// Procura <paramref name="needle"/> nos nomes dobrados varrendo o bloco inteiro de uma vez.
    /// <paramref name="verify"/> confirma cada candidato quando a dobra não basta (maiúsculas, acentos, palavra inteira).
    /// </summary>
    internal static void Scan(NameTable names, int start, int end, ReadOnlySpan<byte> needle, ulong[] hits, Func<string, bool>? verify)
    {
        if (needle.IsEmpty)
        {
            for (int id = start; id < end; id++) if (verify == null || verify(names[id])) Mark(hits, id);
            return;
        }
        var offsets = names.Offsets;
        var blob = names.Blob[..offsets[end]];
        int pos = offsets[start], cur = start;
        while (true)
        {
            int i = blob[pos..].IndexOf(needle);
            if (i < 0) return;
            pos += i;
            // nome que contém a posição: vizinho próximo quase sempre; senão, busca binária
            int step = 1;
            while (cur + step <= end && offsets[cur + step] <= pos) { cur += step; step <<= 1; }
            int hi = Math.Min(end, cur + step);
            while (hi - cur > 1)
            {
                int mid = (cur + hi) >>> 1;
                if (offsets[mid] <= pos) cur = mid; else hi = mid;
            }
            if (verify == null || verify(names[cur])) Mark(hits, cur);
            if (++cur >= end) return;
            pos = offsets[cur];
        }
    }
}

/// <summary>Estado por pasta calculado sob demanda e compartilhado pelos filhos (um byte por item).</summary>
internal sealed class FolderStates
{
    private readonly byte[][] _states;

    public FolderStates(VolumeIndex[] volumes)
    {
        _states = new byte[volumes.Length][];
        for (int v = 0; v < volumes.Length; v++)
        {
            int n = volumes[v].Count;
            _states[v] = ArrayPool<byte>.Shared.Rent(n);
            Array.Clear(_states[v], 0, n);
        }
    }

    // várias threads podem calcular a mesma pasta ao mesmo tempo; todas gravam o mesmo valor
    public byte[] Of(int vi) => _states[vi];

    public void Release()
    {
        foreach (var s in _states) ArrayPool<byte>.Shared.Return(s);
    }
}

/// <summary>Monta caminhos num buffer reaproveitado por thread, sem criar strings.</summary>
internal static class PathBuffer
{
    [ThreadStatic] private static char[]? _chars;
    [ThreadStatic] private static byte[]? _bytes;
    [ThreadStatic] private static int[]? _chain;

    private static int Chain(VolumeIndex v, int slot, out int[] chain)
    {
        chain = _chain ??= new int[64];
        int n = 0;
        for (int s = slot; s > VolumeIndex.RootSlot; s = v.Parents[s])
        {
            if (n == chain.Length) { Array.Resize(ref chain, n * 2); _chain = chain; }
            chain[n++] = s;
        }
        return n;
    }

    /// <summary>Caminho completo. O conteúdo vale até a próxima chamada na mesma thread.</summary>
    public static ReadOnlySpan<char> Full(VolumeIndex v, int slot)
    {
        int depth = Chain(v, slot, out var chain);
        int need = v.Root.Length;
        for (int i = 0; i < depth; i++) need += v.Name(chain[i]).Length + 1;
        if (_chars == null || _chars.Length < need) _chars = new char[Math.Max(need, 1024)];
        var buf = _chars;
        v.Root.CopyTo(buf);
        int at = v.Root.Length;
        for (int i = depth - 1; i >= 0; i--)
        {
            string name = v.Name(chain[i]);
            name.CopyTo(buf.AsSpan(at));
            at += name.Length;
            if (i > 0) buf[at++] = VolumeIndex.Sep;
        }
        return buf.AsSpan(0, at);
    }

    /// <summary>Caminho dobrado de uma pasta, terminado no separador.</summary>
    public static ReadOnlySpan<byte> FoldedFolder(VolumeIndex v, int slot, ReadOnlySpan<byte> foldedRoot)
    {
        int depth = Chain(v, slot, out var chain);
        int need = foldedRoot.Length;
        for (int i = 0; i < depth; i++) need += v.FoldedName(chain[i]).Length + 1;
        if (_bytes == null || _bytes.Length < need) _bytes = new byte[Math.Max(need, 1024)];
        var buf = _bytes;
        foldedRoot.CopyTo(buf);
        int at = foldedRoot.Length;
        for (int i = depth - 1; i >= 0; i--)
        {
            var name = v.FoldedName(chain[i]);
            name.CopyTo(buf.AsSpan(at));
            at += name.Length;
            buf[at++] = (byte)VolumeIndex.Sep;
        }
        return buf.AsSpan(0, at);
    }
}
