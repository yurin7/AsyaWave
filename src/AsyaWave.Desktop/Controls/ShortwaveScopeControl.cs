using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace AsyaWave.Desktop.Controls;

/// <summary>
/// Lightweight GPU-accelerated SkiaSharp 4625 kHz Shortwave Carrier Oscilloscope.
/// Renders either a cold-winter static floor (when core is idle) or a modulated
/// UVB-76 / carrier waveform driven by live traffic activity (when core is active).
/// </summary>
public sealed class ShortwaveScopeControl : Control
{
    public static readonly StyledProperty<bool> IsLiveProperty =
        AvaloniaProperty.Register<ShortwaveScopeControl, bool>(nameof(IsLive));

    public static readonly StyledProperty<double> SignalActivityProperty =
        AvaloniaProperty.Register<ShortwaveScopeControl, double>(nameof(SignalActivity));

    public static readonly StyledProperty<bool> ShowGridProperty =
        AvaloniaProperty.Register<ShortwaveScopeControl, bool>(nameof(ShowGrid), defaultValue: true);

    public bool IsLive
    {
        get => GetValue(IsLiveProperty);
        set => SetValue(IsLiveProperty, value);
    }

    public double SignalActivity
    {
        get => GetValue(SignalActivityProperty);
        set => SetValue(SignalActivityProperty, value);
    }

    public bool ShowGrid
    {
        get => GetValue(ShowGridProperty);
        set => SetValue(ShowGridProperty, value);
    }

    private sealed record ScopeSnapshot(
        float Width,
        float Height,
        float Time,
        float LiveAmt,
        float Activity,
        bool ShowGrid);

    private readonly DispatcherTimer _timer;
    private float _time;
    private float _liveAmt;
    private float _smoothActivity;

    static ShortwaveScopeControl()
    {
        IsLiveProperty.Changed.AddClassHandler<ShortwaveScopeControl>((ctrl, _) => ctrl.InvalidateVisual());
        SignalActivityProperty.Changed.AddClassHandler<ShortwaveScopeControl>((ctrl, _) => ctrl.InvalidateVisual());
        ShowGridProperty.Changed.AddClassHandler<ShortwaveScopeControl>((ctrl, _) => ctrl.InvalidateVisual());
    }

    public ShortwaveScopeControl()
    {
        ClipToBounds = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => OnTick();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTick()
    {
        if (!IsEffectivelyVisible || Bounds.Width <= 1 || Bounds.Height <= 1)
            return;

        _time += 0.033f;
        float targetLive = IsLive ? 1f : 0f;
        _liveAmt += (targetLive - _liveAmt) * 0.14f;

        float targetAct = Math.Clamp((float)SignalActivity, 0f, 1f);
        _smoothActivity += (targetAct - _smoothActivity) * 0.16f;

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 1 || bounds.Height <= 1)
            return;

        var snap = new ScopeSnapshot(
            (float)bounds.Width,
            (float)bounds.Height,
            _time,
            _liveAmt,
            _smoothActivity,
            ShowGrid);

        context.Custom(new ScopeDrawOp(bounds, snap));
    }

    private sealed class ScopeDrawOp(Rect bounds, ScopeSnapshot snap) : ICustomDrawOperation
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

