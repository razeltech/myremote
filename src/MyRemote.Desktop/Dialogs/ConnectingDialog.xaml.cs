using System.Windows;

namespace MyRemote.Desktop.Dialogs;

/// <summary>Non-blocking "Connecting…" dialog with a live phase line and a working Cancel button.</summary>
public partial class ConnectingDialog : Window
{
    private readonly CancellationTokenSource _cts = new();
    private bool _closedByCode;

    public ConnectingDialog(string target)
    {
        InitializeComponent();
        TargetText.Text = target;
        var app = Application.Current;
        var owner = app is not null && app.Dispatcher.CheckAccess() ? app.MainWindow : null;
        if (owner is { IsVisible: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    /// <summary>Cancelled when the user clicks Cancel or closes the dialog.</summary>
    public CancellationToken Token => _cts.Token;

    public void SetPhase(string text) => Dispatcher.BeginInvoke(() => PhaseText.Text = text);

    /// <summary>Closes the dialog from code (success or failure) without treating it as a cancel.</summary>
    public void CloseQuietly()
    {
        // On the UI thread close right now: a message shown next must never be owned by this closing window
        // (that left an invisible modal dialog behind and the main window looked frozen).
        if (Dispatcher.CheckAccess()) CloseNow();
        else Dispatcher.BeginInvoke(CloseNow);
    }

    private void CloseNow()
    {
        if (_closedByCode) return;
        _closedByCode = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        PhaseText.Text = "Cancelling…";
        CancelButton.IsEnabled = false;
        _cts.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_closedByCode) _cts.Cancel();
        base.OnClosed(e);
    }
}
