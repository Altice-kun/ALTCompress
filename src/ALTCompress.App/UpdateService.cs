using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ALTCompress-Updater/1.2");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    // AssemblyVersion is commonly emitted as 1.2.3.0 while GitHub tags use 1.2.3.
    // Compare both as three-part release versions to avoid treating the same release
    // as newer/older merely because one side has a revision component.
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

    public static async Task DownloadAndInstallAsync(
        ReleaseUpdate update,
        int processId,
        CancellationToken cancellationToken = default)
    {
        string work = Path.Combine(Path.GetTempPath(), "ALTCompress", "Update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);

        string zipPath = Path.Combine(work, PackageName);
        string checksumPath = Path.Combine(work, ChecksumName);
        await DownloadAsync(update.PackageUrl, zipPath, cancellationToken);
        await DownloadAsync(update.ChecksumUrl, checksumPath, cancellationToken);

        string expectedHash = (await File.ReadAllTextAsync(checksumPath, cancellationToken))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "";

        if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
            throw new InvalidDataException("チェックサムファイルの形式が正しくありません。");

        await using (var package = File.OpenRead(zipPath))
        {
            string actualHash = Convert.ToHexString(await SHA256.HashDataAsync(package, cancellationToken));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新ファイルのSHA-256検証に失敗しました。更新を中止しました。");
        }

        string targetExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("実行ファイルのパスを取得できません。");

        string scriptPath = Path.Combine(work, "apply-update.ps1");
        await File.WriteAllTextAsync(scriptPath, InstallerScript, cancellationToken);

        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (string arg in new[]
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
            "-ProcessId", processId.ToString(),
            "-TargetExe", targetExe,
            "-PackageZip", zipPath,
            "-WorkDirectory", work
        })
        {
            start.ArgumentList.Add(arg);
        }

        if (Process.Start(start) is null)
            throw new InvalidOperationException("更新プログラムを起動できませんでした。");

        System.Windows.Application.Current.Shutdown();
    }

    private static async Task DownloadAsync(Uri uri, string destination, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, cancellationToken);
    }

    private const string InstallerScript = """
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$TargetExe,
    [Parameter(Mandatory=$true)][string]$PackageZip,
    [Parameter(Mandatory=$true)][string]$WorkDirectory
)
$ErrorActionPreference = 'Stop'
$log = Join-Path $WorkDirectory 'update.log'
$stage = Join-Path $WorkDirectory 'stage'
$backup = "$TargetExe.altcompress-backup"

function Write-UpdateLog([string]$Message) {
    $line = "[$(Get-Date -Format o)] $Message"
    Add-Content -LiteralPath $log -Value $line
}

try {
    Write-UpdateLog "Updater started. Target=$TargetExe"
    try {
        Wait-Process -Id $ProcessId -Timeout 60 -ErrorAction Stop
    }
    catch {
        if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) {
            throw 'Application did not close in time.'
        }
    }

    Expand-Archive -LiteralPath $PackageZip -DestinationPath $stage -Force
    $newExe = Join-Path $stage 'ALTCompress.exe'
    if (-not (Test-Path -LiteralPath $newExe -PathType Leaf)) {
        throw 'Update package does not contain ALTCompress.exe at its root.'
    }

    if (Test-Path -LiteralPath $TargetExe) {
        Copy-Item -LiteralPath $TargetExe -Destination $backup -Force
    }

    $copied = $false
    for ($attempt = 1; $attempt -le 8 -and -not $copied; $attempt++) {
        try {
            Copy-Item -LiteralPath $newExe -Destination $TargetExe -Force
            $copied = $true
        }
        catch {
            Write-UpdateLog "Replace attempt $attempt failed: $($_.Exception.Message)"
            if ($attempt -eq 8) { throw }
            Start-Sleep -Seconds 2
        }
    }

    $newVersion = (Get-Item -LiteralPath $TargetExe).VersionInfo.FileVersion
    Write-UpdateLog "Replacement succeeded. FileVersion=$newVersion"
    Start-Process -FilePath $TargetExe
    Write-UpdateLog "New application process launched."

    if (Test-Path -LiteralPath $backup) {
        Remove-Item -LiteralPath $backup -Force
    }
}
catch {
    Write-UpdateLog "UPDATE FAILED: $($_.Exception.ToString())"
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show(
        "ALTCompressの更新に失敗しました。旧バージョンを維持しています。" +
        [Environment]::NewLine + $_.Exception.Message +
        [Environment]::NewLine + "ログ: $log",
        'ALTCompress 更新エラー', 'OK', 'Error'
    ) | Out-Null

    if (Test-Path -LiteralPath $backup) {
        Copy-Item -LiteralPath $backup -Destination $TargetExe -Force
    }
    if (Test-Path -LiteralPath $TargetExe) {
        Start-Process -FilePath $TargetExe
    }
}
""";
}
