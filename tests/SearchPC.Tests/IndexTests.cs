using System.Diagnostics;
using System.Globalization;
using System.Text;
using SearchPC.Core.Indexing;
using SearchPC.Core.Search;
using Xunit;
using SortKey = SearchPC.Core.Search.SortKey;

namespace SearchPC.Tests;

/// <summary>Compara a pesquisa otimizada com uma versão ingênua (item por item) enquanto o índice muda.</summary>
public class IndexTests
{
    private static string R => VolumeIndex.Sep == '\\' ? @"C:\" : "/vol/";
    private static readonly char S = VolumeIndex.Sep;

    private static readonly string[] Words =
        { "relatorio", "Relatório", "Foto", "projeto", "Água", "nota", "SRC", "final", "índice", "日本語", "한국어", "Straße", "código-fonte", "a b", "x" };
    private static readonly string[] Exts = { ".txt", ".JPG", ".jpg", ".pdf", "", ".appref-ms", ".tar.gz", ".Água" };

    private static string RandomName(Random r)
    {
        string n = Words[r.Next(Words.Length)] + (r.Next(3) == 0 ? "" : "_" + Words[r.Next(Words.Length)]) + (r.Next(2) == 0 ? "" : r.Next(30).ToString()) + Exts[r.Next(Exts.Length)];
        return r.Next(20) == 0 ? n.Normalize(NormalizationForm.FormD) : n; // como o macOS costuma gravar
    }

    private static VolumeIndex RandomVolume(string root, int n, Random r)
    {
        var v = new VolumeIndex(root, VolumeMode.Scan) { MetadataComplete = true };
        var dirs = new List<int> { 0 };
        for (int i = 1; i < n; i++) AddRandom(v, dirs, r);
        return v;
    }

    private static void AddRandom(VolumeIndex v, List<int> dirs, Random r)
    {
        bool dir = r.Next(6) == 0;
        int parent = dirs[r.Next(dirs.Count)];
        int s = v.Add((ulong)v.Count, parent, RandomName(r), dir ? EntryFlags.Directory : EntryFlags.None, r.Next(1000), r.Next(1, 500), r.Next(1, 500));
        if (dir) dirs.Add(s);
    }

