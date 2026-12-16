using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyRemote.Desktop.Dialogs;

public enum DialogKind
{
    Info,
    Success,
    Question,
    Warning,
    Error,
    Security
}

/// <summary>A button on a <see cref="MrDialog"/>. The result of Show() is the button's Id.</summary>
public sealed record DialogButton(string Id, string Text, bool IsPrimary = false, bool IsDanger = false, bool IsCancel = false,
    bool NeedsClick = false);

/// <summary>
/// MyRemote's themed dialog. Replaces Windows message boxes everywhere. Thread-safe: call from any thread.
/// </summary>
public partial class MrDialog : Window
{
    private string _result = string.Empty;

    private MrDialog()
    {
        InitializeComponent();
    }

    public static readonly DialogButton Ok = new("ok", "OK", IsPrimary: true, IsCancel: true);
    public static readonly DialogButton CloseButton = new("close", "Close", IsCancel: true);

    /// <summary>Shows the dialog modally and returns the Id of the clicked button ("" when closed with Esc).</summary>
    public static string Show(string title, string message, DialogKind kind = DialogKind.Info, string? detail = null,
        bool topmost = false, Window? owner = null, params DialogButton[] buttons)
    {
        var app = Application.Current;
        if (app is null) return string.Empty;
        if (!app.Dispatcher.CheckAccess())
        {
            return app.Dispatcher.Invoke(() => Show(title, message, kind, detail, topmost, owner, buttons));
        }

        var dlg = new MrDialog { Topmost = topmost };
        // Never parent to a transient window (Connecting…, another message): if it closes, this modal dialog
        // would vanish while still blocking the app.
        var resolvedOwner = owner is { IsVisible: true } and not ConnectingDialog and not MrDialog
            ? owner
            : app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not MrDialog and not ConnectingDialog)
              ?? (app.MainWindow is { IsVisible: true } main && main.WindowState != WindowState.Minimized ? main : null);
        if (resolvedOwner is not null && !ReferenceEquals(resolvedOwner, dlg))
        {
            dlg.Owner = resolvedOwner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dlg.Configure(title, message, kind, detail, buttons.Length == 0 ? [Ok] : buttons);
        dlg.ContentRendered += (_, _) => dlg.Activate();
        dlg.ShowDialog();
        return dlg._result;
    }

    public static void Info(string title, string message, Window? owner = null) =>
        Show(title, message, DialogKind.Info, owner: owner);

    public static void Error(string title, string message, string? detail = null, Window? owner = null) =>
        Show(title, message, DialogKind.Error, detail, owner: owner);

    public static bool Confirm(string title, string message, string yes = "Yes", string no = "No",
        DialogKind kind = DialogKind.Question, bool topmost = false, Window? owner = null) =>
        Show(title, message, kind, null, topmost, owner,
            new DialogButton("no", no, IsCancel: true), new DialogButton("yes", yes, IsPrimary: true)) == "yes";

    private void Configure(string title, string message, DialogKind kind, string? detail, DialogButton[] buttons)
    {
        Title = $"MyRemote — {title}";
        TitleText.Text = title;
        MessageText.Text = message;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            DetailText.Text = detail;
            DetailText.Visibility = Visibility.Visible;
        }

        (string glyph, string brushKey) = kind switch
        {
            DialogKind.Success => ("", "AccentSuccessBrush"),
            DialogKind.Question => ("", "AccentPrimaryBrush"),
            DialogKind.Warning => ("", "AccentWarningBrush"),
            DialogKind.Error => ("", "AccentDangerBrush"),
            DialogKind.Security => ("", "AccentWarningBrush"),
            _ => ("", "AccentPrimaryBrush")
        };
        IconGlyph.Text = glyph;
        IconCircle.Background = (System.Windows.Media.Brush)FindResource(brushKey);

        foreach (var b in buttons)
        {
            var styleKey = b.IsDanger ? "DangerButtonStyle" : b.IsPrimary ? "PrimaryButtonStyle" : "SecondaryButtonStyle";
            var button = new Button
            {
                Content = b.Text,
                Style = (Style)FindResource(styleKey),
                MinWidth = 96,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = b.IsPrimary && !b.NeedsClick, // NeedsClick: Enter, typed into another window a moment ago, must not answer
                IsCancel = b.IsCancel
            };
            button.Click += (_, _) =>
            {
                _result = b.Id;
                DialogResult = true;
            };
            ButtonRow.Children.Add(button);
        }

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && buttons.Any(x => x.IsCancel))
            {
                _result = buttons.First(x => x.IsCancel).Id;
                DialogResult = false;
            }
        };
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
