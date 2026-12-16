using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyRemote.Desktop.Dialogs;

/// <summary>
/// Non-focus-stealing bottom-right toast shown when a chat message arrives while the chat panel is hidden or inactive.
/// </summary>
public partial class ChatToastWindow : Window
{
    private static ChatToastWindow? _active;

    private readonly DispatcherTimer _autoClose = new() { Interval = TimeSpan.FromSeconds(5.5) };
    private Action? _onClick;

    private ChatToastWindow()
    {
        InitializeComponent();
        _autoClose.Tick += (_, _) =>
        {
            _autoClose.Stop();
            Close();
        };
        Loaded += (_, _) => PositionBottomRight();
        Closed += (_, _) =>
        {
            _autoClose.Stop();
            if (ReferenceEquals(_active, this)) _active = null;
        };
    }

    public static void ShowMessage(string senderName, string message, Action? onClick)
    {
        if (Application.Current is null) return;

        if (_active is { IsLoaded: true } existing)
        {
            existing.UpdateContent(senderName, message, onClick);
            return;
        }

        var toast = new ChatToastWindow();
        _active = toast;
        toast.UpdateContent(senderName, message, onClick);
        toast.Show();
    }

    public static void DismissActive()
    {
        if (_active is null) return;
        try { _active.Close(); } catch { /* already closing */ }
        _active = null;
    }

    private void UpdateContent(string senderName, string message, Action? onClick)
    {
        SenderText.Text = senderName;
        MessageText.Text = message;
        _onClick = onClick;
        _autoClose.Stop();
        _autoClose.Start();
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left + 8, area.Right - ActualWidth - 10);
        Top = Math.Max(area.Top + 8, area.Bottom - ActualHeight - 10);
    }

    private void Card_Click(object sender, MouseButtonEventArgs e)
    {
        var callback = _onClick;
        _autoClose.Stop();
        Close();
        callback?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _autoClose.Stop();
        Close();
    }
}
