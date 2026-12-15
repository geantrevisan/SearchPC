namespace SearchPC.Core.Indexing;

[Flags]
public enum EntryFlags : byte
{
    None = 0,
    Directory = 1,
    Deleted = 2,
    Hidden = 4,
    System = 8,
    ReparsePoint = 16,
}

public enum VolumeMode : byte
{
    /// <summary>Lido diretamente da MFT via FSCTL_ENUM_USN_DATA e monitorado pelo USN Journal (como o Everything).</summary>
    Ntfs = 0,
    /// <summary>Varredura de diretórios + FileSystemWatcher (volumes não-NTFS ou sem privilégio de administrador).</summary>
    Scan = 1,
}

/// <summary>
/// Índice em memória de um volume, organizado como "struct of arrays" para ocupar pouca memória
/// (milhões de entradas) e permitir varreduras paralelas muito rápidas.
/// Mutação: segure <see cref="Lock"/> em modo escrita. Leitura/pesquisa: modo leitura.
/// </summary>
public sealed class VolumeIndex
{
    public static readonly char Sep = Path.DirectorySeparatorChar;
    /// <summary>Windows e macOS (APFS/HFS+ padrão) não diferenciam maiúsculas em nomes; Linux diferencia.</summary>
    public static readonly bool IgnoreCase = !OperatingSystem.IsLinux();
    public static StringComparison NameComparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer NameComparer => IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public const int RootSlot = 0;

    internal ulong[]? Ids;      // só no modo NTFS (FRN); na varredura o id é o próprio slot
    internal int[] Parents;
    internal string[] Names;
    internal EntryFlags[] Flags;
    internal long[] Sizes;      // -1 = desconhecido / pasta
    internal long[] Modified;   // FILETIME UTC, 0 = desconhecido
    internal long[] Created;    // FILETIME UTC, 0 = desconhecido

    private string?[] _dirPaths;
    private ulong[]? _pendingParentIds;
    private int _count;
    private int _liveCount;
    private long _version;
    private readonly Dictionary<ulong, int>? _idMap;
    // filhos de cada pasta como lista encadeada (8 bytes por entrada, bem menos que um dicionário);
    // criada sob demanda para localizar caminhos (watcher / reconciliação)
    private int[]? _firstChild;
    private int[]? _nextSibling;

    public string Root { get; }
    public VolumeMode Mode { get; }
    public ulong RootId { get; private set; }
    public ulong JournalId { get; set; }
    public long NextUsn { get; set; }
    public bool MetadataComplete { get; set; }

    public ReaderWriterLockSlim Lock { get; } = new(LockRecursionPolicy.SupportsRecursion);

    /// <summary>Número de slots (inclui entradas excluídas).</summary>
    public int Count => Volatile.Read(ref _count);
    /// <summary>Número de arquivos e pastas existentes.</summary>
    public int LiveCount => Volatile.Read(ref _liveCount);
    public long Version => Interlocked.Read(ref _version);

    public VolumeIndex(string root, VolumeMode mode, int capacity = 1 << 16, bool trackIds = false)
    {
        if (!root.EndsWith(Sep)) root += Sep;
        Root = root;
        Mode = mode;
        capacity = Math.Max(capacity, 16);
        if (trackIds) Ids = new ulong[capacity];
        Parents = new int[capacity];
        Names = new string[capacity];
        Flags = new EntryFlags[capacity];
        Sizes = new long[capacity];
        Modified = new long[capacity];
        Created = new long[capacity];
        _dirPaths = new string?[capacity];
        if (trackIds) _idMap = new Dictionary<ulong, int>(capacity);

        // slot 0 = raiz do volume
        string rootName = root.Length > 1 ? root.TrimEnd(Sep) : root;
        AddCore(0, -1, rootName, EntryFlags.Directory, -1, 0, 0);
        _dirPaths[0] = Root;
    }

    public bool TracksIds => _idMap != null;

