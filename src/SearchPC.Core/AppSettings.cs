using System.Text.Json;
using System.Text.Json.Serialization;

namespace SearchPC.Core;

public enum ThemeMode { System, Light, Dark }
public enum BackdropKind { Acrylic, Mica, Solid }
public enum SpotlightPosition { Center, Top }
public enum SpotlightSize { Compact, Normal, Wide }
public enum WebSearchEngine { Google, Bing, DuckDuckGo }

/// <summary>Opções da pesquisa rápida (estilo Spotlight do macOS).</summary>
public sealed class SpotlightSettings
{
    public bool Enabled { get; set; } = true;
    public string Hotkey { get; set; } = "Alt+Space";
    public SpotlightPosition Position { get; set; } = SpotlightPosition.Top;
    public SpotlightSize Size { get; set; } = SpotlightSize.Normal;
    public BackdropKind Backdrop { get; set; } = BackdropKind.Acrylic;
    public bool ShowPreview { get; set; } = true;
    public int MaxResults { get; set; } = 14;
    public bool Animations { get; set; } = true;

    /// <summary>Categorias exibidas (nomes de <c>FileCategory</c>). Vazio = todas.</summary>
    public List<string> Categories { get; set; } = new();
    public bool HideSystemFolders { get; set; } = true;
    public bool ShowHiddenFiles { get; set; }
    public bool PrioritizeApps { get; set; } = true;

    public bool Calculator { get; set; } = true;
    public bool WebSearch { get; set; } = true;
    public WebSearchEngine SearchEngine { get; set; } = WebSearchEngine.Google;
    public bool ShowRecents { get; set; } = true;
    public bool LearnFromUsage { get; set; } = true;
}

public sealed class AppSettings
{
    /// <summary>Unidades a indexar (ex.: "C:\"). Vazio = todas as unidades fixas.</summary>
    public List<string> Drives { get; set; } = new();
    public bool IncludeRemovableDrives { get; set; }
    /// <summary>Pastas ignoradas no modo varredura.</summary>
    public List<string> ExcludedFolders { get; set; } = new();

    public string MainWindowHotkey { get; set; } = "Ctrl+Alt+F";

    // aparência
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public string Accent { get; set; } = "";          // vazio = cor de destaque do Windows
    public BackdropKind WindowBackdrop { get; set; } = BackdropKind.Acrylic;
    /// <summary>Transparência do vidro (janela, pesquisa rápida e notificações), de 0 a 100.</summary>
    public int GlassTransparency { get; set; } = 75;
    public bool CompactRows { get; set; }

    public SpotlightSettings Spotlight { get; set; } = new();

    // opções de pesquisa da janela principal
    public bool MatchCase { get; set; }
    public bool WholeWord { get; set; }
    public bool MatchPath { get; set; }
    public bool MatchDiacritics { get; set; }
    public bool Regex { get; set; }

    public bool StartMinimized { get; set; }

    // atualizações
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTime? LastUpdateCheckUtc { get; set; }
    public string? SkippedUpdateVersion { get; set; }
    /// <summary>Última versão cujas novidades foram mostradas (detecta "acabou de atualizar").</summary>
    public string? LastSeenVersion { get; set; }

    /// <summary>True quando não existia settings.json ao iniciar (instalação nova).</summary>
    [JsonIgnore] public static bool IsFirstRun { get; private set; }
    public List<string> Bookmarks { get; set; } = new();

    /// <summary>Itens abertos pela pesquisa (caminho → nº de aberturas), usado para "aprender com o uso".</summary>
    public Dictionary<string, int> LaunchCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Abertos recentemente (mais recente primeiro).</summary>
    public List<string> Recents { get; set; } = new();

    /// <summary>Compatibilidade com settings.json antigos.</summary>
    [JsonPropertyName("SpotlightHotkey")]
    public string? LegacySpotlightHotkey { get => null; set { if (!string.IsNullOrEmpty(value)) Spotlight.Hotkey = value; } }

    /// <summary>Pasta de dados (índice, configurações, log). SEARCHPC_DATA troca a pasta — útil para testes e cópias portáteis.</summary>
    public static string DataFolder { get; } =
        Environment.GetEnvironmentVariable("SEARCHPC_DATA") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SearchPC");

    /// <summary>Identifica a cópia (instância única, pipe) — muda junto com a pasta de dados.</summary>
    public static string InstanceId { get; } =
        Environment.GetEnvironmentVariable("SEARCHPC_DATA") is { Length: > 0 }
            ? "SearchPC." + StableHash(DataFolder.ToLowerInvariant()).ToString("x8")
            : "SearchPC";

