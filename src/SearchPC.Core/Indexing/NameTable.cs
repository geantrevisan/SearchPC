using System.Runtime.InteropServices;
using SearchPC.Core.Search;

namespace SearchPC.Core.Indexing;

/// <summary>
/// Nomes distintos de um volume. Em um disco típico só ~40% dos nomes são distintos (index.js, README.md…),
/// então cada nome é guardado — e pesquisado — uma única vez. Além da string original, mantém a versão
/// "dobrada" (minúscula, sem acento, UTF-8) de todos os nomes num único bloco contíguo, separado por zeros:
/// procurar um texto é varrer memória linear, sem saltar de string em string.
/// Só cresce; nomes sem uso somem ao salvar/recarregar. Mutação: lock de escrita do volume.
/// </summary>
internal sealed class NameTable
{
    private string[] _strings;
    private int[] _offsets;     // início de cada nome em _blob; o fim é _offsets[id + 1] - 1 (o zero final)
    private byte[] _blob;
    private int _count;
    private int[]? _buckets;    // hash de endereçamento aberto (id + 1); criado no primeiro Intern
    private int[] _sorted = Array.Empty<int>();
    private readonly object _sortGate = new();

    public NameTable(int capacity)
    {
        capacity = Math.Max(capacity, 16);
        _strings = new string[capacity];
        _offsets = new int[capacity + 1];
        _blob = new byte[capacity * 16];
    }

    public int Count => Volatile.Read(ref _count);
    public string this[int id] => Volatile.Read(ref _strings)[id];

    /// <summary>Nome dobrado (minúsculo, sem acento), em UTF-8.</summary>
    public ReadOnlySpan<byte> Folded(int id) => _blob.AsSpan(_offsets[id], _offsets[id + 1] - _offsets[id] - 1);
    public ReadOnlySpan<byte> Blob => _blob;
    public ReadOnlySpan<int> Offsets => _offsets;

    public int Intern(ReadOnlySpan<char> name) => Intern(name, null);
    public int Intern(string name) => Intern(name, name);

    private int Intern(ReadOnlySpan<char> name, string? instance)
    {
        if (_buckets == null || (_count + 1) * 3L > _buckets.Length * 2L) Rehash();
        int mask = _buckets!.Length - 1;
        int i = string.GetHashCode(name) & mask;
        for (; _buckets[i] != 0; i = (i + 1) & mask)
        {
            int id = _buckets[i] - 1;
            if (name.SequenceEqual(_strings[id])) return id;
        }
        int added = Append(instance ?? name.ToString());
        _buckets[i] = added + 1;
        return added;
    }

    /// <summary>Acrescenta sem procurar repetidos (carga do disco, onde já são distintos).</summary>
    public int Append(string name)
    {
        int id = _count;
        if (id == _strings.Length)
        {
            int n = Grow(id);
            Array.Resize(ref _strings, n);
            Array.Resize(ref _offsets, n + 1);
        }
        int start = _offsets[id];
        long need = (long)start + TextFold.MaxBytes(name.Length) + 1;
        if (need > _blob.Length) Array.Resize(ref _blob, (int)Math.Min(Array.MaxLength, Math.Max(need, Grow(_blob.Length))));
        int len = TextFold.Fold(name, _blob.AsSpan(start));
        _blob[start + len] = 0;
        _offsets[id + 1] = start + len + 1;
        _strings[id] = name;
        Volatile.Write(ref _count, id + 1);
        return id;
    }

    /// <summary>Dobra enquanto é pequeno, depois cresce 25% por vez (menos memória ociosa).</summary>
    internal static int Grow(int n) => (int)Math.Min(Array.MaxLength, n < 1 << 20 ? Math.Max(16, n * 2L) : n + n / 4L);

    private void Rehash()
    {
        int size = 64;
        while (size < (_count + 1) * 2L) size <<= 1;
        var buckets = new int[size];
        int mask = size - 1;
        for (int id = 0; id < _count; id++)
        {
            int i = string.GetHashCode(_strings[id]) & mask;
            while (buckets[i] != 0) i = (i + 1) & mask;
            buckets[i] = id + 1;
        }
        _buckets = buckets;
    }

    public void TrimExcess()
    {
        if (_strings.Length > _count + _count / 8 + 64)
        {
            Array.Resize(ref _strings, _count + 64);
            Array.Resize(ref _offsets, _count + 65);
        }
        int used = _offsets[_count];
        if (_blob.Length > used + used / 8 + 4096) Array.Resize(ref _blob, used + 4096);
    }

    /// <summary>Informa que os ids já estão em ordem alfabética (é assim que o arquivo é gravado).</summary>
    public void MarkSorted()
    {
        for (int i = 1; i < _count; i++)
            if (NameComparer.Instance.Compare(_strings[i - 1], _strings[i]) > 0) return;
        var ids = new int[_count];
        for (int i = 0; i < ids.Length; i++) ids[i] = i;
        lock (_sortGate) _sorted = ids;
    }

    /// <summary>
    /// Ids em ordem alfabética. Como a tabela só cresce, apenas os nomes novos são ordenados
    /// e intercalados com a ordem anterior. Pode ser chamado sem o lock do volume.
    /// </summary>
    public int[] Sorted()
    {
        lock (_sortGate)
        {
            int n = Count;
            var strings = Volatile.Read(ref _strings);
            int known = _sorted.Length;
            if (n == known) return _sorted;
            var added = NameSort.Sort(strings, known, n - known);
            if (known == 0) return _sorted = added;

            var merged = new int[n];
            int from = 0, at = 0;
            foreach (int id in added)
            {
                // busca exponencial + binária: poucos nomes novos = poucas comparações
                string name = strings[id];
                int lo = from, step = 1;
                while (lo + step <= known && NameComparer.Instance.Compare(strings[_sorted[lo + step - 1]], name) <= 0) { lo += step; step <<= 1; }
                int hi = Math.Min(known, lo + step - 1);
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (NameComparer.Instance.Compare(strings[_sorted[mid]], name) <= 0) lo = mid + 1; else hi = mid;
                }
                Array.Copy(_sorted, from, merged, at, lo - from);
                at += lo - from;
                from = lo;
                merged[at++] = id;
            }
            Array.Copy(_sorted, from, merged, at, known - from);
            return _sorted = merged;
        }
    }
}

