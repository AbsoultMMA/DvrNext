using System.Globalization;
using Avalonia;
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
    private static readonly IBrush NameBackground = new SolidColorBrush(Color.Parse("#e1e4e6"));
    private static readonly IBrush NameSelectedBackground = new SolidColorBrush(Color.Parse("#d9eadd"));
    private static readonly IBrush NameForeground = new SolidColorBrush(Color.Parse("#34454e"));
    private static readonly IBrush TrackBackground = new SolidColorBrush(Color.Parse("#37424e"));
    private static readonly IBrush TickBrush = new SolidColorBrush(Color.Parse("#69737f"));
    private static readonly IBrush CursorBrush = Brushes.White;
    private static readonly IBrush NormalBrush = new SolidColorBrush(Color.Parse("#0dbd45"));
    private static readonly IBrush AlarmBrush = new SolidColorBrush(Color.Parse("#db3c45"));
    private static readonly IBrush MotionBrush = new SolidColorBrush(Color.Parse("#edbf2f"));
    private static readonly Typeface Typeface = new("Segoe UI");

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
        for (var slot = 0; slot < names.Count; slot++)
        {
            var y = slot * RowHeight;
            context.FillRectangle(slot == SelectedSlot ? NameSelectedBackground : NameBackground, new Rect(0, y, NameWidth, RowHeight - 1));
            var text = new FormattedText(names[slot], CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, 12, NameForeground)
            {
                MaxTextWidth = NameWidth - 10,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            context.DrawText(text, new Point(5, y + (RowHeight - 1 - text.Height) / 2));
            var track = new Rect(TrackLeft, y, trackWidth, RowHeight - 1);
            context.FillRectangle(TrackBackground, track);
            for (var hour = 0; hour <= 24; hour++)
            {
                var x = TrackLeft + hour * trackWidth / 24.0;
                if (x >= TrackLeft + trackWidth - 0.01) x = TrackLeft + trackWidth - 1;
                context.FillRectangle(TickBrush, new Rect(x, y, 1, RowHeight - 1));
            }
            if (Segments is { } segments)
            {
                foreach (var segment in segments)
                {
                    if (segment.Slot != slot) continue;
                    var start = Math.Clamp(segment.Start, 0, 1);
                    var end = Math.Clamp(segment.End, 0, 1);
                    if (end <= start) continue;
                    var brush = segment.Kind switch { 2 => MotionBrush, 1 => AlarmBrush, _ => NormalBrush };
                    context.FillRectangle(brush, new Rect(TrackLeft + start * trackWidth, y + 1, (end - start) * trackWidth, RowHeight - 3));
                }
            }
            var cursorX = TrackLeft + Math.Clamp(Playhead, 0, 1) * trackWidth;
            context.FillRectangle(CursorBrush, new Rect(Math.Min(cursorX, width - 2), y, 2, RowHeight - 1));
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
