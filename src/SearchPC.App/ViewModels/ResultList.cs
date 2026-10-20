using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using SearchPC.App.Services;
using SearchPC.Core.Indexing;
using SearchPC.Core.Ntfs;
using SearchPC.Core.Search;

namespace SearchPC.App.ViewModels;

/// <summary>Uma linha de resultado — criada sob demanda apenas para as linhas visíveis.</summary>
public sealed class ResultItem : INotifyPropertyChanged
{
    private readonly VolumeIndex _volume;
    private readonly int _slot;
    private ImageSource? _icon;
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
    public long CreatedFt => _volume.CreatedTime(_slot);

    public string SizeText { get { EnsureMetadata(); return IsDirectory ? "" : ShellActions.FormatSize(Size); } }
    public string ModifiedText { get { EnsureMetadata(); return ShellActions.FormatDate(ModifiedFt); } }
    public string Extension => IsDirectory ? "" : FileTypes.ExtensionOf(Name).ToString().ToLowerInvariant();

    public ImageSource? Icon
    {
        get
        {
            if (_icon == null)
            {
                _icon = ShellIcons.ForType(Name, IsDirectory);
                if (!IsDirectory && !_iconRequested && ShellIcons.HasOwnIcon(Name))
                {
                    _iconRequested = true;
                    string path = FullPath;
                    // ícone próprio (exe/lnk) carregado com prioridade baixa para não travar a rolagem
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        var own = ShellIcons.ForFile(path);
                        if (own != null) { _icon = own; Raise(nameof(Icon)); }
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
            Raise(nameof(SizeText));
            Raise(nameof(ModifiedText));
        });
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public override bool Equals(object? obj) => obj is ResultItem r && ReferenceEquals(r._volume, _volume) && r._slot == _slot;
    public override int GetHashCode() => HashCode.Combine(_volume, _slot);
}

/// <summary>
/// Lista virtual para o ListView: expõe milhões de resultados sem criar milhões de objetos —
/// o WPF só acessa o indexador das linhas visíveis.
/// </summary>
public sealed class ResultList : IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    private SearchResult _result = SearchResult.Empty;
    private readonly Dictionary<int, ResultItem> _cache = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public SearchResult Result => _result;

    public void Reset(SearchResult result)
    {
        _result = result;
        _cache.Clear();
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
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
    public object? this[int index] { get => Get(index); set => throw new NotSupportedException(); }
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

    public IEnumerator GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return Get(i);
    }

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
