using System.Windows;
using Microsoft.Win32;
using ALTCompress.Engine;

namespace ALTCompress.App;

public partial class MainWindow : Window
{
    private readonly List<string> _inputs = [];
    private bool _checkingUpdates;

    public MainWindow() => InitializeComponent();

    private async void Window_Loaded(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(showUpToDate: false);

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(showUpToDate: true);

    private async Task CheckForUpdatesAsync(bool showUpToDate)
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        UpdateStatus.Text = "更新を確認しています...";
        bool updateWasAccepted = false;
        try
        {
            var update = await UpdateService.CheckAsync();
            if (update is null)
            {
                UpdateStatus.Text = $"最新版です（v{UpdateService.CurrentVersion.ToString(3)}）";
                if (showUpToDate)
                    MessageBox.Show("現在のバージョンは最新です。", "ALTCompress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            UpdateStatus.Text = $"新しいバージョン v{update.Version.ToString(3)} が利用可能";
            string notes = update.Notes.Length > 1800 ? update.Notes[..1800] + "…" : update.Notes;
            var answer = MessageBox.Show(
                $"新しいバージョン v{update.Version.ToString(3)} が見つかりました。\n現在: v{UpdateService.CurrentVersion.ToString(3)}\n\n更新内容:\n{notes}\n\nダウンロードして更新しますか？",
                "ALTCompress - アップデート", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;

            updateWasAccepted = true;
            SetBusy(true);
            UpdateStatus.Text = "更新ファイルをダウンロード・検証しています...";
            await UpdateService.DownloadAndInstallAsync(update, Environment.ProcessId);
        }
        catch (NoReleasePublishedException)
        {
            UpdateStatus.Text = "更新配信の初回リリース待ち";
            if (showUpToDate)
                MessageBox.Show("GitHub Releasesに初回バージョンがまだ公開されていません。初回リリース後に自動更新を利用できます。", "ALTCompress", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = "更新確認に失敗しました";
            if (showUpToDate || updateWasAccepted)
                MessageBox.Show(ex.Message, "ALTCompress - 更新エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _checkingUpdates = false; }
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "圧縮するファイルを選択" };
        if (dialog.ShowDialog() == true) AddInputs(dialog.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "圧縮するフォルダーを選択", Multiselect = false };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            AddInputs([dialog.FolderName]);
    }

    private void AddInputs(IEnumerable<string> paths)
    {
        foreach (string path in paths)
            if (!_inputs.Contains(path, StringComparer.OrdinalIgnoreCase)) _inputs.Add(path);
        RefreshList();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _inputs.Clear();
        RefreshList();
    }

    private void RefreshList()
    {
        InputList.ItemsSource = null;
        InputList.ItemsSource = _inputs.ToArray();
        StatusText.Text = $"{_inputs.Count} 件の入力項目を選択中";
    }

    private async void Compress_Click(object sender, RoutedEventArgs e)
    {
        if (_inputs.Count == 0)
        {
            MessageBox.Show("先にファイルまたはフォルダーを追加してください。", "ALTCompress",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var save = new SaveFileDialog
        {
            Filter = "ALTCompress archive (*.altc)|*.altc",
            DefaultExt = ".altc",
            AddExtension = true,
            FileName = "Archive.altc"
        };
        if (save.ShowDialog() != true) return;

        SetBusy(true);
        try
        {
            var progress = new Progress<(int Done, int Total, string Current)>(p =>
            {
                ProgressBar.Value = 100.0 * p.Done / Math.Max(1, p.Total);
                ProgressLabel.Text = $"{p.Done}/{p.Total}";
                StatusText.Text = $"圧縮中: {p.Current}";
            });
            var result = await AltcArchive.CompressAsync(
                _inputs.ToArray(), save.FileName,
                IncludeMarkdownCheck.IsChecked == true,
                IncludeTextCheck.IsChecked == true,
                progress);

            ProgressBar.Value = 100;
            ProgressLabel.Text = "完了";
            string excluded = result.ExcludedFiles.Count == 0
                ? "除外ファイル: なし"
                : $"除外ファイル: {result.ExcludedFiles.Count} 件（.md / .txt）";
            StatusText.Text = $"完了: {result.FileCount} ファイル / 元 {FormatBytes(result.OriginalBytes)} → {FormatBytes(result.ArchiveBytes)} / 削減率 {result.ReductionPercent:F2}% / {excluded}";
            MessageBox.Show(StatusText.Text, "ALTCompress - 圧縮完了", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "エラー: " + ex.Message;
            MessageBox.Show(ex.ToString(), "ALTCompress - 圧縮エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Filter = "ALTCompress archive (*.altc)|*.altc", Title = "展開する .altc を選択" };
        if (open.ShowDialog() != true) return;
        var folder = new OpenFolderDialog { Title = "展開先フォルダーを選択", Multiselect = false };
        if (folder.ShowDialog() != true || string.IsNullOrWhiteSpace(folder.FolderName)) return;

        SetBusy(true);
        try
        {
            var progress = new Progress<(int Done, int Total, string Current)>(p =>
            {
                ProgressBar.Value = 100.0 * p.Done / Math.Max(1, p.Total);
                ProgressLabel.Text = $"{p.Done}/{p.Total}";
                StatusText.Text = $"展開中: {p.Current}";
            });
            int count = await AltcArchive.ExtractAsync(open.FileName, folder.FolderName, progress);
            ProgressBar.Value = 100;
            ProgressLabel.Text = "完了";
            StatusText.Text = $"{count} ファイルを展開しました。";
            MessageBox.Show(StatusText.Text, "ALTCompress - 展開完了", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "エラー: " + ex.Message;
            MessageBox.Show(ex.ToString(), "ALTCompress - 展開エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        CompressButton.IsEnabled = !busy;
        ExtractButton.IsEnabled = !busy;
        ProgressBar.Value = 0;
        if (busy) { ProgressLabel.Text = "処理中"; StatusText.Text = "処理を開始しています..."; }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}