    private static void DrawSkia(SKCanvas canvas, ScopeSnapshot snap)
    {
        float w = snap.Width;
        float h = snap.Height;
        float midY = h * 0.5f;

        if (snap.ShowGrid)
        {
            using var bgPaint = new SKPaint { Color = new SKColor(16, 19, 20) };
            canvas.DrawRect(0, 0, w, h, bgPaint);

            using var gridPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                Color = new SKColor(36, 42, 44)
            };
            canvas.DrawRect(0.5f, 0.5f, w - 1f, h - 1f, gridPaint);

            // Center horizontal reference axis
            gridPaint.Color = new SKColor(221, 217, 206, 20);
            canvas.DrawLine(1f, midY, w - 1f, midY, gridPaint);

            // Vertical calibration ticks every 24px
            for (float x = 24f; x < w - 4f; x += 24f)
            {
                canvas.DrawLine(x, 1f, x, 4.5f, gridPaint);
                canvas.DrawLine(x, h - 4.5f, x, h - 1f, gridPaint);
                canvas.DrawLine(x, midY - 2.5f, x, midY + 2.5f, gridPaint);
            }

            if (h >= 28f && w >= 120f)
            {
                using var stencilPaint = new SKPaint
                {
                    Color = new SKColor(91, 99, 100, 170),
                    IsAntialias = true,
                    Typeface = SkiaTextHelper.MonoFont,
                    TextSize = 8.5f,
                    TextAlign = SKTextAlign.Left
                };
                SkiaTextHelper.DrawTextWithFallback(canvas, "4625 kHz", 6f, 10.5f, stencilPaint, SkiaTextHelper.MonoFont);

                stencilPaint.TextAlign = SKTextAlign.Right;
                string modeTag = snap.LiveAmt > 0.3f ? "CARRIER" : "STANDBY";
                SkiaTextHelper.DrawTextWithFallback(canvas, modeTag, w - 6f, 10.5f, stencilPaint, SkiaTextHelper.MonoFont);
            }
        }
        else
        {
            using var axisPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                Color = new SKColor(36, 42, 44, 180)
            };
            canvas.DrawLine(0f, midY, w, midY, axisPaint);
        }

        int steps = Math.Clamp((int)(w / 2f), 28, 180);
        float dx = w / steps;
        float maxAmp = MathF.Max(2f, h * 0.34f);

        // UVB-76 style 1.2s periodic buzzer envelope when live
        float cycle = (snap.Time / 1.2f) % 1f;
        float buzzerBurst = cycle < 0.28f
            ? MathF.Sin((cycle / 0.28f) * MathF.PI)
            : 0f;

        float carrierGain = snap.LiveAmt * (0.28f + 0.42f * snap.Activity + 0.30f * buzzerBurst);

        using var primaryPath = new SKPath();
        using var secondaryPath = new SKPath();

        float lastX = 0f;
        float lastY = midY;

        for (int i = 0; i <= steps; i++)
        {
            float u = i / (float)steps;
            float x = i * dx;

            // Quiet cold-winter static floor (deterministic micro-ripples)
            float noiseFloor =
                MathF.Sin(u * 43f + snap.Time * 2.1f) * 0.35f +
                MathF.Sin(u * 97f - snap.Time * 3.7f) * 0.25f;

            // Active modulated shortwave carrier + data modulation
            float windowEnv = 0.35f + 0.65f * MathF.Sin(u * MathF.PI);
            float mainWave =
                MathF.Sin(u * 26f - snap.Time * 7.8f) * 0.62f +
                MathF.Sin(u * 58f + snap.Time * 11.4f) * (0.22f + snap.Activity * 0.35f) +
                MathF.Cos(u * 13f - snap.Time * 3.2f) * 0.16f;

            float y = midY + (noiseFloor * (1f - snap.LiveAmt * 0.4f) + mainWave * maxAmp * carrierGain * windowEnv);
            y = Math.Clamp(y, 2f, h - 2f);

            float y2 = midY + (noiseFloor * 0.7f + MathF.Sin(u * 19f - snap.Time * 5.2f + 1.1f) * maxAmp * carrierGain * 0.68f * windowEnv);
            y2 = Math.Clamp(y2, 2f, h - 2f);

            if (i == 0)
            {
                primaryPath.MoveTo(x, y);
                secondaryPath.MoveTo(x, y2);
            }
            else
            {
                primaryPath.LineTo(x, y);
                secondaryPath.LineTo(x, y2);
            }

            lastX = x;
            lastY = y;
        }

        // Secondary phosphor ochre trace when live
        if (snap.LiveAmt > 0.05f)
        {
            using var secPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f,
                IsAntialias = true,
                Color = new SKColor(207, 160, 82, (byte)Math.Clamp(snap.LiveAmt * 115f, 0, 255))
            };
            canvas.DrawPath(secondaryPath, secPaint);
        }

        // Primary crisp trace: dim zinc (#5B6364) at rest -> vermilion (#E5532E) when live
        byte r = (byte)(91 + (229 - 91) * snap.LiveAmt);
        byte g = (byte)(99 + (83 - 99) * snap.LiveAmt);
        byte b = (byte)(100 + (46 - 100) * snap.LiveAmt);

        using var tracePaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = snap.LiveAmt > 0.25f ? 1.35f : 1.0f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true,
            Color = new SKColor(r, g, b, (byte)(185 + 70 * snap.LiveAmt))
        };
        canvas.DrawPath(primaryPath, tracePaint);

        // Crisp leading scan pip (square phosphor dot, no blur)
        if (snap.LiveAmt > 0.15f)
        {
            using var pipPaint = new SKPaint
            {
                Color = new SKColor(241, 237, 226, (byte)Math.Clamp(snap.LiveAmt * 235f, 0, 255))
            };
            canvas.DrawRect(lastX - 1.5f, lastY - 1.5f, 3f, 3f, pipPaint);
        }
    }
}