    // ------------------------------------------------------------------ acesso

    public string Name(int slot) => Names[slot];
    public int Parent(int slot) => Parents[slot];
    public ulong Id(int slot) => Ids != null ? Ids[slot] : (ulong)slot;
    public EntryFlags FlagsOf(int slot) => Flags[slot];
    public bool IsDirectory(int slot) => (Flags[slot] & EntryFlags.Directory) != 0;
    public bool IsDeleted(int slot) => (Flags[slot] & EntryFlags.Deleted) != 0;
    public long Size(int slot) => Sizes[slot];
    public long ModifiedTime(int slot) => Modified[slot];
    public long CreatedTime(int slot) => Created[slot];

    public bool TryGetSlot(ulong id, out int slot)
    {
        if (_idMap == null) { slot = -1; return false; }
        return _idMap.TryGetValue(id, out slot);
    }

    /// <summary>Caminho completo de uma pasta (com cache).</summary>
    public string GetDirectoryPath(int slot)
    {
        if (slot <= RootSlot) return Root;
        var cache = _dirPaths;
        if (slot < cache.Length)
        {
            var cached = cache[slot];
            if (cached != null) return cached;
        }
        string parent = GetDirectoryPath(Parents[slot]);
        string path = Combine(parent, Names[slot]);
        if (slot < cache.Length) cache[slot] = path;
        return path;
    }

    public string GetFullPath(int slot)
    {
        if (slot == RootSlot) return Root;
        if ((Flags[slot] & EntryFlags.Directory) != 0) return GetDirectoryPath(slot);
        return Combine(GetDirectoryPath(Parents[slot]), Names[slot]);
    }

    /// <summary>Pasta que contém a entrada.</summary>
    public string GetParentPath(int slot) => slot == RootSlot ? "" : GetDirectoryPath(Parents[slot]);

    internal static string Combine(string dir, string name)
        => dir.Length > 0 && dir[^1] == Sep ? dir + name : dir + Sep + name;

    // ------------------------------------------------------------------ mutação

    private void EnsureCapacity(int needed)
    {
        if (needed <= Parents.Length) return;
        int n = Math.Max(needed, Parents.Length * 2);
        if (Ids != null) Array.Resize(ref Ids, n);
        Array.Resize(ref Parents, n);
        Array.Resize(ref Names, n);
        Array.Resize(ref Flags, n);
        Array.Resize(ref Sizes, n);
        Array.Resize(ref Modified, n);
        Array.Resize(ref Created, n);
        Array.Resize(ref _dirPaths, n);
        if (_pendingParentIds != null) Array.Resize(ref _pendingParentIds, n);
        if (_firstChild != null)
        {
            int old = _firstChild.Length;
            Array.Resize(ref _firstChild, n);
            Array.Resize(ref _nextSibling, n);
            Array.Fill(_firstChild, -1, old, n - old);
        }
    }

    private int AddCore(ulong id, int parent, string name, EntryFlags flags, long size, long mtime, long ctime)
    {
        int slot = _count;
        EnsureCapacity(slot + 1);
        if (Ids != null) Ids[slot] = id;
        Parents[slot] = parent;
        Names[slot] = name;
        Flags[slot] = flags;
        Sizes[slot] = (flags & EntryFlags.Directory) != 0 ? -1 : size;
        Modified[slot] = mtime;
        Created[slot] = ctime;
        Volatile.Write(ref _count, slot + 1);
        if ((flags & EntryFlags.Deleted) == 0) _liveCount++;
        return slot;
    }

    /// <summary>Adiciona uma entrada cujo pai já é conhecido.</summary>
    public int Add(ulong id, int parentSlot, string name, EntryFlags flags, long size = -1, long mtime = 0, long ctime = 0)
    {
        int slot = AddCore(id, parentSlot, name, flags, size, mtime, ctime);
        if (_idMap != null) _idMap[id] = slot;
        Link(slot, parentSlot);
        Interlocked.Increment(ref _version);
        return slot;
    }

