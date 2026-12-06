using AsyaWave.Core.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace AsyaWave.Desktop.Controls;

/// <summary>
/// Clean, minimalist GPU-accelerated 3D wireframe Earth globe visualizing actual configured proxy nodes
/// and active routing arcs.
///
/// Supports natural 2-axis mouse-following rotation (drag right -> Earth moves right; drag down -> Earth tilts down)
/// with smooth momentum inertia and shortest-arc framing.
/// Thread-safe: renders from an immutable snapshot built on the UI thread.
/// </summary>
public sealed class ArcticGlobeControl : Control
{
    public readonly record struct GeoPin(
        string NodeId,
        double Lat,
        double Lon,
        string Label,
        bool IsActive);

    private readonly record struct Vec3(float X, float Y, float Z);

    private sealed record GlobeRenderSnapshot(
        float Width,
        float Height,
        float RotLon,
        float RotLat,
        float Time,
        float LiveAmt,
        float ShockR,
        float ShockA,
        IReadOnlyList<(double Lat, double Lon)> SpherePts,
        List<GeoPin> AllNodes,
        List<GeoPin> ActiveHops);

    private readonly List<(double Lat, double Lon)> _spherePts = [];
    private readonly DispatcherTimer _timer;

    private List<GeoPin> _allNodes = [];
    private List<GeoPin> _activeHops = [];
    private bool _isConnected;
    private bool _isActiveView = true;

    // 3D orientation + natural drag inertia (start facing East Asia ~115°E)
    private float _rotLon = -2.0f;
    private float _targetRotLon = -2.0f;
    private float _rotLat = 0.42f;
    private float _targetRotLat = 0.42f;
    private float _velLon;
    private float _velLat;
    private float _autoRotatePauseSec;

    private float _time;
    private float _liveAmt;
    private float _shockR;
    private float _shockA;

    private bool _dragging;
    private Point _lastPointerPos;

