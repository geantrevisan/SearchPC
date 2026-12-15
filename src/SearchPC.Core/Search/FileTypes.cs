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

    private static readonly HashSet<string> AudioSet = new(Audio, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> VideoSet = new(Video, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> PictureSet = new(Picture, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> DocumentSet = new(Document.Except(SourceCode), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ArchiveSet = new(Archive, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> CodeSet = new(SourceCode, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AppSet = new(new[] { "exe", "lnk", "appref-ms", "msc", "cpl", "desktop", "appimage", "flatpakref" }, StringComparer.OrdinalIgnoreCase);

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
        string ext = ExtensionOf(name).ToString();
        if (ext.Length == 0) return FileCategory.Other;
        if (AppSet.Contains(ext)) return FileCategory.Application;
        if (PictureSet.Contains(ext)) return FileCategory.Image;
        if (AudioSet.Contains(ext)) return FileCategory.Audio;
        if (VideoSet.Contains(ext)) return FileCategory.Video;
        if (DocumentSet.Contains(ext)) return FileCategory.Document;
        if (CodeSet.Contains(ext)) return FileCategory.Code;
        if (ArchiveSet.Contains(ext)) return FileCategory.Archive;
        return FileCategory.Other;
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