    /// <summary>Usado durante a enumeração da MFT: o pai é referenciado por FRN e resolvido depois.</summary>
    internal int AddPending(ulong id, ulong parentId, string name, EntryFlags flags)
    {
        _pendingParentIds ??= new ulong[Parents.Length];
        int slot = AddCore(id, -1, name, flags, -1, 0, 0);
        _pendingParentIds[slot] = parentId;
        _idMap![id] = slot;
        return slot;
    }

    internal void SetRootId(ulong id)
    {
        RootId = id;
        if (Ids != null) Ids[RootSlot] = id;
        if (_idMap != null) _idMap[id] = RootSlot;
    }

    /// <summary>Converte os FRNs dos pais em slots após a enumeração inicial.</summary>
    internal void ResolvePendingParents()
    {
        if (_pendingParentIds == null) return;
        for (int i = 1; i < _count; i++)
        {
            if (Parents[i] != -1) continue;
            Parents[i] = _idMap!.TryGetValue(_pendingParentIds[i], out int p) && p != i ? p : RootSlot;
        }
        _pendingParentIds = null;
        BreakCycles();
        Interlocked.Increment(ref _version);
    }

    /// <summary>Proteção contra cadeias de pais circulares (MFT inconsistente).</summary>
    private void BreakCycles()
    {
        var state = new byte[_count]; // 0 = ?, 1 = em visita, 2 = ok
        state[RootSlot] = 2;
        var stack = new List<int>();
        for (int i = 1; i < _count; i++)
        {
            if (state[i] == 2) continue;
            stack.Clear();
            int cur = i;
            while (state[cur] == 0)
            {
                state[cur] = 1;
                stack.Add(cur);
                cur = Parents[cur];
                if (cur < 0) { cur = RootSlot; break; }
            }
            if (state[cur] == 1) Parents[cur] = RootSlot; // ciclo
            foreach (int s in stack) state[s] = 2;
        }
    }

    public void Remove(int slot)
    {
        if (slot <= RootSlot || IsDeleted(slot)) return;
        Flags[slot] |= EntryFlags.Deleted;
        _liveCount--;
        if (Ids != null) _idMap?.Remove(Ids[slot]);
        // continua na lista de filhos do pai; é retirado dela na próxima passagem (FindChild/GetChildren).
        // Não invalida o cache de caminhos: os descendentes de uma pasta excluída também são excluídos.
        Interlocked.Increment(ref _version);
    }

    public void Move(int slot, int newParent, string newName)
    {
        if (slot <= RootSlot) return;
        if (newParent == slot) newParent = RootSlot;
        if (Parents[slot] == newParent && Names[slot] == newName) return;
        if (Parents[slot] != newParent) { Unlink(slot, Parents[slot]); Parents[slot] = newParent; Link(slot, newParent); }
        Names[slot] = newName;
        if (IsDirectory(slot)) InvalidatePaths();
        Interlocked.Increment(ref _version);
    }

    public void SetFlags(int slot, EntryFlags flags)
    {
        var deleted = Flags[slot] & EntryFlags.Deleted;
        Flags[slot] = (flags & ~EntryFlags.Deleted) | deleted;
    }

    /// <summary>Atualiza tamanho/datas. Pode ser chamado com o lock em modo leitura (escrita atômica por elemento).</summary>
    public void SetMetadata(int slot, long size, long mtime, long ctime)
    {
        if ((uint)slot >= (uint)Count) return;
        Sizes[slot] = IsDirectory(slot) ? -1 : size;
        Modified[slot] = mtime;
        Created[slot] = ctime;
    }

    public void InvalidatePaths() => Array.Clear(_dirPaths, 1, _dirPaths.Length - 1);