    public ArcticGlobeControl()
    {
        ClipToBounds = true;

        // Clean Fibonacci sphere surface dots
        double golden = Math.PI * (1.0 + Math.Sqrt(5.0));
        for (int i = 0; i < 380; i++)
        {
            double phi = Math.Acos(1.0 - 2.0 * (i + 0.5) / 380.0);
            double theta = golden * i;
            double lat = 90.0 - phi * 180.0 / Math.PI;
            double lon = (theta * 180.0 / Math.PI) % 360.0 - 180.0;
            _spherePts.Add((lat, lon));
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => OnTick();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isActiveView) _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetViewActive(bool active)
    {
        _isActiveView = active;
        if (active && VisualRoot is not null) _timer.Start();
        else _timer.Stop();
    }

    public void SetConnected(bool connected, bool triggerShockwave = false)
    {
        _isConnected = connected;
        if (connected && triggerShockwave)
        {
            _shockR = 40f;
            _shockA = 0.85f;
            FocusOnActive();
        }
        InvalidateVisual();
    }

    public void UpdateTopology(IReadOnlyList<ProxyNode> allNodes, IReadOnlyList<ProxyNode> activeHopNodes)
    {
        var activeSet = new HashSet<string>(activeHopNodes.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
        _allNodes = allNodes
            .Select(n => new GeoPin(n.Id, n.Latitude, n.Longitude, ShortCity(n.CityLabel, n.Name), activeSet.Contains(n.Id)))
            .ToList();

        _activeHops = activeHopNodes
            .Select(h => new GeoPin(h.Id, h.Latitude, h.Longitude, ShortCity(h.CityLabel, h.Name), true))
            .ToList();

        FocusOnActive();
        InvalidateVisual();
    }

    private static string ShortCity(string cityLabel, string fallbackName)
    {
        if (!string.IsNullOrWhiteSpace(cityLabel))
        {
            var idx = cityLabel.IndexOf('·');
            return idx > 0 ? cityLabel[..idx].Trim() : cityLabel.Trim();
        }
        return fallbackName;
    }

    private void FocusOnActive()
    {
        var focusPins = _activeHops.Count > 0 ? _activeHops : _allNodes;
        if (focusPins.Count == 0) return;

        double sumSin = 0, sumCos = 0, sumLat = 0;
        foreach (var h in focusPins)
        {
            double rad = h.Lon * Math.PI / 180.0;
            sumSin += Math.Sin(rad);
            sumCos += Math.Cos(rad);
            sumLat += h.Lat;
        }
        double meanLonRad = Math.Atan2(sumSin, sumCos);
        float desiredLon = (float)(-meanLonRad);
        _targetRotLon = _rotLon + NormalizeAngleDelta(desiredLon - _rotLon);

        float meanLatRad = (float)((sumLat / focusPins.Count) * Math.PI / 180.0);
        _targetRotLat = Math.Clamp(meanLatRad * 0.65f + 0.08f, 0.10f, 0.72f);
    }

    public static float NormalizeAngleDelta(float delta)
    {
        const float twoPi = MathF.PI * 2f;
        delta %= twoPi;
        if (delta > MathF.PI) delta -= twoPi;
        if (delta < -MathF.PI) delta += twoPi;
        return delta;
    }

    /// <summary>
    /// Converts mouse drag deltas into globe rotation deltas such that the front hemisphere
    /// moves IN THE EXACT SAME DIRECTION as the mouse pointer on both X and Y axes.
    /// </summary>
    public static (float DeltaRotLon, float DeltaRotLat) ComputeMouseDragRotationDelta(double dx, double dy) =>
        ((float)(dx * 0.0068), (float)(dy * 0.0052));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _lastPointerPos = e.GetPosition(this);
        _velLon = 0f;
        _velLat = 0f;
        Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var pos = e.GetPosition(this);
        double dx = pos.X - _lastPointerPos.X;
        double dy = pos.Y - _lastPointerPos.Y;
        _lastPointerPos = pos;

        var (dLon, dLat) = ComputeMouseDragRotationDelta(dx, dy);
        _targetRotLon += dLon;
        _targetRotLat = Math.Clamp(_targetRotLat + dLat, -0.95f, 1.15f);
        _velLon = dLon * 0.85f;
        _velLat = dLat * 0.75f;
        _autoRotatePauseSec = 2.0f;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        Cursor = Cursor.Default;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
        Cursor = Cursor.Default;
    }

    private void OnTick()
    {
        if (!_isActiveView || !IsEffectivelyVisible) return;

        _time += 0.016f;
        _liveAmt += ((_isConnected ? 1f : 0f) - _liveAmt) * 0.065f;

        if (!_dragging)
        {
            if (MathF.Abs(_velLon) > 0.00008f || MathF.Abs(_velLat) > 0.00008f)
            {
                _targetRotLon += _velLon;
                _targetRotLat = Math.Clamp(_targetRotLat + _velLat, -0.95f, 1.15f);
                _velLon *= 0.91f;
                _velLat *= 0.88f;
            }

            if (_autoRotatePauseSec > 0f)
                _autoRotatePauseSec = MathF.Max(0f, _autoRotatePauseSec - 0.016f);
            else
                _targetRotLon += _isConnected ? 0.0012f : 0.00055f;
        }

        _rotLon += (_targetRotLon - _rotLon) * (_dragging ? 0.28f : 0.10f);
        _rotLat += (_targetRotLat - _rotLat) * (_dragging ? 0.28f : 0.10f);

        if (_shockA > 0.01f)
        {
            _shockR += 11.5f;
            _shockA *= 0.93f;
        }
        else _shockA = 0f;

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        var snap = new GlobeRenderSnapshot(
            (float)bounds.Width,
            (float)bounds.Height,
            _rotLon,
            _rotLat,
            _time,
            _liveAmt,
            _shockR,
            _shockA,
            _spherePts,
            [.. _allNodes],
            [.. _activeHops]);

        context.Custom(new GlobeDrawOp(bounds, snap));
    }

    private sealed class GlobeDrawOp(Rect bounds, GlobeRenderSnapshot snap) : ICustomDrawOperation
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

    private static Vec3 LatLonTo3D(double latDeg, double lonDeg, float radius = 1f)
    {
        // Standard right-handed geographic sphere: +X = East, +Y = North, +Z = Prime Meridian front
        double lat = latDeg * Math.PI / 180.0;
        double lon = lonDeg * Math.PI / 180.0;
        return new Vec3(
            (float)(radius * Math.Cos(lat) * Math.Sin(lon)),
            (float)(radius * Math.Sin(lat)),
            (float)(radius * Math.Cos(lat) * Math.Cos(lon)));
    }

    public static (float X, float Y, float Z) ProjectPointForTest(double latDeg, double lonDeg, float rotLon, float rotLat) =>
        Project3D(LatLonTo3D(latDeg, lonDeg), rotLon, rotLat, 0f, 0f, 100f);

    private static (float X, float Y, float Z) Project3D(Vec3 p, float rotLon, float rotLat, float cx, float cy, float R)
    {
        float cy1 = MathF.Cos(rotLon), sy1 = MathF.Sin(rotLon);
        float x1 = p.X * cy1 + p.Z * sy1;
        float z1 = -p.X * sy1 + p.Z * cy1;
        float cx1 = MathF.Cos(rotLat), sx1 = MathF.Sin(rotLat);
        float y2 = p.Y * cx1 - z1 * sx1;
        float z2 = p.Y * sx1 + z1 * cx1;
        return (cx + x1 * R, cy - y2 * R, z2);
    }

    private static Vec3 SlerpGeo(GeoPin a, GeoPin b, float t, float lift = 0.22f)
    {
        var p0 = LatLonTo3D(a.Lat, a.Lon);
        var p1 = LatLonTo3D(b.Lat, b.Lon);
        float dot = Math.Clamp(p0.X * p1.X + p0.Y * p1.Y + p0.Z * p1.Z, -1f, 1f);
        float omega = MathF.Acos(dot);
        if (omega < 0.001f) omega = 0.001f;
        float so = MathF.Sin(omega);
        float w0 = MathF.Sin((1f - t) * omega) / so;
        float w1 = MathF.Sin(t * omega) / so;
        float alt = 1f + MathF.Sin(t * MathF.PI) * lift;
        return new Vec3(
            (p0.X * w0 + p1.X * w1) * alt,
            (p0.Y * w0 + p1.Y * w1) * alt,
            (p0.Z * w0 + p1.Z * w1) * alt);
    }

    private static void DrawSkia(SKCanvas canvas, GlobeRenderSnapshot snap)
    {
        float w = snap.Width;
        float h = snap.Height;
        float cx = w * 0.5f;
        float cy = h * 0.44f;
        float R = MathF.Min(w, h) * 0.33f;

        // 1. Subtle horizon ambient glow behind globe (calm low-glare Nordic slate)
        using (var auraPaint = new SKPaint { IsAntialias = true })
        {
            byte a0 = (byte)Math.Clamp((0.025f + snap.LiveAmt * 0.07f) * 255f, 0, 255);
            byte a1 = (byte)Math.Clamp((0.012f + snap.LiveAmt * 0.03f) * 255f, 0, 255);
            using var shader = SKShader.CreateRadialGradient(
                new SKPoint(cx, cy), R * 1.55f,
                [new SKColor(226, 109, 83, a0), new SKColor(217, 171, 115, a1), new SKColor(15, 18, 24, 0)],
                [0f, 0.52f, 1f],
                SKShaderTileMode.Clamp);
            auraPaint.Shader = shader;
            canvas.DrawRect(0, 0, w, h, auraPaint);
        }

        // 2. Globe silhouette ring
        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        strokePaint.StrokeWidth = 1f;
        strokePaint.Color = new SKColor(216, 223, 233, (byte)((0.16f + snap.LiveAmt * 0.07f) * 255f));
        canvas.DrawCircle(cx, cy, R, strokePaint);

        // 3. Latitude & Longitude wireframe meridians
        strokePaint.StrokeWidth = 0.8f;
        using var meridianPath = new SKPath();
        for (int lat = -60; lat <= 60; lat += 30)
        {
            meridianPath.Reset();
            bool started = false;
            for (int lon = -180; lon <= 180; lon += 6)
            {
                var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
                if (pr.Z > -0.05f)
                {
                    if (!started) { meridianPath.MoveTo(pr.X, pr.Y); started = true; }
                    else meridianPath.LineTo(pr.X, pr.Y);
                }
                else started = false;
            }
            strokePaint.Color = lat == 0 ? new SKColor(216, 223, 233, 38) : new SKColor(216, 223, 233, 20);
            canvas.DrawPath(meridianPath, strokePaint);
        }

        strokePaint.Color = new SKColor(216, 223, 233, 20);
        for (int lon = -180; lon < 180; lon += 30)
        {
            meridianPath.Reset();
            bool started = false;
            for (int lat = -84; lat <= 84; lat += 6)
            {
                var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
                if (pr.Z > -0.05f)
                {
                    if (!started) { meridianPath.MoveTo(pr.X, pr.Y); started = true; }
                    else meridianPath.LineTo(pr.X, pr.Y);
                }
                else started = false;
            }
            canvas.DrawPath(meridianPath, strokePaint);
        }

        // 4. Fibonacci surface dot texture
        using var dotPaint = new SKPaint { IsAntialias = false };
        foreach (var (lat, lon) in snap.SpherePts)
        {
            var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
            if (pr.Z > 0f)
            {
                byte alpha = (byte)Math.Clamp((0.045f + pr.Z * 0.14f) * 255f, 0, 255);
                dotPaint.Color = new SKColor(216, 223, 233, alpha);
                canvas.DrawRect(pr.X, pr.Y, 1.3f, 1.3f, dotPaint);
            }
        }

        // 5. All configured proxy nodes (show location labels for ALL visible nodes, not just active hops!)
        using var fillPaint = new SKPaint { IsAntialias = true };
        using var inactiveLabelPaint = new SKPaint
        {
            Color = new SKColor(174, 185, 202, 210),
            IsAntialias = true,
            Typeface = SkiaTextHelper.UiFont,
            TextSize = 10.5f,
            TextAlign = SKTextAlign.Left
        };
        var activeNodeIds = new HashSet<string>(snap.ActiveHops.Select(h => h.NodeId), StringComparer.OrdinalIgnoreCase);

        foreach (var n in snap.AllNodes)
        {
            var pr = Project3D(LatLonTo3D(n.Lat, n.Lon), snap.RotLon, snap.RotLat, cx, cy, R);
            if (pr.Z <= -0.08f) continue;

            bool isActive = activeNodeIds.Contains(n.NodeId);
            if (!isActive)
            {
                // Calm mist-blue ring + soft silver dot + location name for non-selected nodes
                strokePaint.Color = new SKColor(126, 181, 201, 130);
                strokePaint.StrokeWidth = 1f;
                canvas.DrawCircle(pr.X, pr.Y, 5.2f, strokePaint);

                fillPaint.Color = new SKColor(196, 206, 220, 215);
                canvas.DrawCircle(pr.X, pr.Y, 2.6f, fillPaint);

                SkiaTextHelper.DrawTextWithFallback(canvas, n.Label, pr.X + 8.5f, pr.Y + 3.5f, inactiveLabelPaint, SkiaTextHelper.UiFont);
            }
            else
            {
                fillPaint.Color = new SKColor(226, 109, 83);
                canvas.DrawCircle(pr.X, pr.Y, 3.6f, fillPaint);
            }
        }

        // 6. Active multi-hop chain arcs (if Relay chain has 2+ hops)
        using var labelPaint = new SKPaint
        {
            Color = new SKColor(216, 223, 233, 225),
            IsAntialias = true,
            Typeface = SkiaTextHelper.UiFont,
            TextSize = 10.5f,
            TextAlign = SKTextAlign.Left
        };

        for (int hIdx = 0; hIdx < snap.ActiveHops.Count - 1; hIdx++)
        {
            var from = snap.ActiveHops[hIdx];
            var to = snap.ActiveHops[hIdx + 1];
            const int steps = 48;
            var pts = new SKPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                var p = Project3D(SlerpGeo(from, to, i / (float)steps, 0.22f), snap.RotLon, snap.RotLat, cx, cy, R);
                pts[i] = new SKPoint(p.X, p.Y);
            }

            using var arcPath = new SKPath();
            arcPath.MoveTo(pts[0]);
            for (int i = 1; i <= steps; i++) arcPath.LineTo(pts[i]);

            strokePaint.Shader = null;
            strokePaint.Color = new SKColor(226, 109, 83, (byte)Math.Clamp((0.07f + snap.LiveAmt * 0.20f) * 255f, 0, 255));
            strokePaint.StrokeWidth = 5f + snap.LiveAmt * 2f;
            canvas.DrawPath(arcPath, strokePaint);

            using (var grad = SKShader.CreateLinearGradient(
                pts[0], pts[steps],
                [
                    new SKColor(217, 171, 115, (byte)Math.Clamp((0.55f + snap.LiveAmt * 0.40f) * 255f, 0, 255)),
                    new SKColor(226, 109, 83, (byte)Math.Clamp((0.60f + snap.LiveAmt * 0.35f) * 255f, 0, 255))
                ],
                null, SKShaderTileMode.Clamp))
            {
                strokePaint.Shader = grad;
                strokePaint.StrokeWidth = 1.6f + snap.LiveAmt * 0.9f;
                canvas.DrawPath(arcPath, strokePaint);
                strokePaint.Shader = null;
            }

            if (snap.LiveAmt > 0.08f)
            {
                float tHead = (snap.Time * 0.45f + hIdx * 0.32f) % 1f;
                var ph = Project3D(SlerpGeo(from, to, tHead, 0.22f), snap.RotLon, snap.RotLat, cx, cy, R);
                var pt = Project3D(SlerpGeo(from, to, MathF.Max(0f, tHead - 0.12f), 0.22f), snap.RotLon, snap.RotLat, cx, cy, R);
                using var pg = SKShader.CreateLinearGradient(
                    new SKPoint(pt.X, pt.Y), new SKPoint(ph.X, ph.Y),
                    [new SKColor(226, 109, 83, 0), new SKColor(238, 229, 218, 240)],
                    null, SKShaderTileMode.Clamp);
                strokePaint.Shader = pg;
                strokePaint.StrokeWidth = 2.6f;
                strokePaint.StrokeCap = SKStrokeCap.Round;
                canvas.DrawLine(pt.X, pt.Y, ph.X, ph.Y, strokePaint);
                strokePaint.Shader = null;

                fillPaint.Color = new SKColor(238, 229, 218);
                canvas.DrawCircle(ph.X, ph.Y, 2.5f, fillPaint);
            }
        }

        // Pin labels for active route hops
        for (int i = 0; i < snap.ActiveHops.Count; i++)
        {
            var city = snap.ActiveHops[i];
            var p = Project3D(LatLonTo3D(city.Lat, city.Lon), snap.RotLon, snap.RotLat, cx, cy, R);
            if (p.Z <= -0.15f) continue;

            if (snap.LiveAmt > 0.1f)
            {
                float rr = 6f + ((snap.Time * 18f + i * 9f) % 20f);
                byte ra = (byte)Math.Clamp((1f - (rr - 6f) / 20f) * 0.60f * snap.LiveAmt * 255f, 0, 255);
                strokePaint.Color = new SKColor(226, 109, 83, ra);
                strokePaint.StrokeWidth = 1f;
                canvas.DrawCircle(p.X, p.Y, rr, strokePaint);
            }

            fillPaint.Color = new SKColor(226, 109, 83);
            canvas.DrawCircle(p.X, p.Y, 3.8f, fillPaint);

            string text = snap.ActiveHops.Count > 1 ? $"{i + 1:D2} {city.Label}" : city.Label;
            SkiaTextHelper.DrawTextWithFallback(canvas, text, p.X + 8f, p.Y + 3.5f, labelPaint, SkiaTextHelper.UiFont);
        }

        // 7. Ignition shockwave on connect
        if (snap.ShockA > 0.01f)
        {
            strokePaint.Color = new SKColor(226, 109, 83, (byte)Math.Clamp(snap.ShockA * 255f, 0, 255));
            strokePaint.StrokeWidth = 1.6f;
            canvas.DrawCircle(cx, cy, snap.ShockR, strokePaint);
        }
    }
}
