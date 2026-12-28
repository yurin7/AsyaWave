using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace AsyaWave.Desktop.Controls;

/// <summary>
/// Compact 28 × 5 dot-matrix traffic sparkline for the overview page: a quiet Nordic Slate grid
/// with a single Signal terracotta focal column marking the current peak.
/// Renders from an immutable snapshot built on the UI thread.
/// </summary>
public sealed class TrafficSparklineControl : Control
{
    private const int SlotCount = 28;
    private const int RowCount = 5;
    private const float DotRadius = 1.35f;
    private const float Padding = 2f;
    private const double ActiveFloor = 128.0;
    private const double ScaleFloorBps = 64 * 1024.0;

    private static readonly SKColor BaseDotColor = new(38, 47, 63);
    private static readonly SKColor AshLitColor = new(146, 157, 174);
    private static readonly SKColor SignalFocusColor = new(226, 109, 83);

    private readonly Sample[] _samples = new Sample[SlotCount];
    private int _writeIndex;

    public TrafficSparklineControl()
    {
        Width = 148;
        Height = 28;
        ClipToBounds = true;
    }

    private readonly record struct Sample(double UpBps, double DownBps);

    public void PushSample(double upBytesPerSec, double downBytesPerSec)
    {
        _samples[_writeIndex] = new Sample(upBytesPerSec, downBytesPerSec);
        _writeIndex = (_writeIndex + 1) % SlotCount;
        InvalidateVisual();
    }

    public void Reset()
    {
        Array.Clear(_samples);
        _writeIndex = 0;
        InvalidateVisual();
    }

    private sealed record SparklineSnapshot(float Width, float Height, int[] LitRows, int FocusColumn);

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        var totals = new double[SlotCount];
        double peak = 0;
        for (int i = 0; i < SlotCount; i++)
        {
            var sample = _samples[(_writeIndex + i) % SlotCount];
            double total = Math.Max(0, sample.UpBps + sample.DownBps);
            totals[i] = total;
            if (total > peak) peak = total;
        }

        double scaleMax = Math.Max(peak, ScaleFloorBps);
        double scaleDenominator = Math.Log10(1 + scaleMax / 1024.0);

        var litRows = new int[SlotCount];
        for (int i = 0; i < SlotCount; i++)
        {
            double total = totals[i];
            if (total <= ActiveFloor) continue;

            double norm = Math.Clamp(Math.Log10(1 + total / 1024.0) / scaleDenominator, 0.15, 1.0);
            litRows[i] = (int)Math.Ceiling(norm * RowCount);
        }

        int focusColumn = -1;
        if (peak > ActiveFloor)
        {
            for (int i = SlotCount - 1; i >= 0; i--)
            {
                if (totals[i] == peak)
                {
                    focusColumn = i;
                    break;
                }
            }
        }

        var snapshot = new SparklineSnapshot((float)bounds.Width, (float)bounds.Height, litRows, focusColumn);
        context.Custom(new SparklineDrawOp(bounds, snapshot));
    }

    private sealed class SparklineDrawOp(Rect bounds, SparklineSnapshot snap) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public void Dispose() { }
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            DrawSkia(lease.SkCanvas, snap);
        }
    }

    private static void DrawSkia(SKCanvas canvas, SparklineSnapshot snap)
    {
        float width = snap.Width;
        float height = snap.Height;
        float cellW = (width - Padding * 2f) / SlotCount;
        float cellH = (height - Padding * 2f) / RowCount;
        if (cellW <= 0f || cellH <= 0f) return;

        using var dotPaint = new SKPaint { IsAntialias = true };

        for (int col = 0; col < SlotCount; col++)
        {
            float cx = Padding + (col + 0.5f) * cellW;
            int lit = snap.LitRows[col];
            bool isFocus = col == snap.FocusColumn;

            for (int row = 0; row < RowCount; row++)
            {
                float cy = Padding + (RowCount - 1 - row + 0.5f) * cellH;

                if (row >= lit)
                {
                    dotPaint.Color = BaseDotColor;
                }
                else if (isFocus)
                {
                    dotPaint.Color = SignalFocusColor;
                }
                else
                {
                    byte alpha = (byte)(155 + 70 * row / (RowCount - 1));
                    dotPaint.Color = AshLitColor.WithAlpha(alpha);
                }

                canvas.DrawCircle(cx, cy, DotRadius, dotPaint);
            }
        }
    }
}