    // string.GetHashCode muda a cada processo; aqui precisamos do mesmo valor em todas as cópias
    private static uint StableHash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return h;
    }

    public static string SettingsPath => Path.Combine(DataFolder, "settings.json");
    public static string IndexPath => Path.Combine(DataFolder, "index.db");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        IsFirstRun = !File.Exists(SettingsPath);
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), Json) ?? new AppSettings();
                s.LaunchCounts = new Dictionary<string, int>(s.LaunchCounts, StringComparer.OrdinalIgnoreCase);
                return s;
            }
        }
        catch { /* arquivo corrompido: usa padrão */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            string tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch { }
    }

    /// <summary>Registra que um item foi aberto (recentes + contagem de uso).</summary>
    public void RecordLaunch(string path)
    {
        LaunchCounts[path] = LaunchCounts.TryGetValue(path, out int n) ? n + 1 : 1;
        Recents.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Recents.Insert(0, path);
        if (Recents.Count > 30) Recents.RemoveRange(30, Recents.Count - 30);
        if (LaunchCounts.Count > 2000)
        {
            foreach (var k in LaunchCounts.OrderBy(kv => kv.Value).Take(500).Select(kv => kv.Key).ToList()) LaunchCounts.Remove(k);
        }
    }

    public IEnumerable<DriveInfo> GetDrives()
    {
        // Linux/macOS: tudo fica sob "/" — um único volume; pseudo-sistemas e montagens externas
        // são evitados por ExcludedFoldersEffective()
        if (!OperatingSystem.IsWindows()) return new[] { new DriveInfo("/") };

        var all = DriveInfo.GetDrives().Where(d =>
        {
            try { return d.IsReady; } catch { return false; }
        });
        if (Drives.Count > 0)
            return all.Where(d => Drives.Any(x => string.Equals(x.TrimEnd('\\'), d.RootDirectory.FullName.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));
        return all.Where(d => d.DriveType == DriveType.Fixed || (IncludeRemovableDrives && d.DriveType == DriveType.Removable));
    }

    /// <summary>
    /// Sistemas de arquivos que não valem a varredura: virtuais, em memória, de rede, FUSE
    /// e os discos do Windows montados no WSL (9p/drvfs, muito lentos e já cobertos no Windows).
    /// </summary>
    private static bool SkipLinuxFs(string fs, string device)
    {
        fs = fs.ToLowerInvariant();
        if (fs.StartsWith("fuse") && fs != "fuseblk") return true; // sshfs, gvfs, snapfuse, portal…
        return fs is "proc" or "sysfs" or "devtmpfs" or "devpts" or "tmpfs" or "ramfs" or "cgroup" or "cgroup2" or "pstore" or "bpf"
                   or "securityfs" or "debugfs" or "tracefs" or "configfs" or "mqueue" or "hugetlbfs" or "autofs" or "binfmt_misc"
                   or "fusectl" or "nsfs" or "efivarfs" or "rpc_pipefs" or "squashfs" or "overlay" or "iso9660" or "udf"
                   or "9p" or "v9fs" or "drvfs" or "nfs" or "nfs4" or "cifs" or "smb3" or "smbfs" or "afs" or "ceph" or "glusterfs"
                   or "virtiofs" or "davfs" or "sshfs"
               || device.StartsWith("//");
    }

    private static readonly string[] LinuxSkip =
        { "/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/docker", "/var/lib/containers", "/var/snap", "/lost+found", "/mnt/wslg" };
    private static readonly string[] MacSkip =
        { "/System/Volumes", "/dev", "/private/var/vm", "/private/var/db", "/private/var/folders", "/cores", "/.Spotlight-V100", "/.fseventsd" };

    /// <summary>
    /// Pastas que não são varridas: as escolhidas pelo usuário e, no Linux/macOS, sistemas de arquivos
    /// virtuais (/proc, /sys…), montagens de rede/memória e, se desligado, unidades removíveis.
    /// </summary>
    public List<string> ExcludedFoldersEffective()
    {
        var list = new List<string>(ExcludedFolders);
        if (OperatingSystem.IsWindows()) return list;

        list.AddRange(OperatingSystem.IsMacOS() ? MacSkip : LinuxSkip);
        if (!IncludeRemovableDrives)
            list.AddRange(OperatingSystem.IsMacOS() ? new[] { "/Volumes" } : new[] { "/media", "/run/media" });

        if (OperatingSystem.IsLinux() && File.Exists("/proc/self/mounts"))
        {
            // nome real do sistema de arquivos (o DriveInfo do .NET traduz alguns, ex.: 9p → "v9fs")
            try
            {
                foreach (var line in File.ReadLines("/proc/self/mounts"))
                {
                    var f = line.Split(' ');
                    if (f.Length < 3) continue;
                    string root = f[1].Replace("\\040", " ");
                    if (root == "/") continue;
                    if (SkipLinuxFs(f[2], f[0])) list.Add(root);
                }
                return list;
            }
            catch { /* cai no DriveInfo abaixo */ }
        }

        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                string root = d.RootDirectory.FullName;
                if (root == "/") continue;
                bool skip = d.DriveType is DriveType.Ram or DriveType.Network or DriveType.CDRom or DriveType.Unknown
                    || (d.DriveType == DriveType.Removable && !IncludeRemovableDrives)
                    || SkipLinuxFs(d.DriveFormat, "");
                if (skip) list.Add(root);
            }
            catch { /* montagem inacessível */ }
        }
        return list;
    }
}
