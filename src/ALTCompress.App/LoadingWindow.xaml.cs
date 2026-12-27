using System.Windows;

namespace ALTCompress.App;

public partial class LoadingWindow : Window
{
    public event EventHandler? CancelRequested;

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

    public void Report(int done, int total, string current)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Report(done, total, current));
            return;
        }

        OperationProgress.IsIndeterminate = false;
        OperationProgress.Value = total <= 0 ? 0 : Math.Clamp(done * 100.0 / total, 0, 100);
        PercentText.Text = total <= 0 ? "処理中" : $"{OperationProgress.Value:0.0}%";
        CountText.Text = total <= 0 ? "" : $"{done:N0} / {total:N0} 件";
        DetailText.Text = string.IsNullOrWhiteSpace(current) ? "処理中..." : current;
    }

    public void SetWorking(string message)
    {
        OperationProgress.IsIndeterminate = true;
        PercentText.Text = "処理中";
        CountText.Text = "";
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