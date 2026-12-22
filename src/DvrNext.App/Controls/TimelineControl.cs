using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Controls;

/// <summary>Linha do tempo desenhada (horas, segmentos coloridos e cursor), com busca por clique.</summary>
public sealed class TimelineControl : Control
{
    private const double NameWidth = 110;
    private const double TrackLeft = 118;
    private const double RowHeight = 28;
    private static readonly Typeface Typeface = new(FontFamily.Default);

    public TimelineControl()
    {
        Focusable = true;
        AutomationProperties.SetName(this, "Linha do tempo de gravações");
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, out var value) && value is IBrush brush ? brush : new SolidColorBrush(fallback);

    public static readonly StyledProperty<IReadOnlyList<TimelineSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<TimelineSegment>?>(nameof(Segments));
    public static readonly StyledProperty<IReadOnlyList<string>?> ChannelNamesProperty =
        AvaloniaProperty.Register<TimelineControl, IReadOnlyList<string>?>(nameof(ChannelNames));
    public static readonly StyledProperty<double> PlayheadProperty =
        AvaloniaProperty.Register<TimelineControl, double>(nameof(Playhead));
    public static readonly StyledProperty<int> SelectedSlotProperty =
        AvaloniaProperty.Register<TimelineControl, int>(nameof(SelectedSlot));
    public static readonly StyledProperty<bool> IsReadyProperty =
        AvaloniaProperty.Register<TimelineControl, bool>(nameof(IsReady));

    public IReadOnlyList<TimelineSegment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public IReadOnlyList<string>? ChannelNames { get => GetValue(ChannelNamesProperty); set => SetValue(ChannelNamesProperty, value); }
    public double Playhead { get => GetValue(PlayheadProperty); set => SetValue(PlayheadProperty, value); }
    public int SelectedSlot { get => GetValue(SelectedSlotProperty); set => SetValue(SelectedSlotProperty, value); }
    public bool IsReady { get => GetValue(IsReadyProperty); set => SetValue(IsReadyProperty, value); }

    public event Action<double>? SeekRequested;
    public event Action<int>? SlotSelected;

    static TimelineControl()
    {
        AffectsRender<TimelineControl>(SegmentsProperty, ChannelNamesProperty, PlayheadProperty, SelectedSlotProperty, IsReadyProperty);
        AffectsMeasure<TimelineControl>(ChannelNamesProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var rows = ChannelNames?.Count ?? 0;
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, rows * RowHeight);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var names = ChannelNames;
        if (names is null || names.Count == 0) return;
        var width = Bounds.Width;
        if (width <= TrackLeft + 20) return;
        var trackWidth = width - TrackLeft;
        var nameBackground = ResolveBrush("DvrTimelineNameBackgroundBrush", Color.Parse("#F3F4F6"));
        var nameSelectedBackground = ResolveBrush("DvrTimelineNameSelectedBrush", Color.Parse("#E6F4EA"));
        var nameForeground = ResolveBrush("DvrTimelineNameForegroundBrush", Color.Parse("#1F2328"));
        var trackBackground = ResolveBrush("DvrTimelineTrackBrush", Color.Parse("#1F2937"));
        var tickBrush = ResolveBrush("DvrTimelineTickBrush", Color.Parse("#4B5563"));
        var cursorBrush = ResolveBrush("DvrTimelineCursorBrush", Colors.White);
        var normalBrush = ResolveBrush("DvrTimelineNormalBrush", Color.Parse("#0E9F4D"));
        var alarmBrush = ResolveBrush("DvrTimelineAlarmBrush", Color.Parse("#E5484D"));
        var motionBrush = ResolveBrush("DvrTimelineMotionBrush", Color.Parse("#EAB308"));
        for (var slot = 0; slot < names.Count; slot++)
        {
            var y = slot * RowHeight;
            context.FillRectangle(slot == SelectedSlot ? nameSelectedBackground : nameBackground, new Rect(0, y, NameWidth, RowHeight - 1));
            var text = new FormattedText(names[slot], CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, 12, nameForeground)
            {
                MaxTextWidth = NameWidth - 10,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            context.DrawText(text, new Point(5, y + (RowHeight - 1 - text.Height) / 2));
            var track = new Rect(TrackLeft, y, trackWidth, RowHeight - 1);
            context.FillRectangle(trackBackground, track);
            for (var hour = 0; hour <= 24; hour++)
            {
                var x = TrackLeft + hour * trackWidth / 24.0;
                if (x >= TrackLeft + trackWidth - 0.01) x = TrackLeft + trackWidth - 1;
                context.FillRectangle(tickBrush, new Rect(x, y, 1, RowHeight - 1));
            }
            if (Segments is { } segments)
            {
                foreach (var segment in segments)
                {
                    if (segment.Slot != slot) continue;
                    var start = Math.Clamp(segment.Start, 0, 1);
                    var end = Math.Clamp(segment.End, 0, 1);
                    if (end <= start) continue;
                    var brush = segment.Kind switch { 2 => motionBrush, 1 => alarmBrush, _ => normalBrush };
                    context.FillRectangle(brush, new Rect(TrackLeft + start * trackWidth, y + 1, (end - start) * trackWidth, RowHeight - 3));
                }
            }
            var cursorX = TrackLeft + Math.Clamp(Playhead, 0, 1) * trackWidth;
            context.FillRectangle(cursorBrush, new Rect(Math.Min(cursorX, width - 2), y, 2, RowHeight - 1));
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsReady || ChannelNames is not { Count: > 0 }) return;
        switch (e.Key)
        {
            case Key.Left: SeekRequested?.Invoke(Math.Clamp(Playhead - 0.005, 0, 0.99999)); e.Handled = true; break;
            case Key.Right: SeekRequested?.Invoke(Math.Clamp(Playhead + 0.005, 0, 0.99999)); e.Handled = true; break;
            case Key.Up: SlotSelected?.Invoke(Math.Max(0, SelectedSlot - 1)); e.Handled = true; break;
            case Key.Down: SlotSelected?.Invoke(Math.Min(ChannelNames.Count - 1, SelectedSlot + 1)); e.Handled = true; break;
            case Key.Home: SeekRequested?.Invoke(0); e.Handled = true; break;
            case Key.End: SeekRequested?.Invoke(0.99999); e.Handled = true; break;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsReady || ChannelNames is not { Count: > 0 } names) return;
        var point = e.GetPosition(this);
        var slot = (int)(point.Y / RowHeight);
        if (slot < 0 || slot >= names.Count || point.X < TrackLeft || point.X > Bounds.Width) return;
        var fraction = Math.Clamp((point.X - TrackLeft) / (Bounds.Width - TrackLeft), 0, 0.99999);
        e.Handled = true;
        SlotSelected?.Invoke(slot);
        SeekRequested?.Invoke(fraction);
    }
}
