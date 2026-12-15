using System.Diagnostics;
using SearchPC.Core.Indexing;
using SearchPC.Core.Ntfs;
using SearchPC.Core.Search;
using Xunit;
using Xunit.Abstractions;

namespace SearchPC.Tests;

public class SearchTests
{
    private readonly ITestOutputHelper _out;
    public SearchTests(ITestOutputHelper output) => _out = output;

    private static readonly char S = VolumeIndex.Sep;
    private static string R => S == '\\' ? @"C:\" : "/vol/";

    /// <summary>Volume sintético:
    /// /Users/gean/Documents/Relatório Anual.docx (2 MB, 2024-03-10)
    /// /Users/gean/Documents/notas.txt (500 B, hoje)
    /// /Users/gean/Music/song.mp3 (5 MB)
    /// /Program Files/Visual Studio Code/Code.exe
    /// /Program Files/Visual Studio Code/resources/app.asar
    /// </summary>
    private static FileIndex BuildIndex(out VolumeIndex vol)
    {
        vol = new VolumeIndex(R, VolumeMode.Ntfs, trackIds: true);
        vol.SetRootId(5);
        long Ft(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Local).ToFileTimeUtc();
        var now = DateTime.Now;
        int users = vol.Add(10, 0, "Users", EntryFlags.Directory);
        int gean = vol.Add(11, users, "gean", EntryFlags.Directory);
        int docs = vol.Add(12, gean, "Documents", EntryFlags.Directory);
        vol.Add(13, docs, "Relatório Anual.docx", EntryFlags.None, 2 * 1024 * 1024, Ft(new DateTime(2024, 3, 10, 12, 0, 0)), Ft(new DateTime(2024, 3, 1)));
        vol.Add(14, docs, "notas.txt", EntryFlags.None, 500, Ft(now.AddMinutes(-5)), Ft(now.AddDays(-2)));
        int music = vol.Add(15, gean, "Music", EntryFlags.Directory);
        vol.Add(16, music, "song.mp3", EntryFlags.None, 5 * 1024 * 1024, Ft(new DateTime(2023, 1, 1)), Ft(new DateTime(2023, 1, 1)));
        int pf = vol.Add(17, 0, "Program Files", EntryFlags.Directory);
        int vsc = vol.Add(18, pf, "Visual Studio Code", EntryFlags.Directory);
        vol.Add(19, vsc, "Code.exe", EntryFlags.None, 100 * 1024 * 1024, Ft(new DateTime(2025, 6, 1)), Ft(new DateTime(2025, 6, 1)));
        int res = vol.Add(20, vsc, "resources", EntryFlags.Directory);
        vol.Add(21, res, "app.asar", EntryFlags.None, 10_000, Ft(new DateTime(2025, 6, 1)), Ft(new DateTime(2025, 6, 1)));
        var index = new FileIndex();
        index.SetVolume(vol);
        return index;
    }

    private static List<string> Names(FileIndex index, string query, SearchOptions? o = null, SortKey sort = SortKey.Name, bool desc = false)
    {
        var r = SearchEngine.Search(index, new SearchRequest { Query = query, Options = o ?? SearchOptions.Default, Sort = sort, Descending = desc });
        return Enumerable.Range(0, r.Count).Select(i => { var (v, s) = r.Resolve(i); return v.Name(s); }).ToList();
    }

    [Fact]
    public void EmptyQuery_ReturnsEverythingSortedByName()
    {
        var idx = BuildIndex(out _);
        var n = Names(idx, "");
        Assert.Equal(12, n.Count);
        Assert.Equal(n.OrderBy(x => x, NameComparer.Instance).ToList(), n);
    }

