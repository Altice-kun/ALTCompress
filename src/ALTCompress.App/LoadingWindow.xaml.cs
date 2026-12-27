using System.Diagnostics;
using System.Windows;

namespace ALTCompress.App;

public partial class LoadingWindow : Window
{
    public event EventHandler? CancelRequested;

    private readonly Stopwatch _speedClock = new();
    private long _firstBytes;
    private long _lastBytes;
    private bool _hasByteSample;

    public LoadingWindow(Window owner, string title)
    {
        InitializeComponent();
        Owner = owner;
        TitleText.Text = title;
        SyncBounds();
        owner.LocationChanged += Owner_BoundsChanged;
        owner.SizeChanged += Owner_SizeChanged;
        owner.StateChanged += Owner_StateChanged;
        Closed += (_, _) =>
        {
            owner.LocationChanged -= Owner_BoundsChanged;
            owner.SizeChanged -= Owner_SizeChanged;
            owner.StateChanged -= Owner_StateChanged;
        };
    }

    public void Report(int done, int total, string current, long bytesDone, long bytesTotal)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Report(done, total, current, bytesDone, bytesTotal));
            return;
        }

        OperationProgress.IsIndeterminate = false;
        OperationProgress.Value = total <= 0 ? 0 : Math.Clamp(done * 100.0 / total, 0, 100);
        PercentText.Text = total <= 0 ? "処理中" : $"{OperationProgress.Value:0.0}%";
        CountText.Text = total <= 0 ? "" : $"{done:N0} / {total:N0} 件";
        DetailText.Text = string.IsNullOrWhiteSpace(current) ? "処理中..." : current;
        UpdateSpeedAndEta(bytesDone, bytesTotal);
    }

    private void UpdateSpeedAndEta(long bytesDone, long bytesTotal)
    {
        if (bytesDone < 0 || bytesTotal <= 0)
        {
            SpeedText.Text = "計算中..."; EtaText.Text = "計算中..."; return;
        }
        if (!_hasByteSample || bytesDone < _lastBytes)
        {
            _firstBytes = bytesDone; _lastBytes = bytesDone;
            _speedClock.Restart(); _hasByteSample = true;
        }
        _lastBytes = bytesDone;
        double elapsed = _speedClock.Elapsed.TotalSeconds;
        long measuredBytes = Math.Max(0, bytesDone - _firstBytes);
        double speed = elapsed > 0.5 ? measuredBytes / elapsed : 0;
        if (speed < 1 || elapsed < 1.0)
        {
            SpeedText.Text = "計算中..."; EtaText.Text = "計算中..."; return;
        }
        SpeedText.Text = FormatRate(speed) + "/s";
        long remaining = Math.Max(0, bytesTotal - bytesDone);
        EtaText.Text = remaining == 0 ? "まもなく完了" : FormatDuration(remaining / speed);
    }

    private static string FormatRate(double bytesPerSecond)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int unit = 0; double value = bytesPerSecond;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.0} {units[unit]}";
    }

    private static string FormatDuration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "計算中...";
        var duration = TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.MaxValue.TotalSeconds));
        if (duration.TotalDays >= 1) return $"{(int)duration.TotalDays}日 {duration.Hours}時間";
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours}時間 {duration.Minutes}分";
        if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes}分 {duration.Seconds}秒";
        return $"{Math.Max(1, duration.Seconds)}秒";
    }

    public void SetWorking(string message)
    {
        OperationProgress.IsIndeterminate = true;
        PercentText.Text = "処理中";
        CountText.Text = "";
        SpeedText.Text = "計算中...";
        EtaText.Text = "計算中...";
        _hasByteSample = false;
        DetailText.Text = message;
        CancelButton.Visibility = Visibility.Collapsed;
        CancelInfo.Text = "処理が終わるまで、このウィンドウを開いたままお待ちください。";
    }

    public void SetCancelling()
    {
        CancelButton.IsEnabled = false;
        CancelButton.Content = "キャンセル中...";
        CancelInfo.Text = "安全に処理を停止しています。しばらくお待ちください。";
    }

    public void SetCompleted(string message)
    {
        OperationProgress.IsIndeterminate = false;
        OperationProgress.Value = 100;
        PercentText.Text = "完了";
        CountText.Text = "";
        SpeedText.Text = "—";
        EtaText.Text = "完了";
        DetailText.Text = message;
        CancelButton.IsEnabled = false;
        CancelButton.Content = "完了";
        CancelInfo.Text = "ウィンドウを閉じています...";
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        SetCancelling();
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Owner_BoundsChanged(object? sender, EventArgs e) => SyncBounds();
    private void Owner_SizeChanged(object sender, SizeChangedEventArgs e) => SyncBounds();

    private void Owner_StateChanged(object? sender, EventArgs e)
    {
        if (Owner.WindowState == WindowState.Minimized)
            Hide();
        else
        {
            SyncBounds();
            if (!IsVisible) Show();
        }
    }

    private void SyncBounds()
    {
        if (Owner is null) return;
        Left = Owner.Left;
        Top = Owner.Top;
        Width = Math.Max(Owner.ActualWidth, 360);
        Height = Math.Max(Owner.ActualHeight, 260);
    }
}