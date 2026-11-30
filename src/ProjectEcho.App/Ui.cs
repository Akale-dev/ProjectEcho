using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ProjectEcho.App;

/// <summary>Presentation-only helpers for the M3 visual layer. No recording, privacy or storage logic lives here.</summary>
public static class Ui
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(Ui), new FrameworkPropertyMetadata(new CornerRadius(7)));
    public static CornerRadius GetRadius(DependencyObject element) => (CornerRadius)element.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject element, CornerRadius value) => element.SetValue(RadiusProperty, value);

    /// <summary>Visual state name consumed by style triggers, for example the toolbar recording capsule.</summary>
    public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));
    public static string GetState(DependencyObject element) => (string)element.GetValue(StateProperty);
    public static void SetState(DependencyObject element, string value) => element.SetValue(StateProperty, value);

    /// <summary>
    /// A segmented control always has one segment chosen. A plain single-selection list lets Ctrl+click or
    /// Ctrl+Space clear the chosen item; with this set the choice comes straight back.
    /// </summary>
    public static readonly DependencyProperty KeepSelectionProperty = DependencyProperty.RegisterAttached(
        "KeepSelection", typeof(bool), typeof(Ui), new PropertyMetadata(false, (target, change) =>
        {
            if (target is not Selector selector) return;
            selector.SelectionChanged -= RestoreSelection;
            if ((bool)change.NewValue) selector.SelectionChanged += RestoreSelection;
        }));
    public static bool GetKeepSelection(DependencyObject element) => (bool)element.GetValue(KeepSelectionProperty);
    public static void SetKeepSelection(DependencyObject element, bool value) => element.SetValue(KeepSelectionProperty, value);

    private static void RestoreSelection(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (sender is Selector { SelectedIndex: < 0 } selector && ReferenceEquals(e.OriginalSource, selector) &&
            e.RemovedItems.Count > 0 && selector.Items.Contains(e.RemovedItems[0]))
            selector.SelectedItem = e.RemovedItems[0];
    }

    /// <summary>Content drawn under the items of a pop-up button's menu, such as an "add" action.</summary>
    public static readonly DependencyProperty PopupFooterProperty = DependencyProperty.RegisterAttached(
        "PopupFooter", typeof(object), typeof(Ui), new FrameworkPropertyMetadata(null));
    public static object? GetPopupFooter(DependencyObject element) => element.GetValue(PopupFooterProperty);
    public static void SetPopupFooter(DependencyObject element, object? value) => element.SetValue(PopupFooterProperty, value);

    /// <summary>
    /// A pop-up menu row that shows its delete button. The button's Tag is <see cref="DeleteItemTag"/> and its
    /// DataContext is the row's item; its Click bubbles to the pop-up button, which handles it.
    /// </summary>
    public static readonly DependencyProperty DeletableProperty = DependencyProperty.RegisterAttached(
        "Deletable", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false));
    public static bool GetDeletable(DependencyObject element) => (bool)element.GetValue(DeletableProperty);
    public static void SetDeletable(DependencyObject element, bool value) => element.SetValue(DeletableProperty, value);
    public const string DeleteItemTag = "delete-item";

    /// <summary>The Delete key on the highlighted row of the open pop-up does what that row's delete button does.</summary>
    public static void DeleteRowsWithKeyboard(System.Windows.Controls.ComboBox box)
    {
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Delete || !box.IsDropDownOpen ||
                e.OriginalSource is not System.Windows.Controls.ComboBoxItem row || !GetDeletable(row)) return;
            if (row.Template?.FindName("DeleteItemButton", row) is not System.Windows.Controls.Button button || !button.IsEnabled) return;
            e.Handled = true;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        };
    }

    /// <summary>
    /// True while the window is being driven from the keyboard. Templates show their focus ring only then,
    /// so a mouse click leaves no ring behind on the control that was clicked.
    /// </summary>
    public static readonly DependencyProperty KeyboardModeProperty = DependencyProperty.RegisterAttached(
        "KeyboardMode", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetKeyboardMode(DependencyObject element) => (bool)element.GetValue(KeyboardModeProperty);
    public static void SetKeyboardMode(DependencyObject element, bool value) => element.SetValue(KeyboardModeProperty, value);

    public static void TrackKeyboardMode(Window window)
    {
        window.PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            if (key is System.Windows.Input.Key.Tab or System.Windows.Input.Key.Left or System.Windows.Input.Key.Right or
                System.Windows.Input.Key.Up or System.Windows.Input.Key.Down or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt)
                SetKeyboardMode(window, true);
        };
        window.PreviewMouseDown += (_, _) => SetKeyboardMode(window, false);
    }

    /// <summary>Gives a secondary window the owner's current theme brushes and font, which live in the owner's resources.</summary>
    public static void AdoptTheme(Window dialog, Window? owner)
    {
        if (owner is not null)
        {
            if (owner.IsLoaded) dialog.Owner = owner;
            dialog.Resources.MergedDictionaries.Add(owner.Resources);
        }
        dialog.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "AppFontFamily");
        dialog.FontSize = 13;
        TrackKeyboardMode(dialog);
    }
}