    private static string Plain(string s)
        => new string(s.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToUpperInvariant();

    private static List<(int vol, int slot)> All(FileIndex index)
        => index.Volumes.SelectMany((v, i) => Enumerable.Range(1, v.Count - 1).Where(s => !v.IsDeleted(s)).Select(s => (i, s))).ToList();

    private static List<(int vol, int slot)> Run(FileIndex index, string query, SearchOptions? o = null, SortKey sort = SortKey.Name, bool desc = false)
    {
        var r = SearchEngine.Search(index, new SearchRequest { Query = query, Options = o ?? SearchOptions.Default, Sort = sort, Descending = desc });
        return r.Items.Take(r.Count).Select(x => (FileIndex.VolumeOf(x), FileIndex.SlotOf(x))).ToList();
    }

    [Fact]
    public void Search_MatchesNaiveImplementation_WhileIndexChanges()
    {
        var r = new Random(7);
        using var index = new FileIndex();
        index.SetVolumes(new[] { RandomVolume(R, 3000, r), RandomVolume(S == '\\' ? @"D:\" : "/dados/", 1500, r) });
        for (int round = 0; round < 6; round++)
        {
            Check(index);
            foreach (var v in index.Volumes)
            {
                var dirs = Enumerable.Range(0, v.Count).Where(s => v.IsDirectory(s) && !v.IsDeleted(s)).ToList();
                v.Lock.EnterWriteLock();
                try
                {
                    for (int i = 0; i < 150; i++) AddRandom(v, dirs, r);
                    for (int i = 0; i < 40; i++) v.Remove(r.Next(1, v.Count));
                    for (int i = 0; i < 100; i++)
                    {
                        // só arquivos mudam de pasta, para não criar ciclos
                        int s = r.Next(1, v.Count);
                        if (!v.IsDeleted(s)) v.Move(s, v.IsDirectory(s) ? v.Parent(s) : dirs[r.Next(dirs.Count)], RandomName(r));
                    }
                    v.RemoveOrphans();
                }
                finally { v.Lock.ExitWriteLock(); }
            }
            if (round % 2 == 1) index.RebuildNameOrder();
        }
    }

    private static void Check(FileIndex index)
    {
        var all = All(index);
        string Name((int vol, int slot) x) => index.Volumes[x.vol].Name(x.slot);
        string Full((int vol, int slot) x) => index.Volumes[x.vol].GetFullPath(x.slot);
        void Same(IEnumerable<(int, int)> expected, List<(int, int)> actual, string what)
        {
            Assert.True(expected.ToHashSet().SetEquals(actual) && actual.Distinct().Count() == actual.Count, what);
            for (int i = 1; i < actual.Count; i++)
                Assert.True(NameComparer.Instance.Compare(Name(actual[i - 1]), Name(actual[i])) <= 0, what + ": fora de ordem");
        }

        Same(all, Run(index, ""), "tudo");
        foreach (var q in new[] { "relat", "AGUA", "água", "o_f", "日本", "한국", "straße", "1", "x", "zzz", ".tar.gz" })
        {
            Same(all.Where(x => Plain(Name(x)).Contains(Plain(q))), Run(index, q), q);
            Same(all.Where(x => Plain(Full(x)).Contains(Plain(q))), Run(index, q, new SearchOptions { MatchPath = true }), "path:" + q);
        }
        foreach (var q in new[] { "projeto/", "/nota", "to/rel", "src/x", "o/", "vol/", "dados/", "a/b/c" })
            Same(all.Where(x => Plain(Full(x)).Contains(Plain(q.Replace('/', S)))), Run(index, q), q);
        foreach (var q in new[] { "Foto", "Água", "nota" })
        {
            Same(all.Where(x => Name(x).Contains(q, StringComparison.Ordinal)), Run(index, q, new SearchOptions { MatchCase = true, MatchDiacritics = true }), "exato " + q);
            Same(all.Where(x => Full(x).Contains(q, StringComparison.OrdinalIgnoreCase)), Run(index, q, new SearchOptions { MatchPath = true, MatchDiacritics = true }), "acento " + q);
        }
        Same(all.Where(x => Name(x).EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) && !index.Volumes[x.vol].IsDirectory(x.slot)), Run(index, "ext:jpg"), "ext");
        Same(all.Where(x => System.Text.RegularExpressions.Regex.IsMatch(Name(x), "^f.*o1.\\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase)), Run(index, "F*o1?.*"), "curinga");
        Same(all.Where(x => !Plain(Name(x)).Contains("NOTA")), Run(index, "!nota"), "não");

        long Size((int vol, int slot) x) => index.Volumes[x.vol].Size(x.slot);
        var sized = Run(index, "", sort: SortKey.Size, desc: true);
        Assert.Equal(all.Count, sized.Count);
        for (int i = 1; i < sized.Count; i++) Assert.True(Size(sized[i - 1]) >= Size(sized[i]));

        // por caminho: a pasta vem antes do conteúdo e os irmãos ficam em ordem de nome
        var byPath = Run(index, "", sort: SortKey.Path);
        var pos = byPath.Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i);
        Assert.Equal(all.Count, pos.Count);
        var last = new Dictionary<(int, int), (int, int)>();
        foreach (var x in byPath)
        {
            var parent = (x.vol, index.Volumes[x.vol].Parent(x.slot));
            if (parent.Item2 > 0) Assert.True(pos[parent] < pos[x]);
            if (last.TryGetValue(parent, out var prev)) Assert.True(NameComparer.Instance.Compare(Name(prev), Name(x)) <= 0);
            last[parent] = x;
        }

        string Ext((int vol, int slot) x) => index.Volumes[x.vol].IsDirectory(x.slot) ? "" : FileTypes.ExtensionOf(Name(x)).ToString();
        var byExt = Run(index, "", sort: SortKey.Extension);
        for (int i = 1; i < byExt.Count; i++) Assert.True(string.Compare(Ext(byExt[i - 1]), Ext(byExt[i]), StringComparison.OrdinalIgnoreCase) <= 0);
    }

    [Fact]
    public async Task Search_IsSafeWhileIndexIsWritten()
    {
        var r = new Random(11);
        using var index = new FileIndex();
        var v = RandomVolume(R, 20_000, r);
        index.SetVolume(v);
        // prazo pelo relógio: com o pool de threads todo ocupado por este teste, um temporizador poderia nunca disparar
        var clock = Stopwatch.StartNew();
        bool Running() => clock.ElapsedMilliseconds < 2000;
        string db = Path.Combine(Path.GetTempPath(), $"spc-{Guid.NewGuid():N}.db");
        var writer = Task.Run(() =>
        {
            var dirs = Enumerable.Range(0, v.Count).Where(s => v.IsDirectory(s)).ToList();
            while (Running())
            {
                v.Lock.EnterWriteLock();
                try
                {
                    for (int i = 0; i < 100; i++) AddRandom(v, dirs, r);
                    for (int i = 0; i < 50; i++) { int s = r.Next(1, v.Count); if (!v.IsDirectory(s)) v.Remove(s); }
                    for (int i = 0; i < 50; i++) { int s = r.Next(1, v.Count); if (!v.IsDeleted(s)) v.Move(s, v.Parent(s), RandomName(r)); }
                }
                finally { v.Lock.ExitWriteLock(); }
                index.NotifyChanged();
                Thread.Sleep(1);
            }
        });
        var others = new[]
        {
            Task.Run(() => { while (Running()) index.RebuildNameOrder(); }),
            Task.Run(() => { while (Running()) IndexStore.Save(index.Volumes, db); }),
            Task.Run(() => { while (Running()) Ranker.Rank(SearchEngine.Search(index, new SearchRequest { Query = "nota" }), 10, new RankOptions { ExcludeSystemFolders = true }); }),
        };
        string[] queries = { "", "relat", "o/n", "*foto*1?.jpg", "ext:pdf size:>10" };
        for (int i = 0; Running(); i++)
        {
            var res = SearchEngine.Search(index, new SearchRequest
            {
                Query = queries[i % queries.Length], Sort = (SortKey)(i % 6), Options = new SearchOptions { MatchPath = i % 3 == 0 },
            });
            Assert.Equal(res.Count, res.Items.Take(res.Count).Distinct().Count());
        }
        await Task.WhenAll(others.Append(writer));
        try { File.Delete(db); } catch { }
        Check(index);
    }

    [Fact]
    public void Store_KeepsEverything_AndRemovesDeleted()
    {
        var r = new Random(3);
        var v = RandomVolume(R, 5000, r);
        v.Remove(v.Count - 1);
        v.Remove(10);
        v.RemoveOrphans();
        string path = Path.Combine(Path.GetTempPath(), $"spc-{Guid.NewGuid():N}.db");
        static string Row(VolumeIndex x, int s) => $"{x.GetFullPath(s)}|{x.FlagsOf(s)}|{x.Size(s)}|{x.ModifiedTime(s)}|{x.CreatedTime(s)}";
        try
        {
            IndexStore.Save(new[] { v }, path);
            var loaded = Assert.Single(IndexStore.Load(path));
            Assert.Equal(Enumerable.Range(0, v.Count).Where(s => !v.IsDeleted(s)).Select(s => Row(v, s)), Enumerable.Range(0, loaded.Count).Select(s => Row(loaded, s)));
            // continua editável
            int a = loaded.Add(0, 0, "novíssimo.txt", EntryFlags.None);
            Assert.Equal(a, loaded.FindByPath(R + "novíssimo.txt"));

            // arquivo cortado no meio: erro claro, nunca um índice pela metade
            var bytes = File.ReadAllBytes(path);
            foreach (int len in new[] { 40, 100, bytes.Length / 2, bytes.Length - 2 })
            {
                File.WriteAllBytes(path, bytes[..len]);
                Assert.ThrowsAny<Exception>(() => IndexStore.Load(path));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Store_ReadsIndexFromOlderVersions()
    {
        string path = Path.Combine(Path.GetTempPath(), $"spc-{Guid.NewGuid():N}.db");
        try
        {
            using (var w = new BinaryWriter(File.Create(path), Encoding.UTF8))
            {
                w.Write("SPCIDX"); w.Write(2); w.Write(1);
                w.Write(R); w.Write((byte)VolumeMode.Ntfs); w.Write(true); w.Write(5UL); w.Write(77UL); w.Write(999L); w.Write(true); w.Write(3);
                void Entry(ulong id, int parent, EntryFlags f, long size, string name)
                { w.Write(id); w.Write(parent); w.Write((byte)f); w.Write(size); w.Write(10L); w.Write(20L); w.Write(name); }
                Entry(8, 2, EntryFlags.None, 42, "Relatório.txt"); // filho gravado antes do pai
                Entry(9, 0, EntryFlags.Directory, -1, "Docs");
            }
            var v = Assert.Single(IndexStore.Load(path));
            Assert.Equal((77UL, 999L, 5UL), (v.JournalId, v.NextUsn, v.RootId));
            Assert.True(v.TryGetSlot(8, out int s));
            Assert.Equal($"{R}Docs{S}Relatório.txt", v.GetFullPath(s));
            Assert.Equal((42L, 10L, 20L), (v.Size(s), v.ModifiedTime(s), v.CreatedTime(s)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ids_SurviveManyInsertionsAndRemovals()
    {
        var r = new Random(5);
        var v = new VolumeIndex(R, VolumeMode.Ntfs, trackIds: true);
        v.SetRootId(5);
        var live = new Dictionary<ulong, int>();
        for (int i = 0; i < 20000; i++)
        {
            ulong id = (ulong)r.Next(100, 3000) << 48 | (uint)r.Next(50);
            if (live.Remove(id, out int old)) v.Remove(old);
            else live[id] = v.Add(id, 0, "f" + i, EntryFlags.None);
        }
        foreach (var (id, slot) in live) { Assert.True(v.TryGetSlot(id, out int s)); Assert.Equal(slot, s); }
        for (ulong id = 100; id < 3000; id++) if (!live.ContainsKey(id << 48)) Assert.False(v.TryGetSlot(id << 48, out _));
    }

    [Fact]
    public void Watcher_AppliesChangesEvenWithConstantActivity()
    {
        string root = Path.Combine(Path.GetTempPath(), "spc-busy-" + Guid.NewGuid().ToString("N"));
        string outside = root + "-fora";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(outside, "sub"));
        File.WriteAllText(Path.Combine(outside, "sub", "dentro.txt"), "1234");
        try
        {
            var vol = DirectoryScanner.Scan(root, null, CancellationToken.None);
            using var idx = new FileIndex();
            idx.SetVolume(vol);
            using var w = new ScanWatcher(idx, vol);
            w.Start();
            Directory.Move(outside, Path.Combine(root, "movida")); // chega pronta: só há evento da pasta
            var sw = Stopwatch.StartNew();
            string log = Path.Combine(root, "ativo.log"), inner = Path.Combine(root, "movida", "sub", "dentro.txt");
            int found = -1;
            while (found < 0 && sw.ElapsedMilliseconds < 15000)
            {
                File.AppendAllText(log, "x"); // um evento a cada 20 ms, sem pausa
                Thread.Sleep(20);
                vol.Lock.EnterWriteLock();
                try { found = vol.FindByPath(inner); } finally { vol.Lock.ExitWriteLock(); }
            }
            Assert.True(found > 0, "as mudanças não foram aplicadas com o disco ativo");
            Assert.Equal(4, vol.Size(found));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public void Ranker_FindsBestAmongManyResults()
    {
        var v = new VolumeIndex(R, VolumeMode.Scan);
        int dir = v.Add(0, 0, "coisas", EntryFlags.Directory);
        for (int i = 0; i < 100_000; i++) v.Add(0, dir, $"aaa zeta{i}.txt", EntryFlags.None);
        int best = v.Add(0, 0, "Zéta.txt", EntryFlags.None); // último em ordem alfabética
        using var idx = new FileIndex();
        idx.SetVolume(v);
        var top = Ranker.Rank(SearchEngine.Search(idx, new SearchRequest { Query = "zeta" }), 5);
        Assert.Equal(5, top.Count);
        Assert.Equal(best, top[0].Slot);
        Assert.Equal(top.OrderByDescending(h => h.Score), top);
    }

    [Fact]
    public void SameItems_DetectsWhetherTheListChanged()
    {
        var v = RandomVolume(R, 500, new Random(1));
        using var idx = new FileIndex();
        idx.SetVolume(v);
        SearchResult Go() => SearchEngine.Search(idx, new SearchRequest { Query = "o" });
        var before = Go();
        Assert.True(before.SameItems(Go()));
        v.SetMetadata(3, 123, 4, 5);
        Assert.True(before.SameItems(Go()));
        v.Add(0, 0, "novo", EntryFlags.None);
        Assert.False(before.SameItems(Go()));
    }

    [Theory]
    [InlineData("foto.JPG", FileCategory.Image)]
    [InlineData("Tese.pdf", FileCategory.Document)]
    [InlineData("main.cs", FileCategory.Code)]
    [InlineData("app.appref-ms", FileCategory.Application)]
    [InlineData("pacote.tar", FileCategory.Archive)]
    [InlineData("sem_extensao", FileCategory.Other)]
    [InlineData(".oculto", FileCategory.Other)]
    [InlineData("estranho.ção", FileCategory.Other)]
    public void Categories(string name, FileCategory expected) => Assert.Equal(expected, FileTypes.Categorize(name, false));
}
