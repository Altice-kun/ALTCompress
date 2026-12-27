using System.Globalization;
using System.Windows;
using Microsoft.Win32;
using ALTCompress.Engine;

namespace ALTCompress.App;

public partial class MainWindow : Window
{
    private readonly List<string> _inputs = [];
    private bool _checkingUpdates;
    private bool _operationRunning;
    private CancellationTokenSource? _operationCts;
    private LoadingWindow? _loadingWindow;

    public MainWindow() => InitializeComponent();

    private void TargetSizeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (TargetSizeTextBox is null || TargetUnitCombo is null) return;
        bool enabled = UseTargetSizeCheck.IsChecked == true && !_operationRunning;
        TargetSizeTextBox.IsEnabled = enabled;
        TargetUnitCombo.IsEnabled = enabled;
    }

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
            UpdateStatus.Text = "更新専用プログラムを起動しています...";

            var updateLoading = new LoadingWindow(this, "アップデートを適用しています");
            updateLoading.SetWorking("Updaterへ更新情報を渡しています。ダウンロードと検証はUpdaterが実行します...");
            _loadingWindow = updateLoading;
            updateLoading.Show();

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
        finally
        {
            _checkingUpdates = false;
            if (updateWasAccepted)
            {
                if (_loadingWindow is { IsVisible: true } updateLoading) updateLoading.Close();
                _loadingWindow = null;
                SetBusy(false);
            }
        }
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
        InputCountLabel.Text = $"{_inputs.Count} 件";
        StatusText.Text = $"{_inputs.Count} 件の入力項目を選択中";
    }

    private async void Compress_Click(object sender, RoutedEventArgs e)
    {
        if (_operationRunning) return;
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

        long? targetBytes;
        AltcCompressionLevel selectedLevel;
        try
        {
            selectedLevel = GetSelectedCompressionLevel();
            targetBytes = GetTargetBytes();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ALTCompress - 設定エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var inputs = _inputs.ToArray();
        bool includeMarkdown = IncludeMarkdownCheck.IsChecked == true;
        bool includeText = IncludeTextCheck.IsChecked == true;
        await RunOperationAsync("ファイルを圧縮しています", async (progress, token) =>
        {
            return await Task.Run(() => AltcArchive.CompressAsync(
                inputs, save.FileName, includeMarkdown, includeText,
                progress, token, selectedLevel, targetBytes), token);
        }, result =>
        {
            ProgressBar.Value = 100;
            ProgressLabel.Text = "完了";
            string excluded = result.ExcludedFiles.Count == 0
                ? "除外ファイル: なし"
                : $"除外ファイル: {result.ExcludedFiles.Count} 件（.md / .txt）";
            string targetMessage = !result.TargetBytes.HasValue
                ? "目標サイズ: 未指定"
                : result.TargetReached
                    ? $"目標サイズ達成: {FormatBytes(result.TargetBytes.Value)}"
                    : $"目標未達: {FormatBytes(result.TargetBytes.Value)}（実測 {FormatBytes(result.ArchiveBytes)}）";
            StatusText.Text = $"完了: {result.FileCount} ファイル / 元 {FormatBytes(result.OriginalBytes)} → {FormatBytes(result.ArchiveBytes)} / 削減率 {result.ReductionPercent:F2}% / レベル {result.UsedCompressionLevel} / {targetMessage} / {excluded}";
            MessageBox.Show(StatusText.Text, "ALTCompress - 圧縮完了", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (_operationRunning) return;
        var open = new OpenFileDialog { Filter = "ALTCompress archive (*.altc)|*.altc", Title = "展開する .altc を選択" };
        if (open.ShowDialog() != true) return;
        var folder = new OpenFolderDialog { Title = "展開先フォルダーを選択", Multiselect = false };
        if (folder.ShowDialog() != true || string.IsNullOrWhiteSpace(folder.FolderName)) return;

        await RunOperationAsync("アーカイブを展開しています", async (progress, token) =>
        {
            return await Task.Run(() => AltcArchive.ExtractAsync(open.FileName, folder.FolderName, progress, token), token);
        }, count =>
        {
            ProgressBar.Value = 100;
            ProgressLabel.Text = "完了";
            StatusText.Text = $"{count} ファイルを展開しました。";
            MessageBox.Show(StatusText.Text, "ALTCompress - 展開完了", MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async Task RunOperationAsync<T>(
        string title,
        Func<IProgress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>, CancellationToken, Task<T>> operation,
        Action<T> completed)
    {
        if (_operationRunning) return;
        _operationRunning = true;
        _operationCts = new CancellationTokenSource();
        SetBusy(true);

        var loading = new LoadingWindow(this, title);
        _loadingWindow = loading;
        loading.CancelRequested += (_, _) => _operationCts?.Cancel();
        loading.Show();

        var progress = new Progress<(int Done, int Total, string Current, long BytesDone, long BytesTotal)>(p =>
        {
            ProgressBar.Value = p.Total <= 0 ? 0 : Math.Clamp(p.Done * 100.0 / p.Total, 0, 100);
            ProgressLabel.Text = $"{p.Done} / {p.Total}";
            StatusText.Text = $"{title}: {p.Current}";
            if (_loadingWindow is { IsVisible: true }) _loadingWindow.Report(p.Done, p.Total, p.Current, p.BytesDone, p.BytesTotal);
        });

        try
        {
            StatusText.Text = "処理を開始しています...";
            T result = await operation(progress, _operationCts.Token);
            loading.SetCompleted("処理が正常に完了しました。");
            completed(result);
        }
        catch (OperationCanceledException) when (_operationCts.IsCancellationRequested)
        {
            ProgressLabel.Text = "キャンセル";
            StatusText.Text = "処理をキャンセルしました。一時ファイルは可能な範囲で破棄されました。";
            loading.SetCompleted("処理をキャンセルしました。");
        }
        catch (Exception ex)
        {
            ProgressLabel.Text = "エラー";
            StatusText.Text = "エラー: " + ex.Message;
            MessageBox.Show(ex.ToString(), "ALTCompress - 処理エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            await Task.Delay(650);
            if (loading.IsVisible) loading.Close();
            _loadingWindow = null;
            _operationCts.Dispose();
            _operationCts = null;
            _operationRunning = false;
            SetBusy(false);
        }
    }

    private AltcCompressionLevel GetSelectedCompressionLevel()
    {
        if (CompressionLevelCombo.SelectedItem is System.Windows.Controls.ComboBoxItem item &&
            Enum.TryParse(item.Tag?.ToString(), out AltcCompressionLevel level))
            return level;
        return AltcCompressionLevel.Maximum;
    }

    private long? GetTargetBytes()
    {
        if (UseTargetSizeCheck.IsChecked != true) return null;
        if (!decimal.TryParse(TargetSizeTextBox.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal amount) || amount <= 0)
            throw new InvalidOperationException("目標サイズには0より大きい数値を入力してください。");
        decimal multiplier = TargetUnitCombo.SelectedIndex == 1 ? 1024m * 1024m * 1024m : 1024m * 1024m;
        decimal bytes = amount * multiplier;
        if (bytes > long.MaxValue) throw new InvalidOperationException("目標サイズが大きすぎます。");
        return decimal.ToInt64(decimal.Round(bytes, 0, MidpointRounding.AwayFromZero));
    }

    private void SetBusy(bool busy)
    {
        CompressButton.IsEnabled = !busy;
        ExtractButton.IsEnabled = !busy;
        CheckUpdatesButton.IsEnabled = !busy;
        InputList.IsEnabled = !busy;
        CompressionLevelCombo.IsEnabled = !busy;
        UseTargetSizeCheck.IsEnabled = !busy;
        TargetSizeTextBox.IsEnabled = !busy && UseTargetSizeCheck.IsChecked == true;
        TargetUnitCombo.IsEnabled = !busy && UseTargetSizeCheck.IsChecked == true;
        IncludeMarkdownCheck.IsEnabled = !busy;
        IncludeTextCheck.IsEnabled = !busy;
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