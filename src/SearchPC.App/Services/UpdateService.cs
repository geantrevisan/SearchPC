using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SearchPC.App.Services;

/// <summary>Uma versão mais nova publicada no GitHub.</summary>
public sealed class UpdateInfo
{
    public UpdateInfo(Version version, string tag, string notes, string pageUrl)
    {
        Version = version;
        Tag = tag;
        Notes = notes;
        PageUrl = pageUrl;
    }

    public Version Version { get; }
    public string Tag { get; }
    public string Notes { get; }
    public string PageUrl { get; }

    /// <summary>Arquivo para esta instalação (Setup .exe ou ZIP portátil); null se a release não tiver.</summary>
    public string? AssetName { get; set; }
    public string? AssetUrl { get; set; }
    public long AssetSize { get; set; }
    public bool IsInstaller { get; set; }

    /// <summary>SHA256SUMS.txt publicado na release, se houver.</summary>
    public string? ChecksumsUrl { get; set; }

    public string VersionText => UpdateService.Format(Version);
}

/// <summary>
/// Verifica as releases do SearchPC no GitHub e atualiza o app:
///  - instalado pelo Setup → baixa SearchPC-Setup-x.y.z.exe e executa em modo silencioso
///    (o instalador reabre o SearchPC ao terminar);
///  - cópia portátil → baixa o ZIP e um pequeno script troca os arquivos depois que o SearchPC fecha.
/// Os downloads são conferidos com o SHA256SUMS.txt da release.
/// </summary>
public static class UpdateService
{
    public const string Repository = "geantrevisan/SearchPC";
    public static string RepositoryUrl => $"https://github.com/{Repository}";
    public static string ReleasesPage => $"{RepositoryUrl}/releases";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SearchPC/{Format(CurrentVersion)} (+{RepositoryUrl})");
        return http;
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string Format(Version v) => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    /// <summary>True quando instalado pelo Setup (o Inno Setup deixa o desinstalador ao lado do exe).</summary>
    public static bool IsInstalledCopy => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>Retorna a última release se for mais nova que esta versão; senão null.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // nenhuma release publicada ainda
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (ParseVersion(tag) is not Version latest || latest <= CurrentVersion) return null;

        var info = new UpdateInfo(
            latest, tag,
            root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            root.TryGetProperty("html_url", out var page) ? page.GetString() ?? ReleasesPage : ReleasesPage);