    [Theory]
    [InlineData("notas", new[] { "notas.txt" })]
    [InlineData("NOTAS", new[] { "notas.txt" })]
    [InlineData("relatorio", new[] { "Relatório Anual.docx" })]          // ignora acentos por padrão
    [InlineData("*.mp3", new[] { "song.mp3" })]
    [InlineData("ext:mp3;txt", new[] { "notas.txt", "song.mp3" })]
    [InlineData("code exe", new[] { "Code.exe" })]                        // E implícito
    [InlineData("notas | song", new[] { "notas.txt", "song.mp3" })]        // OU
    [InlineData("<notas | song> !mp3", new[] { "notas.txt" })]             // grupo + NÃO
    [InlineData("audio:", new[] { "song.mp3" })]
    [InlineData("folder:music", new[] { "Music" })]
    [InlineData("file:code", new[] { "Code.exe" })]
    [InlineData("size:>50mb", new[] { "Code.exe" })]
    [InlineData("size:1mb..10mb", new[] { "Relatório Anual.docx", "song.mp3" })]
    [InlineData("size:tiny", new[] { "app.asar", "notas.txt" })]
    [InlineData("dm:2024", new[] { "Relatório Anual.docx" })]
    [InlineData("dm:10/03/2024", new[] { "Relatório Anual.docx" })]
    [InlineData("dm:today", new[] { "notas.txt" })]
    [InlineData("dm:<2024", new[] { "song.mp3" })]
    [InlineData("dc:last7days", new[] { "notas.txt" })]
    [InlineData("startwith:no", new[] { "notas.txt" })]
    [InlineData("\"Visual Studio\"", new[] { "Visual Studio Code" })]
    [InlineData("ww:code", new[] { "Code.exe", "Visual Studio Code" })]
    [InlineData("ww:cod", new string[0])]
    [InlineData("case:code", new string[0])]
    [InlineData("regex:^so.*3$", new[] { "song.mp3" })]
    [InlineData("root:", new[] { "Program Files", "Users" })]
    [InlineData("NOT mp3 song", new string[0])]
    [InlineData("pic:", new string[0])]
    public void Syntax(string query, string[] expected)
    {
        var idx = BuildIndex(out _);
        Assert.Equal(expected.OrderBy(x => x, NameComparer.Instance).ToList(), Names(idx, query));
    }

    [Fact]
    public void PathTerms()
    {
        var idx = BuildIndex(out _);
        Assert.Equal(new[] { "app.asar", "Code.exe", "resources" }, Names(idx, $"code{S}"));
        Assert.Equal(new[] { "notas.txt", "Relatório Anual.docx" }, Names(idx, $"parent:{R}Users{S}gean{S}Documents"));
        Assert.Equal(new[] { "Documents", "Music", "notas.txt", "Relatório Anual.docx", "song.mp3" }, Names(idx, $"inpath:{R}Users{S}gean"));
        Assert.Equal(new[] { "Documents", "Music", "notas.txt", "Relatório Anual.docx", "song.mp3" },
            Names(idx, "gean", new SearchOptions { MatchPath = true }).Where(n => n != "gean").ToList());
    }

    [Fact]
    public void DiacriticsOption()
    {
        var idx = BuildIndex(out _);
        Assert.Empty(Names(idx, "relatorio", new SearchOptions { MatchDiacritics = true }));
        Assert.Single(Names(idx, "relatório", new SearchOptions { MatchDiacritics = true }));
    }

    [Fact]
    public void GlobalRegexOption()
    {
        var idx = BuildIndex(out _);
        Assert.Equal(new[] { "notas.txt", "song.mp3" }, Names(idx, @"^(notas|song)\.", new SearchOptions { Regex = true }));
        Assert.Empty(Names(idx, "([", new SearchOptions { Regex = true })); // regex inválida não quebra
    }

    [Fact]
    public void Sorting()
    {
        var idx = BuildIndex(out _);
        Assert.Equal(new[] { "Code.exe", "song.mp3", "Relatório Anual.docx", "app.asar", "notas.txt" }, Names(idx, "file:", sort: SortKey.Size, desc: true));
        Assert.Equal("notas.txt", Names(idx, "file:", sort: SortKey.DateModified, desc: true)[0]);
        Assert.Equal(new[] { "app.asar", "Relatório Anual.docx", "Code.exe", "song.mp3", "notas.txt" }, Names(idx, "file:", sort: SortKey.Extension));
    }

    [Fact]
    public void UsnApply_CreateRenameDelete_AndTailMerge()
    {
        var idx = BuildIndex(out var vol);
        UsnMonitor.Apply(idx, vol, new[]
        {
            new UsnRecord(100, 12, 1, 0x100, 0x20, "aaa novo.txt"),          // criar em Documents
            new UsnRecord(14, 15, 2, 0x2000, 0x20, "notas renomeadas.txt"),   // mover notas.txt para Music
            new UsnRecord(16, 15, 3, 0x200, 0x20, "song.mp3"),               // excluir
        }, 4);

        var all = Names(idx, "");
        Assert.Contains("aaa novo.txt", all);
        Assert.DoesNotContain("song.mp3", all);
        Assert.Equal(all.OrderBy(x => x, NameComparer.Instance).ToList(), all); // nova entrada mesclada na ordem
        Assert.Equal(new[] { "notas renomeadas.txt" }, Names(idx, $"parent:{R}Users{S}gean{S}Music"));
        Assert.Equal(4, vol.NextUsn);
    }

