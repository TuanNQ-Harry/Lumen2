using System.Windows;
using System.Windows.Media;
using Lumen2.Translation;

namespace Lumen2.App.Views;

/// <summary>Lightweight, non-interactive segmented readiness indicator for the seek timeline.</summary>
public sealed class DubReadinessTimelineBar : FrameworkElement
{
    private static SolidColorBrush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)!);
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush TrackBrush = Brush("#22FFFFFF");
    private static readonly SolidColorBrush BufferedBrush = Brush("#553B82F6");
    private static readonly SolidColorBrush ReadyBrush = Brush("#FF22C55E");
    private static readonly SolidColorBrush PlayedBrush = Brush("#AA22C55E");
    private static readonly SolidColorBrush PlayingBrush = Brush("#FF38BDF8");
    private static readonly SolidColorBrush SynthesizingBrush = Brush("#FFF59E0B");
    private static readonly SolidColorBrush FailedBrush = Brush("#FFEF4444");

    public DubReadinessTimelineBar()
    {
        IsHitTestVisible = false;
        Height = 4;
    }

    public static readonly DependencyProperty DurationSecondsProperty = DependencyProperty.Register(
        nameof(DurationSeconds), typeof(double), typeof(DubReadinessTimelineBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BufferedStartSecondsProperty = DependencyProperty.Register(
        nameof(BufferedStartSeconds), typeof(double), typeof(DubReadinessTimelineBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BufferedEndSecondsProperty = DependencyProperty.Register(
        nameof(BufferedEndSeconds), typeof(double), typeof(DubReadinessTimelineBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SpansProperty = DependencyProperty.Register(
        nameof(Spans), typeof(IReadOnlyList<CueReadinessSpan>), typeof(DubReadinessTimelineBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double DurationSeconds { get => (double)GetValue(DurationSecondsProperty); set => SetValue(DurationSecondsProperty, value); }
    public double BufferedStartSeconds { get => (double)GetValue(BufferedStartSecondsProperty); set => SetValue(BufferedStartSecondsProperty, value); }
    public double BufferedEndSeconds { get => (double)GetValue(BufferedEndSecondsProperty); set => SetValue(BufferedEndSecondsProperty, value); }
    public IReadOnlyList<CueReadinessSpan>? Spans { get => (IReadOnlyList<CueReadinessSpan>?)GetValue(SpansProperty); set => SetValue(SpansProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (DurationSeconds <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;

        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(0, 0, ActualWidth, ActualHeight), 2, 2);
        if (BufferedEndSeconds > BufferedStartSeconds)
        {
            double x0 = Math.Clamp(BufferedStartSeconds / DurationSeconds * ActualWidth, 0, ActualWidth);
            double x1 = Math.Clamp(BufferedEndSeconds / DurationSeconds * ActualWidth, 0, ActualWidth);
            if (x1 > x0) dc.DrawRoundedRectangle(BufferedBrush, null, new Rect(x0, 0, x1 - x0, ActualHeight), 2, 2);
        }

        if (Spans is not { Count: > 0 }) return;
        foreach (CueReadinessSpan span in Spans)
        {
            if (span.Status is CueDubStatus.Pending or CueDubStatus.Skipped) continue;
            double x0 = Math.Clamp(span.Start.TotalSeconds / DurationSeconds * ActualWidth, 0, ActualWidth);
            double x1 = Math.Clamp(span.End.TotalSeconds / DurationSeconds * ActualWidth, 0, ActualWidth);
            if (x1 <= x0) continue;
            dc.DrawRoundedRectangle(GetBrush(span.Status), null, new Rect(x0, 0, Math.Max(2.0, x1 - x0), ActualHeight), 2, 2);
        }
    }

    private static SolidColorBrush GetBrush(CueDubStatus status) => status switch
    {
        CueDubStatus.Ready => ReadyBrush,
        CueDubStatus.Played => PlayedBrush,
        CueDubStatus.Playing => PlayingBrush,
        CueDubStatus.Synthesizing => SynthesizingBrush,
        CueDubStatus.Failed => FailedBrush,
        _ => TrackBrush,
    };
}
