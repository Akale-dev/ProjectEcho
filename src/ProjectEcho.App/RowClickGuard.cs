using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProjectEcho.App;

/// <summary>
/// Makes a click on a list row act on that row, then shows the whole row.
/// A press focuses the row, and WPF would scroll a partly hidden row into view at once; under a pointer that has not
/// moved, the release then landed on a different row (a long subtitle at the bottom edge used to play the one below
/// it). The guard skips the scroll that only the press would cause and remembers the pressed row for the release.
/// After the click has acted, <see cref="Reveal"/> scrolls just far enough to show the row's end, or brings the start
/// of a row taller than the list to the top. A second click of a double click lands where that scroll moved the
/// list, so it still means the same row. Keyboard focus scrolls rows into view as before.
/// Wire the four item events of the list's ItemContainerStyle to the methods of one instance.
/// </summary>
internal sealed class RowClickGuard
{
    private readonly ListBox list;
    private object? pressedItem;
    private ListBoxItem? pressingRow;
    private Point pressedAt;
    private (object Item, long Ticks, Point At)? lastClick;
    // Slid: the row that the reveal's scroll moved under the pointer of the click it followed, if it moved one there.
    private (object Item, long Until, double Offset, object? Slid)? revealed;
    private ListBoxItem? watchedRow;

    public RowClickGuard(ListBox list) => this.list = list;

    // Only the synthetic WPF harness sets this: its mouse events carry the real cursor position, so it says where the
    // pointer is, relative to the list, instead.
    internal static Func<ListBox, Point>? PointerForSmoke;
    private Point PointerOn(MouseEventArgs e) => PointerForSmoke?.Invoke(list) ?? e.GetPosition(list);

