using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ProjectEcho.App;

public partial class TranscriptionView : UserControl
{
    private readonly RowClickGuard segmentClicks;

    // The subtitle list fills its grid cell beside the editor, so virtualization stays effective
    // without the explicit height the former stacked layout had to compute.
    public TranscriptionView()
    {
        InitializeComponent();
        segmentClicks = new(SegmentsBox);
        // The delete button of a subtitle row lives in the pop-up; its Click bubbles here.
        RevisionBox.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not Button { Tag: Ui.DeleteItemTag } button) return;
            e.Handled = true;
            RevisionBox.IsDropDownOpen = false;
            if (button.DataContext is { } item) RevisionDeleteRequested?.Invoke(this, item);
        }));
        Ui.DeleteRowsWithKeyboard(RevisionBox);
    }

    internal event EventHandler? SegmentInvoked;
    internal event EventHandler? CopySegmentRequested;
    /// <summary>The user asked to delete the subtitle version passed as the argument (a row of <see cref="RevisionBox"/>).</summary>
    internal event EventHandler<object>? RevisionDeleteRequested;

    private void Segment_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => segmentClicks.Pressed(sender, e);
    private void Segment_MouseLeftButtonDownHandled(object sender, MouseButtonEventArgs e) => segmentClicks.PressHandled(sender, e);
    private void Segment_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e) => segmentClicks.BringIntoView(sender, e);

    private void Segment_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem item || !item.IsEnabled) return;
        // Invoke on every click, including an already-selected row. SelectionChanged
        // is intentionally only for editing; loading/searching must not autoplay.
        object? target = segmentClicks.Released(sender, e);
        SegmentsBox.SelectedItem = target;
        SegmentInvoked?.Invoke(this, EventArgs.Empty);
        // Only now, with the click done, show the whole subtitle (its start at the top if it is taller than the list).
        if (target is not null) segmentClicks.Reveal(target);
        e.Handled = true;
    }

    private void Segments_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && SegmentsBox.SelectedItem is not null)
        { CopySegmentRequested?.Invoke(this, EventArgs.Empty); e.Handled = true; return; }
        if (e.Key != Key.Enter || SegmentsBox.SelectedItem is null) return;
        SegmentInvoked?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }
}
