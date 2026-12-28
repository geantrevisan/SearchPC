namespace SearchPC.Core.Search;

public enum FileCategory
{
    Application,
    Folder,
    Document,
    Image,
    Audio,
    Video,
    Archive,
    Code,
    Other,
}

/// <summary>Listas de extensões usadas pelas macros (audio:, video:, pic:, doc:, zip:, exe:) e pelo Spotlight.</summary>
public static class FileTypes
{
    public static readonly string[] Audio = { "aac", "ac3", "aif", "aifc", "aiff", "amr", "ape", "au", "cda", "dts", "fla", "flac", "it", "m1a", "m2a", "m3u", "m4a", "m4b", "m4p", "mid", "midi", "mka", "mod", "mp2", "mp3", "mpa", "ogg", "opus", "ra", "rmi", "spc", "snd", "umx", "voc", "wav", "wma", "xm" };
    public static readonly string[] Video = { "3g2", "3gp", "3gp2", "3gpp", "amv", "asf", "avi", "bik", "divx", "drc", "dv", "dvr-ms", "evo", "f4v", "flv", "gvi", "gxf", "m1v", "m2t", "m2ts", "m2v", "m4v", "mkv", "mov", "mp2v", "mp4", "mp4v", "mpe", "mpeg", "mpg", "mpv2", "mts", "mxf", "nsv", "ogm", "ogv", "qt", "rm", "rmvb", "swf", "tod", "trp", "ts", "vob", "webm", "wm", "wmv", "wtv" };
    public static readonly string[] Picture = { "ani", "avif", "bmp", "gif", "heic", "heif", "ico", "jfif", "jpe", "jpeg", "jpg", "pcx", "png", "psd", "raw", "cr2", "nef", "arw", "dng", "svg", "tga", "tif", "tiff", "webp", "wmf", "emf" };
    public static readonly string[] Document = { "c", "chm", "cpp", "csv", "cxx", "doc", "docm", "docx", "dot", "dotm", "dotx", "epub", "h", "hpp", "htm", "html", "hxx", "ini", "java", "js", "json", "lua", "md", "mht", "mhtml", "odp", "ods", "odt", "pdf", "php", "potx", "potm", "ppam", "pps", "ppsm", "ppsx", "pptm", "ppt", "pptx", "py", "rtf", "sldm", "sldx", "thmx", "txt", "vsd", "wpd", "wps", "wri", "xlam", "xls", "xlsb", "xlsm", "xlsx", "xltm", "xltx", "xml", "cs", "ts", "xaml" };
    public static readonly string[] Archive = { "7z", "ace", "arj", "bz2", "cab", "gz", "gzip", "jar", "r00", "r01", "r02", "r03", "r04", "r05", "r06", "r07", "r08", "r09", "r10", "r11", "r12", "r13", "r14", "r15", "r16", "r17", "r18", "r19", "r20", "r21", "r22", "r23", "r24", "r25", "r26", "r27", "r28", "r29", "rar", "tar", "tgz", "xz", "z", "zip", "zst", "iso" };
    public static readonly string[] Executable = { "bat", "cmd", "exe", "msi", "msp", "scr", "lnk", "appref-ms", "ps1", "com" };
    public static readonly string[] SourceCode = { "c", "cpp", "cs", "csproj", "sln", "h", "hpp", "java", "js", "ts", "tsx", "jsx", "py", "rs", "go", "rb", "php", "kt", "swift", "sql", "sh", "ps1", "xaml", "vue", "css", "scss" };

    /// <summary>Extensão (compactada em 8 bytes) → categoria. Consultado para cada nome do disco: sem criar strings.</summary>
    private static readonly Dictionary<ulong, FileCategory> ByExtension = BuildCategories();

    private static Dictionary<ulong, FileCategory> BuildCategories()
    {
        var map = new Dictionary<ulong, FileCategory>();
        void Add(IEnumerable<string> exts, FileCategory c)
        {
            foreach (var e in exts) if (Pack(e) is var key and not 0) map.TryAdd(key, c); // a primeira categoria vale
        }
        Add(new[] { "exe", "lnk", "msc", "cpl", "desktop", "appimage" }, FileCategory.Application);
        Add(Picture, FileCategory.Image);
        Add(Audio, FileCategory.Audio);
        Add(Video, FileCategory.Video);
        Add(Document.Except(SourceCode), FileCategory.Document);
        Add(SourceCode, FileCategory.Code);
        Add(Archive, FileCategory.Archive);
        return map;
    }

    /// <summary>Até 8 letras ASCII, em minúsculas; 0 se não couber.</summary>
    internal static ulong Pack(ReadOnlySpan<char> ext)
    {
        if (ext.Length is 0 or > 8) return 0;
        ulong k = 0;
        foreach (char c in ext)
        {
            if (c >= 128) return 0;
            k = (k << 8) | (char.IsAsciiLetterUpper(c) ? (uint)(c | 0x20) : c);
        }
        return k;
    }

    public static string[]? Macro(string name) => name.ToLowerInvariant() switch
    {
        "audio" => Audio,
        "video" => Video,
        "pic" or "image" or "picture" => Picture,
        "doc" or "document" => Document,
        "zip" or "compressed" => Archive,
        "exe" or "executable" => Executable,
        "code" => SourceCode,
        _ => null,
    };

    /// <summary>Extensão sem o ponto ("" se não houver).</summary>
    public static ReadOnlySpan<char> ExtensionOf(ReadOnlySpan<char> name)
    {
        int dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? ReadOnlySpan<char>.Empty : name[(dot + 1)..];
    }

    public static FileCategory Categorize(string name, bool isDirectory)
    {
        // pacotes de aplicativo do macOS são pastas "Nome.app"
        if (isDirectory) return name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? FileCategory.Application : FileCategory.Folder;
        var ext = ExtensionOf(name);
        if (ByExtension.TryGetValue(Pack(ext), out var category)) return category;
        return ext.Equals("appref-ms", StringComparison.OrdinalIgnoreCase) || ext.Equals("flatpakref", StringComparison.OrdinalIgnoreCase)
            ? FileCategory.Application : FileCategory.Other;
    }

    public static string CategoryLabel(FileCategory c) => c switch
    {
        FileCategory.Application => "Aplicativos",
        FileCategory.Folder => "Pastas",
        FileCategory.Document => "Documentos",
        FileCategory.Image => "Imagens",
        FileCategory.Audio => "Música e áudio",
        FileCategory.Video => "Vídeos",
        FileCategory.Archive => "Arquivos compactados",
        FileCategory.Code => "Código-fonte",
        _ => "Outros",
    };
}
