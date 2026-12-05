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

    // 3D orientation + natural drag inertia
    private float _rotLon = -1.65f;
    private float _targetRotLon = -1.65f;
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
        float desiredLon = (float)(-meanLonRad + Math.PI * 0.5);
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
        ((float)(-dx * 0.0068), (float)(dy * 0.0052));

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
                _targetRotLon -= _isConnected ? 0.0012f : 0.00055f;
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
        double lat = latDeg * Math.PI / 180.0;
        double lon = lonDeg * Math.PI / 180.0;
        return new Vec3(
            (float)(radius * Math.Cos(lat) * Math.Cos(lon)),
            (float)(radius * Math.Sin(lat)),
            (float)(radius * Math.Cos(lat) * Math.Sin(lon)));
    }

    public static (float X, float Y, float Z) ProjectPointForTest(double latDeg, double lonDeg, float rotLon, float rotLat) =>
        Project3D(LatLonTo3D(latDeg, lonDeg), rotLon, rotLat, 0f, 0f, 100f);

    private static (float X, float Y, float Z) Project3D(Vec3 p, float rotLon, float rotLat, float cx, float cy, float R)
    {
        float cy1 = MathF.Cos(rotLon), sy1 = MathF.Sin(rotLon);
        float x1 = p.X * cy1 - p.Z * sy1;
        float z1 = p.X * sy1 + p.Z * cy1;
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

        // Asymmetric framing: offset globe center right of the 300px left telemetry deck
        float maxR = w >= 980f ? (w - 320f) * 0.41f : w * 0.37f;
        float R = Math.Clamp(MathF.Min(maxR, h * 0.38f), 80f, 340f);
        float cx = w >= 980f ? MathF.Max(w * 0.59f, 320f + R + 32f) : w * 0.52f;
        if (cx + R + 28f > w)
            cx = MathF.Max(w * 0.5f, w - R - 28f);
        float cy = h * 0.50f;

        // 1. Subtle CRT raster lines across viewport + corner registration brackets
        using (var rasterPaint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1f, Color = new SKColor(221, 217, 206, 5) })
        {
            for (float y = 2f; y < h; y += 3f)
                canvas.DrawLine(0f, y, w, y, rasterPaint);
        }

        using var strokePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        using var fillPaint = new SKPaint { IsAntialias = true };

        // Corner registration L-ticks around globe stage
        float stageLeft = w >= 980f ? 324f : 24f;
        float stageRight = w - 24f;
        float stageTop = 20f;
        float stageBot = h - 20f;
        if (stageRight - stageLeft > 120f && stageBot - stageTop > 120f)
        {
            strokePaint.Color = new SKColor(46, 53, 56, 175);
            strokePaint.StrokeWidth = 1f;
            const float tk = 12f;
            // Top-left
            canvas.DrawLine(stageLeft, stageTop, stageLeft + tk, stageTop, strokePaint);
            canvas.DrawLine(stageLeft, stageTop, stageLeft, stageTop + tk, strokePaint);
            // Top-right
            canvas.DrawLine(stageRight, stageTop, stageRight - tk, stageTop, strokePaint);
            canvas.DrawLine(stageRight, stageTop, stageRight, stageTop + tk, strokePaint);
            // Bottom-left
            canvas.DrawLine(stageLeft, stageBot, stageLeft + tk, stageBot, strokePaint);
            canvas.DrawLine(stageLeft, stageBot, stageLeft, stageBot - tk, strokePaint);
            // Bottom-right
            canvas.DrawLine(stageRight, stageBot, stageRight - tk, stageBot, strokePaint);
            canvas.DrawLine(stageRight, stageBot, stageRight, stageBot - tk, strokePaint);
        }

        // 2. Azimuth degree calibration bezel (outer concentric ring + 72 radial ticks + cardinal degrees)
        float bezelR = R + 14f;
        strokePaint.StrokeWidth = 0.9f;
        strokePaint.Color = new SKColor(42, 49, 52, 220);
        canvas.DrawCircle(cx, cy, bezelR, strokePaint);

        using var degPaint = new SKPaint
        {
            Color = new SKColor(91, 99, 100, 210),
            IsAntialias = true,
            Typeface = SkiaTextHelper.MonoFont,
            TextSize = 9f,
            TextAlign = SKTextAlign.Center
        };

        for (int deg = 0; deg < 360; deg += 5)
        {
            float rad = (deg - 90f) * MathF.PI / 180f;
            bool major = deg % 30 == 0;
            float tickLen = major ? 7f : 3f;
            float x0 = cx + MathF.Cos(rad) * bezelR;
            float y0 = cy + MathF.Sin(rad) * bezelR;
            float x1 = cx + MathF.Cos(rad) * (bezelR + tickLen);
            float y1 = cy + MathF.Sin(rad) * (bezelR + tickLen);

            strokePaint.Color = major ? new SKColor(72, 82, 85, 220) : new SKColor(42, 49, 52, 175);
            strokePaint.StrokeWidth = major ? 1f : 0.8f;
            canvas.DrawLine(x0, y0, x1, y1, strokePaint);

            if (deg % 90 == 0)
            {
                float lx = cx + MathF.Cos(rad) * (bezelR + 17f);
                float ly = cy + MathF.Sin(rad) * (bezelR + 17f) + 3f;
                SkiaTextHelper.DrawTextWithFallback(canvas, $"{deg:D3}°", lx, ly, degPaint, SkiaTextHelper.MonoFont);
            }
        }

        // Globe silhouette ring
        strokePaint.StrokeWidth = 1f;
        strokePaint.Color = new SKColor(221, 217, 206, (byte)((0.17f + snap.LiveAmt * 0.09f) * 255f));
        canvas.DrawCircle(cx, cy, R, strokePaint);

        // 3. Two-hemisphere wireframe meridians & parallels + dashed Arctic Circle (66.5°N)
        strokePaint.StrokeWidth = 0.8f;
        using var backPath = new SKPath();
        using var frontPath = new SKPath();

        for (int lat = -60; lat <= 60; lat += 30)
        {
            backPath.Reset();
            frontPath.Reset();
            bool bStart = false, fStart = false;
            for (int lon = -180; lon <= 180; lon += 6)
            {
                var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
                if (pr.Z > -0.04f)
                {
                    if (!fStart) { frontPath.MoveTo(pr.X, pr.Y); fStart = true; }
                    else frontPath.LineTo(pr.X, pr.Y);
                    bStart = false;
                }
                else
                {
                    if (!bStart) { backPath.MoveTo(pr.X, pr.Y); bStart = true; }
                    else backPath.LineTo(pr.X, pr.Y);
                    fStart = false;
                }
            }
            strokePaint.Color = new SKColor(221, 217, 206, 10);
            canvas.DrawPath(backPath, strokePaint);
            strokePaint.Color = lat == 0 ? new SKColor(221, 217, 206, 46) : new SKColor(221, 217, 206, 26);
            canvas.DrawPath(frontPath, strokePaint);
        }

        for (int lon = -180; lon < 180; lon += 30)
        {
            backPath.Reset();
            frontPath.Reset();
            bool bStart = false, fStart = false;
            for (int lat = -84; lat <= 84; lat += 6)
            {
                var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
                if (pr.Z > -0.04f)
                {
                    if (!fStart) { frontPath.MoveTo(pr.X, pr.Y); fStart = true; }
                    else frontPath.LineTo(pr.X, pr.Y);
                    bStart = false;
                }
                else
                {
                    if (!bStart) { backPath.MoveTo(pr.X, pr.Y); bStart = true; }
                    else backPath.LineTo(pr.X, pr.Y);
                    fStart = false;
                }
            }
            strokePaint.Color = new SKColor(221, 217, 206, 10);
            canvas.DrawPath(backPath, strokePaint);
            strokePaint.Color = new SKColor(221, 217, 206, 24);
            canvas.DrawPath(frontPath, strokePaint);
        }

        // Dashed Arctic Circle (66.5°N) in polar frost cyan
        using (var arcticDash = SKPathEffect.CreateDash([4f, 4f], 0f))
        {
            frontPath.Reset();
            bool fStart = false;
            for (int lon = -180; lon <= 180; lon += 6)
            {
                var pr = Project3D(LatLonTo3D(66.5, lon), snap.RotLon, snap.RotLat, cx, cy, R);
                if (pr.Z > -0.04f)
                {
                    if (!fStart) { frontPath.MoveTo(pr.X, pr.Y); fStart = true; }
                    else frontPath.LineTo(pr.X, pr.Y);
                }
                else fStart = false;
            }
            strokePaint.PathEffect = arcticDash;
            strokePaint.Color = new SKColor(122, 163, 173, 72);
            strokePaint.StrokeWidth = 0.9f;
            canvas.DrawPath(frontPath, strokePaint);
            strokePaint.PathEffect = null;
        }

        // 4. Fibonacci surface dot texture
        using var dotPaint = new SKPaint { IsAntialias = false };
        foreach (var (lat, lon) in snap.SpherePts)
        {
            var pr = Project3D(LatLonTo3D(lat, lon), snap.RotLon, snap.RotLat, cx, cy, R);
            if (pr.Z > 0f)
            {
                byte alpha = (byte)Math.Clamp((0.045f + pr.Z * 0.14f) * 255f, 0, 255);
                dotPaint.Color = new SKColor(221, 217, 206, alpha);
                canvas.DrawRect(pr.X, pr.Y, 1.3f, 1.3f, dotPaint);
            }
        }

        // 5. All configured proxy nodes (hollow square frost-cyan reticle for non-active nodes)
        using var inactiveLabelPaint = new SKPaint
        {
            Color = new SKColor(140, 147, 146, 215),
            IsAntialias = true,
            Typeface = SkiaTextHelper.UiFont,
            TextSize = 10f,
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
                strokePaint.Color = new SKColor(122, 163, 173, 175);
                strokePaint.StrokeWidth = 1f;
                canvas.DrawRect(pr.X - 3.5f, pr.Y - 3.5f, 7f, 7f, strokePaint);

                fillPaint.Color = new SKColor(122, 163, 173, 210);
                canvas.DrawRect(pr.X - 1f, pr.Y - 1f, 2f, 2f, fillPaint);

                SkiaTextHelper.DrawTextWithFallback(canvas, n.Label, pr.X + 8f, pr.Y + 3.2f, inactiveLabelPaint, SkiaTextHelper.UiFont);
            }
        }

        // 6. Active multi-hop chain arcs (crisp dashed baseline + ochre->vermilion carrier arc + packet pulse)
        using var refDash = SKPathEffect.CreateDash([3f, 4f], 0f);
        for (int hIdx = 0; hIdx < snap.ActiveHops.Count - 1; hIdx++)
        {
            var from = snap.ActiveHops[hIdx];
            var to = snap.ActiveHops[hIdx + 1];
            const int steps = 48;
            var pts = new SKPoint[steps + 1];
            var basePts = new SKPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps;
                var p = Project3D(SlerpGeo(from, to, t, 0.22f), snap.RotLon, snap.RotLat, cx, cy, R);
                var pb = Project3D(SlerpGeo(from, to, t, 0.02f), snap.RotLon, snap.RotLat, cx, cy, R);
                pts[i] = new SKPoint(p.X, p.Y);
                basePts[i] = new SKPoint(pb.X, pb.Y);
            }

            using var basePath = new SKPath();
            basePath.MoveTo(basePts[0]);
            for (int i = 1; i <= steps; i++) basePath.LineTo(basePts[i]);
            strokePaint.Shader = null;
            strokePaint.PathEffect = refDash;
            strokePaint.Color = new SKColor(91, 99, 100, 68);
            strokePaint.StrokeWidth = 0.9f;
            canvas.DrawPath(basePath, strokePaint);
            strokePaint.PathEffect = null;

            using var arcPath = new SKPath();
            arcPath.MoveTo(pts[0]);
            for (int i = 1; i <= steps; i++) arcPath.LineTo(pts[i]);

            using (var grad = SKShader.CreateLinearGradient(
                pts[0], pts[steps],
                [
                    new SKColor(207, 160, 82, (byte)Math.Clamp((0.55f + snap.LiveAmt * 0.40f) * 255f, 0, 255)),
                    new SKColor(229, 83, 46, (byte)Math.Clamp((0.65f + snap.LiveAmt * 0.35f) * 255f, 0, 255))
                ],
                null, SKShaderTileMode.Clamp))
            {
                strokePaint.Shader = grad;
                strokePaint.StrokeWidth = 1.6f + snap.LiveAmt * 0.5f;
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
                    [new SKColor(229, 83, 46, 0), new SKColor(241, 237, 226, 240)],
                    null, SKShaderTileMode.Clamp);
                strokePaint.Shader = pg;
                strokePaint.StrokeWidth = 2.2f;
                strokePaint.StrokeCap = SKStrokeCap.Square;
                canvas.DrawLine(pt.X, pt.Y, ph.X, ph.Y, strokePaint);
                strokePaint.Shader = null;
                strokePaint.StrokeCap = SKStrokeCap.Butt;

                fillPaint.Color = new SKColor(241, 237, 226);
                canvas.DrawRect(ph.X - 2f, ph.Y - 2f, 4f, 4f, fillPaint);
            }
        }

        // Pin callout plates for active route hops
        using var callsignPaint = new SKPaint
        {
            Color = new SKColor(241, 237, 226),
            IsAntialias = true,
            Typeface = SkiaTextHelper.MonoFont,
            TextSize = 10f,
            TextAlign = SKTextAlign.Left
        };
        using var plateFill = new SKPaint { Color = new SKColor(13, 15, 16, 224) };

        for (int i = 0; i < snap.ActiveHops.Count; i++)
        {
            var city = snap.ActiveHops[i];
            var p = Project3D(LatLonTo3D(city.Lat, city.Lon), snap.RotLon, snap.RotLat, cx, cy, R);
            if (p.Z <= -0.15f) continue;

            if (snap.LiveAmt > 0.1f)
            {
                float rr = 6f + ((snap.Time * 18f + i * 9f) % 20f);
                byte ra = (byte)Math.Clamp((1f - (rr - 6f) / 20f) * 0.55f * snap.LiveAmt * 255f, 0, 255);
                strokePaint.Color = new SKColor(229, 83, 46, ra);
                strokePaint.StrokeWidth = 1f;
                canvas.DrawCircle(p.X, p.Y, rr, strokePaint);
            }

            // Crisp vermilion square reticle
            strokePaint.Color = new SKColor(229, 83, 46, 220);
            strokePaint.StrokeWidth = 1f;
            canvas.DrawRect(p.X - 4.5f, p.Y - 4.5f, 9f, 9f, strokePaint);
            fillPaint.Color = new SKColor(229, 83, 46);
            canvas.DrawRect(p.X - 2f, p.Y - 2f, 4f, 4f, fillPaint);

            // Leader line to framed monospace callsign plate
            string text = snap.ActiveHops.Count > 1 ? $"[{i + 1:D2}] {city.Label}" : city.Label;
            float tw = MeasureTextFallbackWidth(text, callsignPaint, SkiaTextHelper.MonoFont);
            float lx0 = p.X + 5f;
            float ly0 = p.Y - 5f;
            float lx1 = p.X + 13f;
            float ly1 = p.Y - 13f;

            strokePaint.Color = new SKColor(56, 65, 68, 220);
            strokePaint.StrokeWidth = 1f;
            canvas.DrawLine(lx0, ly0, lx1, ly1, strokePaint);

            var plateRect = new SKRect(lx1, ly1 - 12f, lx1 + tw + 10f, ly1 + 4f);
            canvas.DrawRect(plateRect, plateFill);
            canvas.DrawRect(plateRect, strokePaint);
            SkiaTextHelper.DrawTextWithFallback(canvas, text, plateRect.Left + 5f, plateRect.Bottom - 4f, callsignPaint, SkiaTextHelper.MonoFont);
        }

        // 7. Ignition shockwave on connect
        if (snap.ShockA > 0.01f)
        {
            strokePaint.Color = new SKColor(229, 83, 46, (byte)Math.Clamp(snap.ShockA * 255f, 0, 255));
            strokePaint.StrokeWidth = 1.4f;
            canvas.DrawCircle(cx, cy, snap.ShockR, strokePaint);
        }
    }

    private static float MeasureTextFallbackWidth(string text, SKPaint paint, SKTypeface preferred)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        float total = 0f;
        var orig = paint.Typeface;
        try
        {
            foreach (var rune in text.EnumerateRunes())
            {
                paint.Typeface = rune.Value is ' ' or '\t'
                    ? preferred
                    : SkiaTextHelper.ResolveTypeface(rune.Value, preferred, SkiaTextHelper.UiFont);
                total += paint.MeasureText(rune.ToString());
            }
        }
        finally
        {
            paint.Typeface = orig;
        }
        return total;
    }
}
