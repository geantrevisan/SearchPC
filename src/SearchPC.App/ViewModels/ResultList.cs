using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Threading;
using SearchPC.App.Platform;
using SearchPC.Core.Indexing;
using SearchPC.Core.Ntfs;
using SearchPC.Core.Search;

namespace SearchPC.App.ViewModels;

/// <summary>Uma linha de resultado — criada sob demanda apenas para as linhas visíveis.</summary>
public sealed class ResultItem : INotifyPropertyChanged
{
    private readonly VolumeIndex _volume;
    private readonly int _slot;
    private IImage? _icon;
    private bool _iconRequested, _metaRequested;

    public ResultItem(VolumeIndex volume, int slot, int index)
    {
        _volume = volume;
        _slot = slot;
        Index = index;
        Name = volume.Name(slot);
        IsDirectory = volume.IsDirectory(slot);
        Folder = volume.GetParentPath(slot);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Index { get; }
    public string Name { get; }
    public string Folder { get; }
    public bool IsDirectory { get; }
    public string FullPath => _volume.GetFullPath(_slot);
    public long Size => _volume.Size(_slot);
    public long ModifiedFt => _volume.ModifiedTime(_slot);

    public string SizeText { get { EnsureMetadata(); return IsDirectory ? "" : ShellActions.FormatSize(Size); } }
    public string ModifiedText { get { EnsureMetadata(); return ShellActions.FormatDate(ModifiedFt); } }
    public string Extension => IsDirectory ? "" : FileTypes.ExtensionOf(Name).ToString().ToLowerInvariant();

    public IImage? Icon
    {
        get
        {
            if (_icon == null)
            {
                _icon = FileIcons.ForType(Name, IsDirectory);
                if (!IsDirectory && !_iconRequested && FileIcons.HasOwnIcon(Name))
                {
                    _iconRequested = true;
                    string path = FullPath;
                    // ícone próprio (exe/lnk) carregado fora da thread de UI para não travar a rolagem
                    Task.Run(() =>
                    {
                        var own = FileIcons.ForFile(path);
                        if (own != null) Dispatcher.UIThread.Post(() => { _icon = own; Raise(nameof(Icon)); }, DispatcherPriority.Background);
                    });
                }
            }
            return _icon;
        }
    }

    /// <summary>Se o tamanho/data ainda não foram lidos (NTFS logo após a leitura da MFT), consulta só esta linha.</summary>
    private void EnsureMetadata()
    {
        if (_metaRequested || _volume.ModifiedTime(_slot) > 0) return;
        _metaRequested = true;
        string path = FullPath;
        Task.Run(() =>
        {
            var m = FileStat.Get(path);
            if (m == null) return;
            _volume.SetMetadata(_slot, m.Value.Size, m.Value.Modified, m.Value.Created);
            Dispatcher.UIThread.Post(() =>
            {
                Raise(nameof(SizeText));
                Raise(nameof(ModifiedText));
            });
        });
    }

    /// <summary>O nome e a pasta mostrados ainda são os do índice.</summary>
    internal bool IsCurrent => _volume.Name(_slot) == Name && _volume.GetParentPath(_slot) == Folder;

    /// <summary>Relê tamanho e data do índice.</summary>
    internal void RefreshMetadata()
    {
        if (PropertyChanged == null) return; // linha fora da tela
        Raise(nameof(SizeText));
        Raise(nameof(ModifiedText));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public override bool Equals(object? obj) => obj is ResultItem r && ReferenceEquals(r._volume, _volume) && r._slot == _slot;
    public override int GetHashCode() => HashCode.Combine(_volume, _slot);
}

/// <summary>
/// Lista virtual: expõe milhões de resultados sem criar milhões de objetos —
/// o ListBox virtualizado só acessa o indexador das linhas visíveis.
/// </summary>
public sealed class ResultList : IList, IReadOnlyList<ResultItem>, INotifyCollectionChanged
{
    private SearchResult _result = SearchResult.Empty;
    private readonly Dictionary<int, ResultItem> _cache = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public SearchResult Result => _result;

    public void Reset(SearchResult result)
    {
        _result = result;
        _cache.Clear();
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// Se os itens são os mesmos na mesma ordem, só atualiza tamanho/data das linhas visíveis — sem refazer a lista,
    /// que perderia seleção, foco e posição. Devolve falso se for preciso <see cref="Reset"/>.
    /// </summary>
    public bool TryUpdate(SearchResult result)
    {
        if (!_result.SameItems(result)) return false;
        foreach (var item in _cache.Values) if (!item.IsCurrent) return false;
        _result = result;
        foreach (var item in _cache.Values) item.RefreshMetadata();
        return true;
    }

    public ResultItem Get(int index)
    {
        if (_cache.TryGetValue(index, out var item)) return item;
        if (_cache.Count > 4000) _cache.Clear();
        var (vol, slot) = _result.Resolve(index);
        item = new ResultItem(vol, slot, index);
        _cache[index] = item;
        return item;
    }

    public int Count => _result.Count;
    public ResultItem this[int index] => Get(index);
    object? IList.this[int index] { get => Get(index); set => throw new NotSupportedException(); }
    public bool IsFixedSize => true;
    public bool IsReadOnly => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public int IndexOf(object? value)
    {
        if (value is not ResultItem r || r.Index >= Count) return -1;
        return Get(r.Index).Equals(r) ? r.Index : -1;
    }

    public bool Contains(object? value) => IndexOf(value) >= 0;

    public IEnumerator<ResultItem> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return Get(i);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void CopyTo(Array array, int index)
    {
        for (int i = 0; i < Count; i++) array.SetValue(Get(i), index + i);
    }

    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