/// <summary>Ordenação paralela de nomes, comparando primeiro um prefixo compacto (evita ler as strings).</summary>
internal static class NameSort
{
    private readonly struct Key : IComparable<Key>
    {
        public readonly ulong Prefix;
        public readonly int Id;
        private readonly string[] _strings;
        public Key(string[] strings, int id)
        {
            _strings = strings;
            Id = id;
            string s = strings[id];
            ulong p = 0;
            for (int i = 0; i < 4; i++) p = (p << 16) | (i < s.Length ? char.ToUpperInvariant(s[i]) : 0u);
            Prefix = p;
        }
        public int CompareTo(Key o) => Prefix != o.Prefix && !HasSurrogate(Prefix) && !HasSurrogate(o.Prefix)
            ? Prefix.CompareTo(o.Prefix)
            : NameComparer.Instance.Compare(_strings[Id], o._strings[o.Id]);

        // pares substitutos são comparados pelo ponto de código inteiro: deixa para a comparação completa
        private static bool HasSurrogate(ulong p)
        {
            for (int i = 0; i < 4; i++, p >>= 16) if (char.IsSurrogate((char)p)) return true;
            return false;
        }
    }

    public static int[] Sort(string[] strings, int start, int count)
    {
        var keys = new Key[count];
        int parts = count < 20_000 ? 1 : Math.Clamp(Environment.ProcessorCount, 1, 8);
        while ((parts & (parts - 1)) != 0) parts--; // potência de 2 para intercalar em pares
        int Bound(int p) => (int)((long)count * p / parts);
        void SortPart(int p)
        {
            for (int i = Bound(p); i < Bound(p + 1); i++) keys[i] = new Key(strings, start + i);
            keys.AsSpan(Bound(p), Bound(p + 1) - Bound(p)).Sort();
        }
        if (parts == 1) SortPart(0); else Parallel.For(0, parts, SortPart);

        for (int width = 1; width < parts; width *= 2)
        {
            var into = new Key[count];
            var from = keys;
            int w = width;
            Parallel.For(0, parts / (2 * w), g =>
                Merge(from, Bound(2 * g * w), Bound((2 * g + 1) * w), Bound((2 * g + 2) * w), into));
            keys = into;
        }
        var ids = new int[count];
        for (int i = 0; i < count; i++) ids[i] = keys[i].Id;
        return ids;
    }

    private static void Merge(Key[] src, int lo, int mid, int hi, Key[] dst)
    {
        int i = lo, j = mid, k = lo;
        while (i < mid && j < hi) dst[k++] = src[i].CompareTo(src[j]) <= 0 ? src[i++] : src[j++];
        while (i < mid) dst[k++] = src[i++];
        while (j < hi) dst[k++] = src[j++];
    }
}

/// <summary>
/// FRN → slot com ~12 bytes por item (um Dictionary usa ~40). As chaves ficam no próprio índice
/// (<c>Ids</c>); aqui só há os slots, em endereçamento aberto.
/// </summary>
internal sealed class IdMap
{
    private int[] _table; // slot + 1; 0 = vazio
    private int _count;

    public IdMap(int capacity)
    {
        int size = 64;
        while (size * 2L < capacity * 3L) size <<= 1;
        _table = new int[size];
    }

    private int Home(ulong id) => (int)((id * 0x9E3779B97F4A7C15UL) >> 32) & (_table.Length - 1);

    public bool TryGet(ulong[] ids, ulong id, out int slot)
    {
        var table = _table;
        int mask = table.Length - 1;
        for (int i = Home(id); table[i] != 0; i = (i + 1) & mask)
        {
            slot = table[i] - 1;
            if (ids[slot] == id) return true;
        }
        slot = -1;
        return false;
    }

    public void Set(ulong[] ids, ulong id, int slot)
    {
        if ((_count + 1) * 4L > _table.Length * 3L) Resize(ids);
        int mask = _table.Length - 1;
        int i = Home(id);
        for (; _table[i] != 0; i = (i + 1) & mask)
            if (ids[_table[i] - 1] == id) { _table[i] = slot + 1; return; }
        _table[i] = slot + 1;
        _count++;
    }

    public void Remove(ulong[] ids, ulong id)
    {
        int mask = _table.Length - 1;
        int i = Home(id);
        while (_table[i] != 0 && ids[_table[i] - 1] != id) i = (i + 1) & mask;
        if (_table[i] == 0) return;
        _count--;
        // fecha o buraco puxando de volta os itens deslocados (sem marcas de "excluído")
        for (int j = (i + 1) & mask; _table[j] != 0; j = (j + 1) & mask)
        {
            int home = Home(ids[_table[j] - 1]);
            if (((j - home) & mask) < ((j - i) & mask)) continue;
            _table[i] = _table[j];
            i = j;
        }
        _table[i] = 0;
    }

    private void Resize(ulong[] ids)
    {
        var old = _table;
        _table = new int[old.Length * 2];
        int mask = _table.Length - 1;
        foreach (int e in old)
        {
            if (e == 0) continue;
            int i = Home(ids[e - 1]);
            while (_table[i] != 0) i = (i + 1) & mask;
            _table[i] = e;
        }
    }
}
