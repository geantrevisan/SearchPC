using System.Runtime.Versioning;
using SearchPC.Core.Indexing;

namespace SearchPC.Core.Ntfs;

/// <summary>
/// Acompanha o USN Journal de um volume NTFS (polling a cada ~0,5 s) e aplica criações,
/// exclusões e renomeações ao índice — o equivalente ao "Monitor changes" do Everything.
/// </summary>
public sealed class UsnMonitor : IDisposable
{
    private const uint REASON_DATA = 0x1 | 0x2 | 0x4;           // overwrite / extend / truncation
    private const uint REASON_CREATE = 0x100;
    private const uint REASON_DELETE = 0x200;
    private const uint REASON_RENAME_OLD = 0x1000;
    private const uint REASON_RENAME_NEW = 0x2000;
    private const uint REASON_BASIC_INFO = 0x8000;

    private readonly VolumeIndex _volume;
    private readonly FileIndex _index;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;

    public event Action<VolumeIndex, Exception>? Failed;

    public UsnMonitor(FileIndex index, VolumeIndex volume)
    {
        _index = index;
        _volume = volume;
    }

    [SupportedOSPlatform("windows")]
    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "USN " + _volume.Root, Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Processa as mudanças pendentes uma vez (usado ao carregar o índice do cache).</summary>
    [SupportedOSPlatform("windows")]
    public static int CatchUp(NtfsJournal journal, FileIndex index, VolumeIndex volume)
    {
        long usn = volume.NextUsn;
        int total = 0;
        while (true)
        {
            var records = journal.ReadChanges(volume.JournalId, ref usn);
            if (records.Count == 0) break;
            total += Apply(index, volume, records, usn);
        }
        volume.NextUsn = usn;
        return total;
    }

    [SupportedOSPlatform("windows")]
    private void Run()
    {
        try
        {
            using var journal = NtfsJournal.Open(_volume.Root);
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                long usn = _volume.NextUsn;
                var records = journal.ReadChanges(_volume.JournalId, ref usn);
                if (records.Count > 0) Apply(_index, _volume, records, usn);
                else _volume.NextUsn = usn;
                if (ct.WaitHandle.WaitOne(records.Count > 0 ? 100 : 500)) break;
            }
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            Failed?.Invoke(_volume, ex);
        }
    }

    /// <summary>Aplica registros USN ao índice. Retorna o número de alterações.</summary>
    public static int Apply(FileIndex index, VolumeIndex vol, IReadOnlyList<UsnRecord> records, long nextUsn)
    {
        var refresh = new HashSet<int>();
        int changes = 0;
        vol.Lock.EnterWriteLock();
        try
        {
            foreach (var r in records)
            {
                if (r.FileId == vol.RootId) continue;
                bool exists = vol.TryGetSlot(r.FileId, out int slot);

                if ((r.Reason & REASON_DELETE) != 0)
                {
                    if (exists) { vol.Remove(slot); refresh.Remove(slot); changes++; }
                    continue;
                }
                if ((r.Reason & REASON_RENAME_OLD) != 0 && (r.Reason & REASON_RENAME_NEW) == 0)
                    continue; // o registro RENAME_NEW_NAME trará o nome novo

                int parent = vol.TryGetSlot(r.ParentId, out int p) ? p : VolumeIndex.RootSlot;
                if (!exists)
                {
                    slot = vol.Add(r.FileId, parent, r.Name, UsnRecord.ToFlags(r.Attributes));
                    refresh.Add(slot);
                    changes++;
                }
                else
                {
                    if (vol.Parent(slot) != parent || vol.Name(slot) != r.Name) { vol.Move(slot, parent, r.Name); changes++; }
                    vol.SetFlags(slot, UsnRecord.ToFlags(r.Attributes));
                    if ((r.Reason & (REASON_DATA | REASON_BASIC_INFO | REASON_CREATE | REASON_RENAME_NEW)) != 0) refresh.Add(slot);
                }
            }
            vol.NextUsn = nextUsn;
        }
        finally { vol.Lock.ExitWriteLock(); }

        if (refresh.Count > 0)
        {
            // tamanho/datas: consulta o sistema de arquivos fora do lock de escrita
            var paths = new List<(int slot, string path)>();
            vol.Lock.EnterReadLock();
            try { foreach (int s in refresh) if (!vol.IsDeleted(s)) paths.Add((s, vol.GetFullPath(s))); }
            finally { vol.Lock.ExitReadLock(); }

            foreach (var (s, path) in paths)
            {
                var meta = FileStat.Get(path);
                if (meta == null) continue;
                vol.Lock.EnterReadLock();
                try { vol.SetMetadata(s, meta.Value.Size, meta.Value.Modified, meta.Value.Created); }
                finally { vol.Lock.ExitReadLock(); }
            }
            changes += paths.Count > 0 && changes == 0 ? 1 : 0;
        }

        if (changes > 0) index.NotifyChanged();
        return changes;
    }

    public void Dispose()
    {
        _cts.Cancel();
        // a própria thread chama Dispose quando falha; e _cts só é liberado se ela realmente terminou
        if (_thread == null || (_thread != Thread.CurrentThread && _thread.Join(2000))) _cts.Dispose();
    }
}

public static class FileStat
{
    public readonly record struct Meta(long Size, long Modified, long Created, EntryFlags Flags)
    {
        public bool IsDirectory => (Flags & EntryFlags.Directory) != 0;
    }

    public static Meta? Get(string path)
    {
        try
        {
            FileSystemInfo fi = new FileInfo(path);
            if (!fi.Exists)
            {
                fi = new DirectoryInfo(path);
                if (!fi.Exists) return null;
            }
            bool dir = fi is DirectoryInfo;
            return new Meta(dir ? -1 : ((FileInfo)fi).Length, SafeFt(fi.LastWriteTimeUtc), SafeFt(fi.CreationTimeUtc),
                (dir ? EntryFlags.Directory : EntryFlags.None) | (UsnRecord.ToFlags((uint)fi.Attributes) & ~EntryFlags.Directory));
        }
        catch
        {
            return null;
        }
    }

    public static long SafeFt(DateTime utc)
    {
        try { return utc.Year < 1602 ? 0 : utc.ToFileTimeUtc(); }
        catch { return 0; }
    }
}
