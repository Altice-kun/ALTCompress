using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace ALTCompress.App;

internal sealed class NoReleasePublishedException : Exception { }

internal sealed record ReleaseUpdate(Version Version, string Notes, Uri PackageUrl, Uri ChecksumUrl);

internal static class UpdateService
{
    private const string Repository = "Altice-kun/ALTCompress";
    private const string PackageName = "ALTCompress-win-x64.zip";
    private const string ChecksumName = "ALTCompress-win-x64.zip.sha256";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ALTCompress/1.2");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static Version NormalizeReleaseVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0));

    public static Version CurrentVersion =>
        NormalizeReleaseVersion(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0));

    public static async Task<ReleaseUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new NoReleasePublishedException();

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = json.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var rawVersion))
            throw new InvalidDataException($"Release version is invalid: {tag}");

        var version = NormalizeReleaseVersion(rawVersion);
        if (version <= CurrentVersion) return null;

        string notes = root.TryGetProperty("body", out var body)
            ? body.GetString() ?? "更新内容は公開されていません。"
            : "更新内容は公開されていません。";

        Uri? package = null;
        Uri? checksum = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            string? url = asset.GetProperty("browser_download_url").GetString();
            if (string.IsNullOrWhiteSpace(url)) continue;

            if (name.Equals(PackageName, StringComparison.OrdinalIgnoreCase))
                package = new Uri(url);
            if (name.Equals(ChecksumName, StringComparison.OrdinalIgnoreCase))
                checksum = new Uri(url);
        }

        if (package is null || checksum is null)
            throw new InvalidDataException("Releaseに更新パッケージまたはSHA-256チェックサムがありません。");

        return new ReleaseUpdate(version, notes, package, checksum);
    }

    public static Task DownloadAndInstallAsync(
        ReleaseUpdate update,
        int processId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string targetExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("実行中の本体EXEのパスを取得できません。");
        string updaterExe = Path.Combine(AppContext.BaseDirectory, "ALTCompress.Updater.exe");

        if (!File.Exists(updaterExe))
            throw new FileNotFoundException(
                "更新専用プログラム ALTCompress.Updater.exe が見つかりません。最新版のインストーラーで修復してください。",
                updaterExe);

        var start = new ProcessStartInfo
        {
            FileName = updaterExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };

        AddArgument(start, "--pid", processId.ToString());
        AddArgument(start, "--target", targetExe);
        AddArgument(start, "--package-url", update.PackageUrl.AbsoluteUri);
        AddArgument(start, "--checksum-url", update.ChecksumUrl.AbsoluteUri);
        AddArgument(start, "--version", update.Version.ToString(3));

        if (Process.Start(start) is null)
            throw new InvalidOperationException("ALTCompress.Updater.exeを起動できませんでした。");

        System.Windows.Application.Current.Shutdown();
        return Task.CompletedTask;
    }

    private static void AddArgument(ProcessStartInfo start, string name, string value)
    {
        start.ArgumentList.Add(name);
        start.ArgumentList.Add(value);
    }
}
