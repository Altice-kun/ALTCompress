using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;

internal static class Program
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        string work = Path.Combine(Path.GetTempPath(), "ALTCompress", "Updater-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string logPath = Path.Combine(work, "update.log");

        try
        {
            var options = ParseArguments(args);
            string targetExe = Path.GetFullPath(options["target"]);
            int processId = int.Parse(options["pid"]);
            Uri packageUri = new(options["package-url"]);
            Uri checksumUri = new(options["checksum-url"]);
            string expectedVersion = options["version"];

            Log(logPath, $"Updater started. Target={targetExe}; Version={expectedVersion}");
            string zipPath = Path.Combine(work, "package.zip");
            string checksumPath = Path.Combine(work, "package.sha256");

            await DownloadAsync(packageUri, zipPath);
            await DownloadAsync(checksumUri, checksumPath);
            VerifyChecksum(zipPath, checksumPath);
            Log(logPath, "SHA-256 verification succeeded.");

            try
            {
                using var oldProcess = Process.GetProcessById(processId);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                try
                {
                    await oldProcess.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("ALTCompress本体が終了しませんでした。");
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }

            string stage = Path.Combine(work, "stage");
            Directory.CreateDirectory(stage);
            ZipFile.ExtractToDirectory(zipPath, stage, overwriteFiles: true);

            string stagedExe = Path.Combine(stage, "ALTCompress.exe");
            if (!File.Exists(stagedExe))
                throw new InvalidDataException("更新ZIPのルートに ALTCompress.exe がありません。");

            string stagedVersionText = FileVersionInfo.GetVersionInfo(stagedExe).FileVersion ?? "";
            if (!Version.TryParse(stagedVersionText, out var stagedVersion) ||
                !Version.TryParse(expectedVersion, out var requestedVersion) ||
                stagedVersion.Major != requestedVersion.Major ||
                stagedVersion.Minor != requestedVersion.Minor ||
                stagedVersion.Build != requestedVersion.Build)
                throw new InvalidDataException($"更新パッケージのバージョンが一致しません。要求={expectedVersion}; 実際={stagedVersionText}");

            string backupExe = targetExe + ".altcompress-backup";
            if (File.Exists(targetExe))
                File.Copy(targetExe, backupExe, overwrite: true);

            Exception? replaceError = null;
            bool replaced = false;
            for (int attempt = 1; attempt <= 12; attempt++)
            {
                try
                {
                    File.Copy(stagedExe, targetExe, overwrite: true);
                    replaced = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    replaceError = ex;
                    Log(logPath, $"Replace attempt {attempt} failed: {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }

            if (!replaced)
                throw new IOException("本体EXEを置き換えられませんでした。", replaceError);

            var info = FileVersionInfo.GetVersionInfo(targetExe);
            Log(logPath, $"Replacement succeeded. FileVersion={info.FileVersion}");
            Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });
            Log(logPath, "Updated application launched.");

            TryDelete(backupExe);
            return 0;
        }
        catch (Exception ex)
        {
            Log(logPath, "UPDATE FAILED: " + ex);
            ShowError("ALTCompressの更新に失敗しました。\n旧バージョンへの復元を試みます。\n\n" +
                      ex.Message + "\n\nログ: " + logPath);
            TryRestore(args, logPath);
            return 1;
        }
    }

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length - 1; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("更新引数が正しくありません。");
            result[args[i][2..]] = args[i + 1];
        }

        foreach (string required in new[] { "pid", "target", "package-url", "checksum-url", "version" })
            if (!result.ContainsKey(required))
                throw new ArgumentException("必要な更新引数がありません: --" + required);

        return result;
    }

    private static async Task DownloadAsync(Uri uri, string destination)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("更新URLはHTTPSである必要があります。");

        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output);
    }

    private static void VerifyChecksum(string zipPath, string checksumPath)
    {
        string expected = File.ReadAllText(checksumPath)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "";

        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("SHA-256チェックサムの形式が正しくありません。");

        using var stream = File.OpenRead(zipPath);
        string actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新ファイルのSHA-256検証に失敗しました。");
    }

    private static void TryRestore(string[] args, string logPath)
    {
        try
        {
            var options = ParseArguments(args);
            string target = Path.GetFullPath(options["target"]);
            string backup = target + ".altcompress-backup";
            if (File.Exists(backup))
            {
                File.Copy(backup, target, overwrite: true);
                TryDelete(backup);
                Log(logPath, "Previous executable restored.");
            }

            int processId = int.Parse(options["pid"]);
            bool oldProcessStillRunning;
            try
            {
                using var process = Process.GetProcessById(processId);
                oldProcessStillRunning = !process.HasExited;
            }
            catch (ArgumentException)
            {
                oldProcessStillRunning = false;
            }

            if (!oldProcessStillRunning && File.Exists(target))
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception restoreError)
        {
            Log(logPath, "Rollback failed: " + restoreError);
        }
    }

    private static void Log(string path, string message) =>
        File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}", Encoding.UTF8);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void ShowError(string message)
    {
        try { MessageBox(IntPtr.Zero, message, "ALTCompress - 更新エラー", 0x10); }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