        bool installed = IsInstalledCopy;
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                string url = a.GetProperty("browser_download_url").GetString() ?? "";
                long size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                if (!IsGitHubUrl(url)) continue;
                // Linux/macOS: a atualização é feita pelo pacote da página de releases (sem instalação automática)
                if (!OperatingSystem.IsWindows() && !name.StartsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase)) continue;

                if (name.StartsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                    info.ChecksumsUrl = url;
                else if (installed && Regex.IsMatch(name, @"^SearchPC-Setup-.*\.exe$", RegexOptions.IgnoreCase))
                {
                    info.AssetName = name; info.AssetUrl = url; info.AssetSize = size; info.IsInstaller = true;
                }
                else if (!installed && Regex.IsMatch(name, @"^SearchPC-.*-win-x64-portable\.zip$", RegexOptions.IgnoreCase))
                {
                    info.AssetName = name; info.AssetUrl = url; info.AssetSize = size; info.IsInstaller = false;
                }
            }
        }
        return info;
    }

    /// <summary>"v1.2.3", "1.2", "v1.2.3-beta" → 1.2.3.</summary>
    public static Version? ParseVersion(string tag)
    {
        var m = Regex.Match(tag ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
    }

    private static bool IsGitHubUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Baixa o arquivo da atualização e confere tamanho e SHA-256. Retorna o caminho local.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (info.AssetUrl == null || info.AssetName == null)
            throw new InvalidOperationException("Esta versão não tem arquivo de atualização para esta instalação.");

        string assetName = info.AssetName;
        string dir = Path.Combine(Path.GetTempPath(), "SearchPC", "update", info.VersionText);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, Path.GetFileName(assetName));
        string part = path + ".part";

        using (var response = await Http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? info.AssetSize;
            await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = File.Create(part);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        if (info.AssetSize > 0 && new FileInfo(part).Length != info.AssetSize)
        {
            File.Delete(part);
            throw new InvalidDataException("O download veio incompleto. Tente novamente.");
        }

        if (info.ChecksumsUrl != null)
        {
            string sums = await Http.GetStringAsync(info.ChecksumsUrl, ct).ConfigureAwait(false);
            string? expected = sums.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.EndsWith(assetName, StringComparison.OrdinalIgnoreCase))
                .Select(l => Regex.Match(l, "[0-9a-fA-F]{64}").Value)
                .FirstOrDefault(h => h.Length == 64);
            if (expected == null)
            {
                Log.Info($"Atualização: {assetName} não consta em SHA256SUMS; verificação de hash ignorada.");
            }
            else
            {
                string actual;
                await using (var fs = File.OpenRead(part))
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(part);
                    throw new InvalidDataException("O arquivo baixado não confere com o checksum publicado. A atualização foi cancelada.");
                }
            }
        }
        else
        {
            Log.Info("Atualização: a release não publica SHA256SUMS; apenas o tamanho foi verificado.");
        }

        File.Move(part, path, overwrite: true);
        progress?.Report(1.0);
        return path;
    }

    /// <summary>
    /// Inicia a instalação. Quem chama deve fechar o SearchPC logo em seguida
    /// (o Setup fecha de qualquer forma; o atualizador portátil espera o processo terminar).
    /// </summary>
    public static void StartInstall(UpdateInfo info, string downloadedFile)
    {
        if (info.IsInstaller)
        {
            // O Inno Setup reaproveita a pasta e o modo de instalação anteriores (usuário ou todos);
            // /SILENT mostra só o progresso, e o instalador reabre o SearchPC no final.
            Process.Start(new ProcessStartInfo(downloadedFile, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS")
            {
                UseShellExecute = true,
            });
            return;
        }

        // Portátil: descompacta ao lado do download e um script troca os arquivos depois que o app fecha.
        string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (!CanWrite(appDir))
            throw new UnauthorizedAccessException($"Sem permissão para gravar em \"{appDir}\". Baixe a nova versão pela página de releases.");

        string staging = Path.Combine(Path.GetDirectoryName(downloadedFile)!, "files");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        ZipFile.ExtractToDirectory(downloadedFile, staging);
        if (!File.Exists(Path.Combine(staging, "SearchPC.exe")))
            throw new InvalidDataException("O pacote baixado não contém o SearchPC.exe.");

        int pid = Environment.ProcessId;
        string script = Path.Combine(Path.GetDirectoryName(downloadedFile)!, "aplicar-atualizacao.cmd");
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("set /a tries=0");
        sb.AppendLine(":wait");
        sb.AppendLine($"tasklist /fi \"PID eq {pid}\" | find \"{pid}\" >nul || goto copy");
        sb.AppendLine("set /a tries+=1");
        sb.AppendLine("if %tries% geq 60 goto copy");
        sb.AppendLine("timeout /t 1 /nobreak >nul");
        sb.AppendLine("goto wait");
        sb.AppendLine(":copy");
        sb.AppendLine($"xcopy \"{staging}\\*\" \"{appDir}\\\" /e /y /q /r >nul");
        sb.AppendLine($"start \"\" \"{Path.Combine(appDir, "SearchPC.exe")}\" --restarted");
        sb.AppendLine("(goto) 2>nul & del \"%~f0\"");
        File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{script}\"\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".searchpc-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>O CHANGELOG.md embutido no app: "novidades" da versão instalada, offline.</summary>
public static class ReleaseNotes
{
    public static string Changelog { get; } = Load();

    /// <summary>O changelog sem título e comentários, a partir da versão mais nova.</summary>
    public static string Body
    {
        get
        {
            string text = Regex.Replace(Changelog.Replace("\r", ""), "<!--.*?-->", "", RegexOptions.Singleline);
            return string.Join("\n", text.Split('\n').SkipWhile(l => !l.StartsWith("## "))).Trim();
        }
    }

    private static string Load()
    {
        using var stream = typeof(ReleaseNotes).Assembly.GetManifestResourceStream("CHANGELOG.md");
        if (stream == null) return "";
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