    /// <summary>PreviewMouseLeftButtonDown of a row.</summary>
    public void Pressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem row) return;
        Point at = PointerOn(e);
        // Only a row that the previous click's own scroll slid under the pointer is redirected; a quick click on a
        // neighbouring row that was already in place acts on that row.
        if (lastClick is { } last && Environment.TickCount64 - last.Ticks <= GetDoubleClickTime() &&
            Near(at, last.At) && list.Items.Contains(last.Item) &&
            revealed is { Slid: { } slid } shown && ReferenceEquals(row.DataContext, slid) && ReferenceEquals(shown.Item, last.Item) &&
            FindScroller()?.VerticalOffset == shown.Offset)
        {
            // The row under the pointer arrived there by the reveal of the previous click: keep acting on that row,
            // without letting the press select the row that slid under the pointer.
            pressedItem = last.Item; pressingRow = null; pressedAt = at;
            e.Handled = true;
            return;
        }
        pressingRow = row;
        pressedItem = row.DataContext;
        pressedAt = at;
    }

    /// <summary>MouseLeftButtonDown of a row with handled events too: it runs after the row's own focus and selection.</summary>
    public void PressHandled(object sender, MouseButtonEventArgs e) => pressingRow = null;

    /// <summary>RequestBringIntoView of a row.</summary>
    public void BringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (pressingRow is not null && ReferenceEquals(e.TargetObject, sender)) e.Handled = true;
    }

    /// <summary>The item a release on <paramref name="sender"/> acts on: the pressed one unless the pointer travelled.</summary>
    public object? Released(object sender, MouseButtonEventArgs e)
    {
        object? target = (sender as FrameworkElement)?.DataContext;
        Point at = PointerOn(e);
        if (pressedItem is not null && !ReferenceEquals(pressedItem, target) && Near(at, pressedAt) && list.Items.Contains(pressedItem))
            target = pressedItem;
        pressedItem = null; pressingRow = null;
        lastClick = target is null ? null : (target, Environment.TickCount64, at);
        return target;
    }

    /// <summary>
    /// Scrolls the least needed to show the whole row: down until its end shows, or up until its start shows.
    /// A row taller than the list is shown from its start, at the top.
    /// </summary>
    public void Reveal(object item) => Reveal(item, null);

    // <paramref name="slidBefore"/>: when the row is shown again because it grew, what its first reveal slid under the pointer.
    private void Reveal(object item, object? slidBefore)
    {
        revealed = null;
        if (FindScroller() is not { } scroller) return;
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem row || !row.IsVisible) return;
        int index = list.Items.IndexOf(item);
        double viewport = scroller.ActualHeight, offsetBefore = scroller.VerticalOffset;
        Rect bounds = row.TransformToAncestor(scroller).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight));
        bool byRows = scroller.CanContentScroll && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item;
        if (bounds.Height > viewport || bounds.Top < 0)
            scroller.ScrollToVerticalOffset(byRows ? index : scroller.VerticalOffset + bounds.Top);
        else if (bounds.Bottom > viewport)
        {
            double needed = bounds.Bottom - viewport;
            if (!byRows) scroller.ScrollToVerticalOffset(scroller.VerticalOffset + needed);
            else
            {
                // Rows scroll whole: take away the fewest rows from the top that make room for the end.
                int first = (int)Math.Floor(scroller.VerticalOffset), target = index;
                double firstTop = RowTop(first, scroller) ?? 0;
                for (int candidate = first + 1; candidate < index; candidate++)
                    if (RowTop(candidate, scroller) is { } top && top - firstTop >= needed) { target = candidate; break; }
                scroller.ScrollToVerticalOffset(target);
            }
        }
        list.UpdateLayout();
        object? slid = slidBefore;
        if (scroller.VerticalOffset != offsetBefore && lastClick is { } click && ReferenceEquals(click.Item, item) &&
            RowAt(click.At)?.DataContext is { } under && !ReferenceEquals(under, item))
            slid = under;
        // Watch the row for a short while: if it grows (bold text when it starts playing), it is shown again.
        // SizeChanged does not bubble, so the row itself is watched.
        revealed = (item, Environment.TickCount64 + 2000, scroller.VerticalOffset, slid);
        if (!ReferenceEquals(watchedRow, row))
        {
            if (watchedRow is not null) watchedRow.SizeChanged -= RowSizeChanged;
            (watchedRow = row).SizeChanged += RowSizeChanged;
        }
    }

    private void RowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || sender is not ListBoxItem row) return;
        // A recycled row now shows another item, the time is up, or the user scrolled since: stop watching.
        if (revealed is not { } shown || !ReferenceEquals(row.DataContext, shown.Item) || Environment.TickCount64 > shown.Until ||
            FindScroller() is not { } scroller || scroller.VerticalOffset != shown.Offset)
        {
            row.SizeChanged -= RowSizeChanged;
            if (ReferenceEquals(watchedRow, row)) watchedRow = null;
            if (revealed is { } stale && (!ReferenceEquals(row.DataContext, stale.Item) || Environment.TickCount64 > stale.Until)) revealed = null;
            return;
        }
        list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (revealed is { } still && ReferenceEquals(still.Item, shown.Item)) Reveal(shown.Item, still.Slid);
        });
    }

    private ListBoxItem? RowAt(Point point)
    {
        for (var hit = list.InputHitTest(point) as DependencyObject; hit is not null;
             hit = hit is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit))
            if (hit is ListBoxItem row) return row;
        return null;
    }

    private double? RowTop(int index, ScrollViewer scroller) =>
        list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem row && row.IsVisible
            ? row.TransformToAncestor(scroller).Transform(new Point()).Y : null;

    private ScrollViewer? FindScroller()
    {
        for (var pending = new Queue<DependencyObject>([list]); pending.Count > 0;)
        {
            var current = pending.Dequeue();
            if (current is ScrollViewer scroller) return scroller;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) pending.Enqueue(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static bool Near(Point a, Point b) => (a - b).Length <= Math.Max(SystemParameters.MinimumVerticalDragDistance, 4);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
}
