using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ZmkOverlay.App.Interop;
using ZmkOverlay.App.Text;
using ZmkOverlay.Core.Studio;

namespace ZmkOverlay.App.Settings;

/// <summary>
/// キーボードから読む小さな画面。読めたら <see cref="Result"/> に入れて、DialogResult = true で閉じる。
///
/// シリアルポートを開いているあいだは、ブラウザの ZMK Studio がつなげない。開くのはこの画面が動いているあいだだけで、
/// 読み終わる・失敗する・やめる、のどれでも閉じる。
/// </summary>
internal partial class KeyboardReadWindow : Window
{
    /// <summary>アンロックキーが押されるのを待つ長さ。</summary>
    private static readonly TimeSpan UnlockTimeout = TimeSpan.FromMinutes(2);

    private CancellationTokenSource? _cancel;
    private bool _busy;

    public KeyboardReadWindow()
    {
        InitializeComponent();

        Title = UiText.KeyboardReadTitle;
        SearchAgainButton.Content = UiText.KeyboardSearchAgain;
        ReadButton.Content = UiText.KeyboardReadButton;
        CancelButton.Content = UiText.Cancel;

        Loaded += async (_, _) => await SearchAsync();
        Closing += (_, _) => _cancel?.Cancel();
    }

    /// <summary>読んだ内容。読めなかったら null。</summary>
    public KeyboardSnapshot? Result { get; private set; }

    private async Task SearchAsync()
    {
        ShowBusy(UiText.KeyboardSearching, "");
        KeyboardList.Visibility = Visibility.Collapsed;
        ReadButton.Visibility = SearchAgainButton.Visibility = Visibility.Collapsed;

        using var cancel = Begin();

        List<StudioKeyboard> found;
        List<string> busy;
        try
        {
            (found, busy) = await Task.Run(() => StudioPorts.Find(cancel.Token));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            End();
        }

        if (found.Count == 1)
        {
            await ReadAsync(found[0]);
            return;
        }

        if (found.Count == 0)
        {
            ShowStopped(UiText.KeyboardNotFound,
                UiText.KeyboardNotFoundHelp + (busy.Count > 0 ? "\n\n" + UiText.KeyboardPortsBusy(string.Join(", ", busy)) : ""));
            SearchAgainButton.Visibility = Visibility.Visible;
            return;
        }

        ShowStopped(UiText.KeyboardChoose, "");
        KeyboardList.ItemsSource = found.Select(k => new ListBoxItem
        {
            Content = $"{k.Name}  ({k.Port})",
            Tag = k,
        }).ToList();
        KeyboardList.SelectedIndex = 0;
        KeyboardList.Visibility = Visibility.Visible;
        ReadButton.Visibility = SearchAgainButton.Visibility = Visibility.Visible;
    }

    private async Task ReadAsync(StudioKeyboard keyboard)
    {
        ShowBusy(UiText.KeyboardReading(keyboard.Name), "");
        KeyboardList.Visibility = Visibility.Collapsed;
        ReadButton.Visibility = SearchAgainButton.Visibility = Visibility.Collapsed;

        using var cancel = Begin();

        try
        {
            Result = await Task.Run(() =>
            {
                using var connection = SerialStudioConnection.Open(keyboard.Port);
                return KeyboardReader.Read(
                    new StudioClient(connection),
                    () => Dispatcher.Invoke(() => ShowBusy(UiText.KeyboardPressUnlock(keyboard.Name), UiText.KeyboardUnlockNote)),
                    UnlockTimeout,
                    ProjectLinks.AppVersion,
                    cancel.Token);
            });
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is StudioException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            var reason = ex is UnauthorizedAccessException ? UiText.KeyboardPortsBusy(keyboard.Port) : ex.Message;
            ShowStopped(UiText.KeyboardReadFailed(reason), "");
            SearchAgainButton.Visibility = Visibility.Visible;
            return;
        }
        finally
        {
            End();
        }

        // 読み終わる直前に「やめる」で閉じていたら、もう結果を返せない（読んだものは捨てる）。
        if (IsVisible) DialogResult = true;
    }

    private async void OnRead(object sender, RoutedEventArgs e)
    {
        if (_busy || KeyboardList.SelectedItem is not ListBoxItem { Tag: StudioKeyboard keyboard }) return;
        await ReadAsync(keyboard);
    }

    private async void OnSearchAgain(object sender, RoutedEventArgs e)
    {
        if (!_busy) await SearchAsync();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _cancel?.Cancel();
        DialogResult = false;
    }

    private CancellationTokenSource Begin()
    {
        _busy = true;
        _cancel = new CancellationTokenSource();
        return _cancel;
    }

    private void End()
    {
        _busy = false;
        _cancel = null;
    }

    private void ShowBusy(string status, string detail)
    {
        Status.Text = status;
        Detail.Text = detail;
        Detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
    }

    private void ShowStopped(string status, string detail)
    {
        ShowBusy(status, detail);
        Progress.Visibility = Visibility.Collapsed;
    }
}
