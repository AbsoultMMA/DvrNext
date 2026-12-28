using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Controls;

/// <summary>Linha do tempo desenhada (horas do período pesquisado, segmentos coloridos e cursor), com busca por clique.</summary>
public sealed class TimelineControl : Control
{
    private const double NameWidth = 110;
    private const double TrackLeft = 118;
    private const double RowHeight = 28;
    private const double HoursHeight = 20;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private double? _hoverX;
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

    public static readonly StyledProperty<int> StartSecondProperty =
        AvaloniaProperty.Register<TimelineControl, int>(nameof(StartSecond));
    public static readonly StyledProperty<int> EndSecondProperty =
        AvaloniaProperty.Register<TimelineControl, int>(nameof(EndSecond), 86400);

    /// <summary>Começo e fim do período pesquisado, em segundos do dia.</summary>
    public int StartSecond { get => GetValue(StartSecondProperty); set => SetValue(StartSecondProperty, value); }
    public int EndSecond { get => GetValue(EndSecondProperty); set => SetValue(EndSecondProperty, value); }
    public IReadOnlyList<TimelineSegment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public IReadOnlyList<string>? ChannelNames { get => GetValue(ChannelNamesProperty); set => SetValue(ChannelNamesProperty, value); }
    public double Playhead { get => GetValue(PlayheadProperty); set => SetValue(PlayheadProperty, value); }
    public int SelectedSlot { get => GetValue(SelectedSlotProperty); set => SetValue(SelectedSlotProperty, value); }
    public bool IsReady { get => GetValue(IsReadyProperty); set => SetValue(IsReadyProperty, value); }

    public event Action<double>? SeekRequested;
    public event Action<int>? SlotSelected;

    static TimelineControl()
    {
        AffectsRender<TimelineControl>(SegmentsProperty, ChannelNamesProperty, PlayheadProperty, SelectedSlotProperty, IsReadyProperty, StartSecondProperty, EndSecondProperty);
        AffectsMeasure<TimelineControl>(ChannelNamesProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var rows = ChannelNames?.Count ?? 0;
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, rows == 0 ? 0 : rows * RowHeight + HoursHeight);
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
        var hourBrush = ResolveBrush("DvrTextSecondaryBrush", Color.Parse("#59636E"));
        var marks = TimelineScale.Marks(StartSecond, EndSecond, trackWidth);
        double MarkX(int second) => TrackLeft + (second - StartSecond) * trackWidth / Math.Max(1, EndSecond - StartSecond);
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
            foreach (var mark in marks) context.FillRectangle(tickBrush, new Rect(Math.Min(MarkX(mark), width - 1), y, 1, RowHeight - 1));
            if (Segments is { } segments)
            {
                foreach (var segment in segments)
                {
                    if (segment.Slot != slot) continue;
                    var start = Math.Clamp(segment.Start, 0, 1);
                    var end = Math.Clamp(segment.End, 0, 1);
                    if (end <= start) continue;
                    var brush = segment.Kind switch { 2 => motionBrush, 1 => alarmBrush, _ => normalBrush };
                    context.FillRectangle(brush, new Rect(TrackLeft + start * trackWidth, y + 1, Math.Max(segment.Kind == 0 ? 0 : 2, (end - start) * trackWidth), RowHeight - 3));
                }
            }
            var cursorX = TrackLeft + Math.Clamp(Playhead, 0, 1) * trackWidth;
            context.FillRectangle(cursorBrush, new Rect(Math.Min(cursorX, width - 2), y, 2, RowHeight - 1));
        }
        var hoursTop = names.Count * RowHeight;
        foreach (var mark in marks)
        {
            var text = Text(TimelineScale.Label(mark), 11, hourBrush);
            context.DrawText(text, new Point(Math.Clamp(MarkX(mark) - text.Width / 2, TrackLeft, Math.Max(TrackLeft, width - text.Width)), hoursTop + (HoursHeight - text.Height) / 2));
        }
        if (IsReady && _hoverX is { } hover) DrawHover(context, hover, width, trackWidth, names.Count * RowHeight - 1);
    }

    private static FormattedText Text(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, size, brush);

    /// <summary>Hora embaixo do mouse, para saber onde o clique vai cair.</summary>
    private void DrawHover(DrawingContext context, double x, double width, double trackWidth, double height)
    {
        var text = Text(TimelineScale.Describe(Segments ?? [], StartSecond, EndSecond, (x - TrackLeft) / trackWidth), 12, Brushes.White);
        var boxWidth = text.Width + 16;
        var left = x + 8 + boxWidth <= width ? x + 8 : x - 8 - boxWidth;
        context.FillRectangle(Brushes.White, new Rect(x, 0, 1, height));
        context.FillRectangle(Brushes.Black, new Rect(left, (height - 20) / 2, boxWidth, 20), 4);
        context.DrawText(text, new Point(left + 8, (height - text.Height) / 2));
    }

    private bool IsOverTrack(Point point) =>
        IsReady && ChannelNames is { Count: > 0 } names && point.X >= TrackLeft && point.X <= Bounds.Width && point.Y >= 0 && point.Y < names.Count * RowHeight;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        SetHover(IsOverTrack(point) ? point.X : null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHover(null);
    }

    private void SetHover(double? x)
    {
        if (_hoverX == x) return;
        _hoverX = x;
        Cursor = x is null ? null : HandCursor;
        InvalidateVisual();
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
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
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