    /// <summary>Marca como excluídas as entradas cujo algum ancestral foi excluído.</summary>
    public int RemoveOrphans()
    {
        int n = _count, removed = 0;
        var state = new byte[n]; // 0 desconhecido, 1 vivo, 2 morto
        state[RootSlot] = 1;
        var chain = new List<int>();
        for (int i = 1; i < n; i++)
        {
            if (state[i] != 0) continue;
            chain.Clear();
            int cur = i;
            byte result;
            while (true)
            {
                if (cur < 0) { result = 1; break; }
                if (state[cur] != 0) { result = state[cur]; break; }
                if (IsDeleted(cur)) { state[cur] = 2; result = 2; break; }
                chain.Add(cur);
                cur = Parents[cur];
            }
            foreach (int s in chain)
            {
                state[s] = result;
                if (result == 2 && !IsDeleted(s)) { Remove(s); removed++; }
            }
        }
        return removed;
    }

    // ------------------------------------------------------------------ busca por caminho

    private void EnsureChildren()
    {
        if (_firstChild != null) return;
        int cap = Parents.Length;
        var first = new int[cap];
        var next = new int[cap];
        Array.Fill(first, -1);
        for (int i = _count - 1; i >= 1; i--)
        {
            if (IsDeleted(i)) continue;
            int p = Parents[i];
            if (p < 0) continue;
            next[i] = first[p];
            first[p] = i;
        }
        _nextSibling = next;
        _firstChild = first;
    }

    private void Link(int slot, int parent)
    {
        if (_firstChild == null || parent < 0) return;
        _nextSibling![slot] = _firstChild[parent];
        _firstChild[parent] = slot;
    }

    private void Unlink(int slot, int parent)
    {
        if (_firstChild == null || parent < 0) return;
        int prev = -1;
        for (int c = _firstChild[parent]; c >= 0; prev = c, c = _nextSibling![c])
        {
            if (c != slot) continue;
            if (prev < 0) _firstChild[parent] = _nextSibling![c]; else _nextSibling![prev] = _nextSibling[c];
            return;
        }
    }

    /// <summary>Filhos existentes de uma pasta. Retira da lista os excluídos (requer lock de escrita).</summary>
    public void GetChildren(int parent, List<int> into)
    {
        into.Clear();
        EnsureChildren();
        int prev = -1;
        for (int c = _firstChild![parent]; c >= 0; c = _nextSibling![c])
        {
            if (IsDeleted(c) || Parents[c] != parent)
            {
                if (prev < 0) _firstChild[parent] = _nextSibling![c]; else _nextSibling![prev] = _nextSibling[c];
                continue;
            }
            into.Add(c);
            prev = c;
        }
    }

    public int FindChild(int parent, string name)
    {
        EnsureChildren();
        int prev = -1;
        for (int c = _firstChild![parent]; c >= 0; c = _nextSibling![c])
        {
            if (IsDeleted(c) || Parents[c] != parent)
            {
                if (prev < 0) _firstChild[parent] = _nextSibling![c]; else _nextSibling![prev] = _nextSibling[c];
                continue;
            }
            if (string.Equals(Names[c], name, NameComparison)) return c;
            prev = c;
        }
        return -1;
    }

    /// <summary>Encontra o slot de um caminho absoluto dentro deste volume (-1 se não existir).</summary>
    public int FindByPath(string fullPath)
    {
        if (!fullPath.StartsWith(Root.TrimEnd(Sep), NameComparison)) return -1;
        string rel = fullPath.Length > Root.Length ? fullPath[Root.Length..] : "";
        int slot = RootSlot;
        foreach (var part in rel.Split(Sep, StringSplitOptions.RemoveEmptyEntries))
        {
            slot = FindChild(slot, part);
            if (slot < 0) return -1;
        }
        return slot;
    }

    public List<int> DirectorySlots()
    {
        var list = new List<int>();
        int n = Count;
        for (int i = 0; i < n; i++)
            if ((Flags[i] & (EntryFlags.Directory | EntryFlags.Deleted)) == EntryFlags.Directory) list.Add(i);
        return list;
    }
}