    [Fact]
    public void ParseUsnRecordV2()
    {
        var buf = new byte[80];
        var span = buf.AsSpan();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span, 80);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[4..], 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(span[8..], 0x0001000000000123);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(span[16..], 0x0005000000000005);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[40..], 0x100);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span[52..], 0x10);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[56..], 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(span[58..], 60);
        System.Text.Encoding.Unicode.GetBytes("pasta").AsSpan(0, 8).CopyTo(span[60..]);
        Assert.True(NtfsJournal.TryParseRecord(buf, out var rec, out int len));
        Assert.Equal(80, len);
        Assert.Equal("past", rec.Name);
        Assert.True(rec.IsDirectory);
        Assert.Equal(0x0005000000000005UL, rec.ParentId);
    }

    [Fact]
    public void IndexStore_RoundTrip()
    {
        var idx = BuildIndex(out var vol);
        vol.JournalId = 77; vol.NextUsn = 999;
        vol.Remove(vol.FindByPath($"{R}Users{S}gean{S}Music{S}song.mp3"));
        string path = Path.Combine(Path.GetTempPath(), $"spc-{Guid.NewGuid():N}.db");
        try
        {
            IndexStore.Save(idx.Volumes, path);
            var loaded = IndexStore.Load(path).Single();
            Assert.Equal(vol.LiveCount, loaded.LiveCount);
            Assert.Equal(77UL, loaded.JournalId);
            Assert.True(loaded.TryGetSlot(13, out int s));
            Assert.Equal($"{R}Users{S}gean{S}Documents{S}Relatório Anual.docx", loaded.GetFullPath(s));
            Assert.Equal(2 * 1024 * 1024, loaded.Size(s));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reconcile_AppliesOnlyChangesToSavedIndex()
    {
        string root = Path.Combine(Path.GetTempPath(), "spc-rec-" + Guid.NewGuid().ToString("N"));
        string db = root + ".db";
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Directory.CreateDirectory(Path.Combine(root, "velha", "sub"));
        File.WriteAllText(Path.Combine(root, "a", "b", "arquivo.txt"), "olá");
        File.WriteAllText(Path.Combine(root, "velha", "sub", "x.txt"), "x");
        File.WriteAllText(Path.Combine(root, "Leia.md"), "x");
        File.WriteAllText(Path.Combine(root, "cresce.log"), "1");
        try
        {
            var scanned = DirectoryScanner.Scan(root, null, CancellationToken.None);
            IndexStore.Save(new[] { scanned }, db);

            // mudanças com o programa "fechado"
            Directory.Delete(Path.Combine(root, "velha"), true);
            File.Delete(Path.Combine(root, "a", "b", "arquivo.txt"));
            Directory.CreateDirectory(Path.Combine(root, "nova", "funda"));
            File.WriteAllText(Path.Combine(root, "nova", "funda", "novo.txt"), "novo");
            File.Move(Path.Combine(root, "Leia.md"), Path.Combine(root, "LEIA.md"));
            File.WriteAllText(Path.Combine(root, "cresce.log"), "12345");

            var vol = Assert.Single(IndexStore.Load(db));
            int before = vol.Count;
            int changes = DirectoryScanner.Reconcile(vol, null, CancellationToken.None);
            Assert.True(changes > 0);

            var idx = new FileIndex();
            idx.SetVolume(vol);
            var names = Names(idx, "");
            Assert.DoesNotContain("arquivo.txt", names);
            Assert.DoesNotContain("velha", names);
            Assert.DoesNotContain("x.txt", names);
            Assert.Contains("novo.txt", names);
            Assert.Contains("LEIA.md", names);
            Assert.Equal(5, vol.Size(vol.FindByPath(Path.Combine(root, "cresce.log"))));
            // raiz + a + b + nova + funda + novo.txt + LEIA.md + cresce.log
            Assert.Equal(8, vol.LiveCount);
            // só entradas novas foram acrescentadas (nada foi reindexado do zero);
            // onde o nome diferencia maiúsculas (Linux), Leia.md → LEIA.md é um arquivo novo
            Assert.Equal(before + (VolumeIndex.IgnoreCase ? 3 : 4), vol.Count);

            // segunda passada sem mudanças
            Assert.Equal(0, DirectoryScanner.Reconcile(vol, null, CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { File.Delete(db); } catch { }
        }
    }

    [Fact]
    public void Scanner_AndWatcherApply()
    {
        string root = Path.Combine(Path.GetTempPath(), "spc-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        File.WriteAllText(Path.Combine(root, "a", "b", "arquivo.txt"), "olá");
        File.WriteAllText(Path.Combine(root, "raiz.md"), "x");
        try
        {
            var vol = DirectoryScanner.Scan(root, null, CancellationToken.None);
            Assert.Equal(5, vol.LiveCount); // raiz + a + b + arquivo + raiz.md
            int f = vol.FindByPath(Path.Combine(root, "a", "b", "arquivo.txt"));
            Assert.True(f > 0);
            Assert.Equal(4, vol.Size(f));

            var idx = new FileIndex();
            idx.SetVolume(vol);
            using var w = new ScanWatcher(idx, vol);
            w.Start();
            Directory.Delete(Path.Combine(root, "a"), true);
            File.WriteAllText(Path.Combine(root, "novo.log"), "1");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(200);
                w.ApplyPending();
                var n = Names(idx, "");
                if (n.Contains("novo.log") && !n.Contains("arquivo.txt")) break;
            }
            var names = Names(idx, "");
            Assert.Contains("novo.log", names);
            Assert.DoesNotContain("arquivo.txt", names);
            Assert.DoesNotContain("b", names);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Ranker_PrefersPrefixAndApps()
    {
        var idx = BuildIndex(out _);
        var r = SearchEngine.Search(idx, new SearchRequest { Query = "code" });
        var top = Ranker.Rank(r, 5);
        Assert.Equal("Code.exe", top[0].Name);
        Assert.Equal(FileCategory.Application, top[0].Category);
        Assert.True(Ranker.IsAcronym("Visual Studio Code", "vsc"));
    }

    [Fact]
    public void Ranker_Options_FilterCategoriesAndBoost()
    {
        var idx = BuildIndex(out var vol);
        var r = SearchEngine.Search(idx, new SearchRequest { Query = "o" });
        var docsOnly = Ranker.Rank(r, 10, new RankOptions { Categories = new HashSet<FileCategory> { FileCategory.Document } });
        Assert.All(docsOnly, h => Assert.Equal(FileCategory.Document, h.Category));
        Assert.NotEmpty(docsOnly);

        int song = vol.FindByPath($"{R}Users{S}gean{S}Music{S}song.mp3");
        var boosted = Ranker.Rank(r, 3, new RankOptions { Boost = (v, s) => s == song ? 5000 : 0 });
        Assert.Equal("song.mp3", boosted[0].Name);

        Assert.True(Ranker.IsSystemLocation(@"C:\Windows\System32"));
        Assert.True(Ranker.IsSystemLocation(@"D:\proj\node_modules\x"));
        Assert.False(Ranker.IsSystemLocation(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs"));
        Assert.False(Ranker.IsSystemLocation(@"C:\Users\gean\.github"));
    }

    [Fact]
    public void Performance_TwoMillionEntries()
    {
        var vol = new VolumeIndex(R, VolumeMode.Ntfs, capacity: 2_000_100, trackIds: true);
        var rnd = new Random(1);
        string[] words = { "relatorio", "foto", "projeto", "backup", "nota", "video", "musica", "codigo", "planilha", "final" };
        string[] exts = { "txt", "jpg", "docx", "cs", "mp4", "pdf", "xlsx", "png" };
        int dir = 0;
        for (int i = 1; i < 2_000_000; i++)
        {
            bool isDir = i % 20 == 0;
            string name = $"{words[rnd.Next(words.Length)]}_{rnd.Next(100000)}" + (isDir ? "" : "." + exts[rnd.Next(exts.Length)]);
            int s = vol.Add((ulong)(i + 100), dir, name, isDir ? EntryFlags.Directory : EntryFlags.None, rnd.Next(1, 10_000_000), 1, 1);
            if (isDir) dir = s;
        }
        var idx = new FileIndex();
        var sw = Stopwatch.StartNew();
        idx.SetVolume(vol); // inclui ordenação por nome
        _out.WriteLine($"Ordenação de 2M nomes: {sw.ElapsedMilliseconds} ms");

        foreach (var q in new[] { "", "proj", "*.pdf", "foto 123", "ext:jpg;png size:>5mb", "video | musica !mp4" })
        {
            SearchEngine.Search(idx, new SearchRequest { Query = q });
            sw.Restart();
            var r = SearchEngine.Search(idx, new SearchRequest { Query = q });
            _out.WriteLine($"'{q}': {r.Count:N0} resultados em {sw.ElapsedMilliseconds} ms");
            Assert.True(sw.ElapsedMilliseconds < 3000);
        }
    }
}
