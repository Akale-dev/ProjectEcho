using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace ProjectEcho.App;

/// <summary>
/// Alert drawn in the app's own style in place of the system message box: brand mark, one bold statement,
/// optional detail and one or two buttons. Presentation only; callers keep their own decisions and defaults.
/// </summary>
internal sealed class AppDialog : Window
{
    private bool confirmed;
    private TextBox? input;
    private TextBlock? inputError;
    private Func<string, string?>? validate;

    private AppDialog(Window? owner, string heading, string? detail, string confirmText, string? cancelText, bool destructive, bool confirmIsDefault,
        (string Label, string Text, Func<string, string?> Validate)? prompt = null)
    {
        Title = heading; AutomationProperties.SetName(this, heading);
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; ShowActivated = true;
        Width = 372; SizeToContent = SizeToContent.Height; UseLayoutRounding = true;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Ui.AdoptTheme(this, owner);
        SetResourceReference(ForegroundProperty, "TextBrush");

        var mark = new Image { Width = 46, Height = 46, HorizontalAlignment = HorizontalAlignment.Center };
        mark.SetResourceReference(Image.SourceProperty, "BrandLogoImage");
        var headingText = new TextBlock
        {
            Text = heading, FontSize = 14.5, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 84, Margin = new Thickness(0, 14, 0, 0)
        };
        var body = new StackPanel();
        body.Children.Add(mark); body.Children.Add(headingText);
        if (!string.IsNullOrWhiteSpace(detail))
        {
            var detailText = new TextBlock
            {
                Text = detail, FontSize = 12.5, LineHeight = 19, TextWrapping = TextWrapping.Wrap,
                TextAlignment = detail.Contains('\n') || detail.Length > 90 ? TextAlignment.Left : TextAlignment.Center
            };
            detailText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            body.Children.Add(new ScrollViewer
            {
                Content = detailText, MaxHeight = 228, Margin = new Thickness(0, 7, 0, 0), Focusable = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
        }

        if (prompt is { } field)
        {
            // A name field: the typed text is checked when confirming; a problem shows under the field and the sheet stays.
            var label = new TextBlock { Text = field.Label, FontSize = 12, Margin = new Thickness(0, 14, 0, 5) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            input = new TextBox { Text = field.Text, MaxLength = 200 };
            AutomationProperties.SetName(input, field.Label);
            inputError = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
            inputError.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
            input.TextChanged += (_, _) => inputError.Visibility = Visibility.Collapsed;
            validate = field.Validate;
            body.Children.Add(label); body.Children.Add(input); body.Children.Add(inputError);
        }

        // Enter goes to the safe choice: never to a destructive confirmation, and only to the confirming
        // button when the caller says so.
        var confirm = ActionButton(confirmText);
        confirm.Click += (_, _) => { if (TryAcceptInput()) { confirmed = true; Close(); } };
        var actions = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        Button initial = confirm;
        if (cancelText is null)
        {
            confirm.IsDefault = confirm.IsCancel = true; Emphasize(confirm);
            actions.Children.Add(confirm);
        }
        else
        {
            var cancel = ActionButton(cancelText);
            cancel.IsCancel = true;
            cancel.Click += (_, _) => Close();
            if (destructive) confirm.SetResourceReference(ForegroundProperty, "DangerTextBrush");
            if (destructive || !confirmIsDefault) { cancel.IsDefault = true; Emphasize(cancel); initial = cancel; }
            else { confirm.IsDefault = true; Emphasize(confirm); }
            actions.ColumnDefinitions.Add(new()); actions.ColumnDefinitions.Add(new() { Width = new GridLength(10) }); actions.ColumnDefinitions.Add(new());
            Grid.SetColumn(confirm, 2);
            actions.Children.Add(cancel); actions.Children.Add(confirm);
        }
        body.Children.Add(actions);

        var card = new Border
        {
            Child = body, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(22, 22, 22, 18),
            Margin = new Thickness(26, 18, 26, 34), SnapsToDevicePixels = true,
            Effect = new DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = 0.26, Color = Colors.Black }
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var root = new Grid();
        root.Children.Add(card);
        Content = root;
        Loaded += (_, _) =>
        {
            if (input is { } box) { box.Focus(); box.SelectAll(); }
            else initial.Focus();
        };
    }

    /// <summary>The trimmed text of a name field, or null while the field is missing or its check fails.</summary>
    private bool TryAcceptInput()
    {
        if (input is null || validate is null) return true;
        string? problem = validate(input.Text.Trim());
        if (problem is null) return true;
        inputError!.Text = problem; inputError.Visibility = Visibility.Visible;
        input.Focus(); input.SelectAll();
        return false;
    }

    /// <summary>
    /// Name sheet: one text field under the statement. Returns the trimmed text once <paramref name="validate"/> accepts it
    /// (it returns null for a good name, otherwise the message to show), or null when cancelled.
    /// </summary>
    public static string? Prompt(Window? owner, string heading, string label, string text, string confirmText, string cancelText,
        Func<string, string?> validate)
    {
        var dialog = new AppDialog(owner, heading, null, confirmText, cancelText, false, true, (label, text, validate));
        dialog.ShowDialog();
        return dialog.confirmed ? dialog.input!.Text.Trim() : null;
    }

    private static Button ActionButton(string text) => new()
    {
        Content = text, MinHeight = 32, Margin = new Thickness(0), Padding = new Thickness(10, 0, 10, 0),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static void Emphasize(Button button)
    {
        button.SetResourceReference(BackgroundProperty, "AccentBrush"); button.SetResourceReference(ForegroundProperty, "AccentTextBrush");
        button.BorderThickness = new Thickness(0); button.FontWeight = FontWeights.SemiBold;
    }

    /// <summary>Two-button question. Returns true only when the confirming button was chosen.</summary>
    public static bool Confirm(Window? owner, string heading, string? detail, string confirmText, string cancelText,
        bool destructive = false, bool confirmIsDefault = true)
    {
        var dialog = new AppDialog(owner, heading, detail, confirmText, cancelText, destructive, confirmIsDefault);
        dialog.ShowDialog();
        return dialog.confirmed;
    }

    /// <summary>One-button notice. A short single-line message is the statement itself; longer text goes under <paramref name="heading"/>.</summary>
    public static void Inform(Window? owner, string heading, string message)
    {
        bool brief = !message.Contains('\n') && message.Length <= 44;
        new AppDialog(owner, brief ? message : heading, brief ? null : message, UiText.T("好"), null, false, true).ShowDialog();
    }

    /// <summary>Unshown instance for design screenshots only.</summary>
    internal static Window Preview(Window owner, string heading, string? detail, string confirmText, string? cancelText, bool destructive,
        bool confirmIsDefault = true) => new AppDialog(owner, heading, detail, confirmText, cancelText, destructive, confirmIsDefault);

    /// <summary>Unshown name sheet for design screenshots and the WPF checks; <paramref name="problem"/> is shown as if entered.</summary>
    internal static Window PreviewPrompt(Window owner, string heading, string label, string text, string confirmText, string cancelText,
        string? problem = null)
    {
        var dialog = new AppDialog(owner, heading, null, confirmText, cancelText, false, true, (label, text, _ => problem));
        if (problem is not null) dialog.Loaded += (_, _) => dialog.TryAcceptInput();
        return dialog;
    }
}