/// <summary>
/// Segmented level meter with a peak-hold marker. Display only: the value is the already
/// smoothed 0..1 dB-scaled level; original peaks, counters and clocks are never touched.
/// </summary>
public sealed class PeakMeter : RangeBase
{
    private const double SegmentGap = 2, HoldSeconds = .9, FallPerSecond = .35, HotAbove = .7, ZoneWidth = .2;
    private double peak;
    private long peakHeldUntilTicks, lastTicks;
    private bool rendering;

    static PeakMeter()
    {
        MaximumProperty.OverrideMetadata(typeof(PeakMeter), new FrameworkPropertyMetadata(1d));
        FocusableProperty.OverrideMetadata(typeof(PeakMeter), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(PeakMeter), new FrameworkPropertyMetadata(false));
        HeightProperty.OverrideMetadata(typeof(PeakMeter), new FrameworkPropertyMetadata(12d));
    }

    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush));
    public static readonly DependencyProperty NormalBrushProperty = Register(nameof(NormalBrush));
    public static readonly DependencyProperty HotBrushProperty = Register(nameof(HotBrush));
    public static readonly DependencyProperty ClipBrushProperty = Register(nameof(ClipBrush));
    public static readonly DependencyProperty PeakBrushProperty = Register(nameof(PeakBrush));
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? NormalBrush { get => (Brush?)GetValue(NormalBrushProperty); set => SetValue(NormalBrushProperty, value); }
    public Brush? HotBrush { get => (Brush?)GetValue(HotBrushProperty); set => SetValue(HotBrushProperty, value); }
    public Brush? ClipBrush { get => (Brush?)GetValue(ClipBrushProperty); set => SetValue(ClipBrushProperty, value); }
    public Brush? PeakBrush { get => (Brush?)GetValue(PeakBrushProperty); set => SetValue(PeakBrushProperty, value); }

    /// <summary>Current held peak on the same 0..1 scale as <see cref="RangeBase.Value"/>.</summary>
    public double HeldPeak => peak;

    private static DependencyProperty Register(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(PeakMeter),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        Advance();
        InvalidateVisual();
    }

    private double Ratio => Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;

    private void Advance()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = lastTicks == 0 ? 0 : Math.Min(.25, (now - lastTicks) / (double)Stopwatch.Frequency);
        lastTicks = now;
        double level = Ratio;
        if (level >= peak) { peak = level; peakHeldUntilTicks = now + (long)(HoldSeconds * Stopwatch.Frequency); }
        else if (now > peakHeldUntilTicks) peak = Math.Max(level, peak - elapsed * FallPerSecond);
        // The owner only pushes values while its page is visible; let the held marker finish falling on its own.
        bool falling = peak > level + .0005 && IsVisible;
        if (falling == rendering) return;
        rendering = falling;
        if (falling) CompositionTarget.Rendering += FallingFrame; else CompositionTarget.Rendering -= FallingFrame;
    }

    private void FallingFrame(object? sender, EventArgs e) { Advance(); InvalidateVisual(); }

    protected override void OnRender(DrawingContext drawing)
    {
        double width = ActualWidth, height = ActualHeight;
        // Taller meters get wider, softly rounded segments; the segments are stretched a fraction so the
        // last one ends exactly at the right edge, where the shared scale reads 0 dB.
        double nominal = height >= 16 ? 5 : 4, corner = height >= 16 ? 1.5 : 0;
        if (width < nominal || height <= 0) return;
        int count = Math.Max(1, (int)Math.Floor((width + SegmentGap) / (nominal + SegmentGap)));
        double pitch = (width + SegmentGap) / count, segmentWidth = pitch - SegmentGap;
        int lit = (int)Math.Round(Ratio * count);
        var guidelines = new GuidelineSet();
        guidelines.GuidelinesY.Add(0); guidelines.GuidelinesY.Add(height);
        drawing.PushGuidelineSet(guidelines);
        for (int index = 0; index < count; index++)
        {
            // The value is (dB + 60) / 60: the caution zone starts at -18 dB and the top zone at -6 dB.
            double position = (index + 1d) / count;
            Brush? brush = index >= lit ? TrackBrush : position > HotAbove + ZoneWidth ? ClipBrush : position > HotAbove ? HotBrush : NormalBrush;
            if (brush is not null) drawing.DrawRoundedRectangle(brush, null, new Rect(index * pitch, 0, segmentWidth, height), corner, corner);
        }
        if (peak > .004 && PeakBrush is { } marker)
        {
            int segment = Math.Clamp((int)Math.Ceiling(peak * count) - 1, 0, count - 1);
            drawing.DrawRoundedRectangle(marker, null, new Rect(segment * pitch + segmentWidth - 3, -1, 3, height + 2), corner, corner);
        }
        drawing.Pop();
    }
}
