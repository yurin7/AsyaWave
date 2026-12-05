using AsyaWave.Core.Compiler;
using AsyaWave.Core.Utils;
using AsyaWave.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace AsyaWave.Desktop.Controls;

/// <summary>
/// SkiaSharp GPU-accelerated UE-Blueprint Node Chain control embedded directly inside every
/// Relay (链式代理) strategy group card.
///
/// Features:
/// - Long-press (180ms) OR drag lift-off feel on hop modules (elevated floating scale + shadow + dashed placeholder slot)
///   with smooth sibling lerp displacement and live Bezier wire reflow.
/// - Unified in-window external drag API (UpdateExternalDrag / ClearExternalDrag / CommitExternalDrop)
///   supporting live nearest-gap insertion slot preview AND distinct crimson shake animation when rejected
///   (duplicate node already in chain, or non-node item like nested group / DIRECT / REJECT).
/// - 100% render-thread-safe immutable snapshot built on the UI thread inside Render(DrawingContext).
/// </summary>
public sealed class RelayBlueprintChainControl : Control
{
    public static readonly StyledProperty<GroupItemViewModel?> GroupProperty =
        AvaloniaProperty.Register<RelayBlueprintChainControl, GroupItemViewModel?>(nameof(Group));

    public event Action<RelayBlueprintChainControl, GroupItemViewModel, RelayHopViewModel, int>? HopContextRequested;

    public GroupItemViewModel? Group
    {
        get => GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    private const float PadX = 16f;
    private const float PadY = 16f;
    private const float CardW = 194f;
    private const float CardH = 62f;
    private const float AddW = 104f;
    private const float GapX = 38f;
    private const float GapY = 30f;

    private sealed class AnimatedHop
    {
        public required string NodeId;
        public float X;
        public float Y;
        public float TargetX;
        public float TargetY;
        public float PopScale = 1f;
        public bool Initialized;
    }

    private sealed record RenderHopItem(
        SKRect Rect,
        RelayHopViewModel Hop,
        int Ordinal,
        bool IsHeldPlaceholder,
        bool IsHover,
        int HoverHotspot,
        float PopScale,
        bool CanMoveLeft,
        bool CanMoveRight,
        bool InConnected,
        bool OutConnected);

    private sealed record RenderSnapshot(
        float Width,
        float Height,
        float Time,
        bool ExternalDragOver,
        bool ExternalRejected,
        string? ExternalRejectReason,
        float RejectShakePhase,
        int ExternalInsertGap,
        SKRect? ExternalSlotRect,
        SKRect AddRect,
        bool HoverAdd,
        int HopCount,
        List<(SKRect Rect, bool IsGhost)> ChainRects,
        List<RenderHopItem> Hops,
        RenderHopItem? FloatingHop);

    private readonly Dictionary<string, AnimatedHop> _animMap = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastGroupId;
    private bool _hasMountedHops;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _longPressTimer;
    private float _time;

    // Hover state
    private int _hoverHopIdx = -1;
    private int _hoverHotspot; // 0=body, 1=left, 2=right, 3=remove, 4=edit
    private bool _hoverAdd;

    // Internal long-press & drag-to-reorder state
    private int _pressHopIdx = -1;
    private Point _pressPoint;
    private bool _draggingInternal;
    private Point _dragCursor;
    private Point _dragOffset;
    private int _previewTargetIdx = -1;

    // External unified in-window drag state
    private bool _externalDragOver;
    private bool _externalRejected;
    private string? _externalRejectReason;
    private float _rejectShakePhase;
    private int _externalInsertGap = -1;

    private enum MiniActionKind
    {
        MoveLeft,
        MoveRight,
        Edit,
        Remove
    }

    static RelayBlueprintChainControl()
    {
        GroupProperty.Changed.AddClassHandler<RelayBlueprintChainControl>((ctrl, _) => ctrl.OnGroupChanged());
    }

    public RelayBlueprintChainControl()
    {
        ClipToBounds = true;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => OnTick();

        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _longPressTimer.Tick += (_, _) =>
        {
            _longPressTimer.Stop();
            if (_pressHopIdx >= 0 && !_draggingInternal && Group is not null)
            {
                _draggingInternal = true;
                Cursor = new Cursor(StandardCursorType.SizeAll);
                InvalidateVisual();
            }
        };

        ContextRequested += OnControlContextRequested;
    }

    private void OnControlContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Group is null) return;
        if (e.TryGetPosition(this, out var pos))
        {
            var (hopIdx, _, _) = HitTestPoint(pos);
            if (hopIdx >= 0 && hopIdx < Group.RelayHops.Count)
            {
                HopContextRequested?.Invoke(this, Group, Group.RelayHops[hopIdx], hopIdx);
                e.Handled = true;
            }
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_pressHopIdx >= 0)
        {
            var sv = this.FindAncestorOfType<ScrollViewer>();
            if (sv is not null && sv.ScrollBarMaximum.Y > 0.5)
            {
                double newY = DragScrollHelper.ComputeWheelScrollOffset(sv.Offset.Y, sv.ScrollBarMaximum.Y, e.Delta.Y);
                sv.Offset = new Vector(sv.Offset.X, newY);
                e.Handled = true;
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Group is { IsRelay: true }) _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        _longPressTimer.Stop();
        _pressHopIdx = -1;
        _previewTargetIdx = -1;
        _draggingInternal = false;
        ClearExternalDrag();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnGroupChanged()
    {
        var gid = Group?.Id;
        if (!string.Equals(gid, _lastGroupId, StringComparison.OrdinalIgnoreCase))
        {
            _lastGroupId = gid;
            _animMap.Clear();
            _hasMountedHops = false;
        }
        if (Group is { IsRelay: true } && VisualRoot is not null) _timer.Start();
        else _timer.Stop();
        InvalidateMeasure();
        InvalidateVisual();
    }

    // ──────────────────────────────────────────────────────────────────
    // Public API driven by MainWindow's unified tactile capsule drag engine
    // ──────────────────────────────────────────────────────────────────
    public DropCheckResult UpdateExternalDrag(Point localPos, string memberId, bool isNode)
    {
        if (Group is null)
            return new DropCheckResult(DropVerdict.Reject, "链式组无效");

        _externalDragOver = true;

        if (!isNode)
        {
            _externalRejected = true;
            _externalRejectReason = "链式代理组仅支持代理节点";
            _externalInsertGap = -1;
            InvalidateVisual();
            return new DropCheckResult(DropVerdict.Reject, _externalRejectReason);
        }

        bool duplicate = Group.RelayHops.Any(h => string.Equals(h.NodeId, memberId, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            _externalRejected = true;
            _externalRejectReason = $"「{Group.Name}」中已有此节点";
            _externalInsertGap = -1;
            InvalidateVisual();
            return new DropCheckResult(DropVerdict.Reject, _externalRejectReason);
        }

        _externalRejected = false;
        _externalRejectReason = null;

        var hops = Group.RelayHops;
        int cols = ColumnsForWidth(Math.Max(260, Bounds.Width));
        int gap = hops.Count;
        float bestDist = float.MaxValue;

        for (int i = 0; i < hops.Count; i++)
        {
            int row = i / cols;
            int col = i % cols;
            float rx = PadX + col * (CardW + GapX) + CardW * 0.5f;
            float ry = PadY + row * (CardH + GapY) + CardH * 0.5f;
            float dx = (float)localPos.X - rx;
            float dy = (float)localPos.Y - ry;
            float d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                gap = (float)localPos.X < rx ? i : i + 1;
            }
        }

        if (_externalInsertGap != gap)
        {
            _externalInsertGap = gap;
            InvalidateMeasure();
        }
        InvalidateVisual();
        return new DropCheckResult(DropVerdict.Accept, $"插入「{Group.Name}」第 {gap + 1:D2} 阶");
    }

    public int ConsumeExternalInsertGap()
    {
        int gap = _externalInsertGap;
        ClearExternalDrag();
        return gap;
    }

    public void ClearExternalDrag()
    {
        if (!_externalDragOver && !_externalRejected) return;
        _externalDragOver = false;
        _externalRejected = false;
        _externalRejectReason = null;
        _externalInsertGap = -1;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private int ColumnsForWidth(double width)
    {
        double usable = Math.Max(CardW, width - PadX * 2);
        return Math.Max(1, (int)Math.Floor((usable + GapX) / (CardW + GapX)));
    }

    private List<RelayHopViewModel> GetDisplayOrder()
    {
        var hops = Group?.RelayHops;
        if (hops is null || hops.Count == 0) return [];
        var list = hops.ToList();
        if (_draggingInternal && _pressHopIdx >= 0 && _pressHopIdx < list.Count &&
            _previewTargetIdx >= 0 && _previewTargetIdx < list.Count && _previewTargetIdx != _pressHopIdx)
        {
            var moved = list[_pressHopIdx];
            list.RemoveAt(_pressHopIdx);
            list.Insert(_previewTargetIdx, moved);
        }
        return list;
    }

    private (List<SKRect> HopRects, SKRect AddRect, SKRect? ExternalSlotRect, float TotalHeight) ComputeLayout(double width)
    {
        var hops = GetDisplayOrder();
        int cols = ColumnsForWidth(width);

        bool showExtSlot = _externalDragOver && !_externalRejected && _externalInsertGap >= 0;
        int extGap = showExtSlot ? Math.Clamp(_externalInsertGap, 0, hops.Count) : -1;

        var hopRects = new List<SKRect>(hops.Count);
        SKRect? extSlotRect = null;

        int slotIndex = 0;
        SKRect SlotRect(int idx, float itemW)
        {
            int row = idx / cols;
            int col = idx % cols;
            float x = PadX + col * (CardW + GapX);
            float y = PadY + row * (CardH + GapY);
            return new SKRect(x, y, x + itemW, y + CardH);
        }

        for (int i = 0; i <= hops.Count; i++)
        {
            if (showExtSlot && i == extGap)
                extSlotRect = SlotRect(slotIndex++, CardW);
            if (i < hops.Count)
                hopRects.Add(SlotRect(slotIndex++, CardW));
        }

        var addRect = SlotRect(slotIndex, AddW);
        float bottom = addRect.Bottom + PadY;
        if (hops.Count < 2) bottom += 24f;

        return (hopRects, addRect, extSlotRect, MathF.Max(104f, bottom));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width < 260 ? 680 : availableSize.Width;
        var (_, _, _, h) = ComputeLayout(w);
        return new Size(w, h);
    }

    private void OnTick()
    {
        if (!IsEffectivelyVisible || Group is not { IsRelay: true }) return;
        _time += 0.016f;
        if (_rejectShakePhase > 0.01f)
            _rejectShakePhase = MathF.Max(0f, _rejectShakePhase - 0.055f);

        var hops = GetDisplayOrder();
        var (rects, _, _, _) = ComputeLayout(Math.Max(260, Bounds.Width));

        var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hops.Count && i < rects.Count; i++)
        {
            var id = hops[i].NodeId;
            activeIds.Add(id);
            if (!_animMap.TryGetValue(id, out var anim))
            {
                anim = new AnimatedHop
                {
                    NodeId = id,
                    X = rects[i].Left,
                    Y = rects[i].Top,
                    TargetX = rects[i].Left,
                    TargetY = rects[i].Top,
                    PopScale = _hasMountedHops ? 0.88f : 1f,
                    Initialized = true
                };
                _animMap[id] = anim;
            }
            else
            {
                anim.TargetX = rects[i].Left;
                anim.TargetY = rects[i].Top;
                anim.PopScale += (1f - anim.PopScale) * 0.22f;
                if (MathF.Abs(1f - anim.PopScale) < 0.002f) anim.PopScale = 1f;

                if (!anim.Initialized)
                {
                    anim.X = anim.TargetX;
                    anim.Y = anim.TargetY;
                    anim.Initialized = true;
                }
                else
                {
                    anim.X += (anim.TargetX - anim.X) * 0.24f;
                    anim.Y += (anim.TargetY - anim.Y) * 0.24f;
                    if (MathF.Abs(anim.TargetX - anim.X) < 0.3f) anim.X = anim.TargetX;
                    if (MathF.Abs(anim.TargetY - anim.Y) < 0.3f) anim.Y = anim.TargetY;
                }
            }
        }
        if (hops.Count > 0) _hasMountedHops = true;

        var stale = _animMap.Keys.Where(k => !activeIds.Contains(k)).ToList();
        foreach (var k in stale) _animMap.Remove(k);

        InvalidateVisual();
    }

    private SKRect GetVisualRect(int index, List<RelayHopViewModel> hops, List<SKRect> layoutRects)
    {
        if (index < hops.Count && _animMap.TryGetValue(hops[index].NodeId, out var a) && a.Initialized)
            return new SKRect(a.X, a.Y, a.X + CardW, a.Y + CardH);
        return layoutRects[index];
    }

    private static (SKRect LeftBtn, SKRect RightBtn, SKRect EditBtn, SKRect RemoveBtn) GetHotspots(SKRect card)
    {
        float y = card.Top + 6f;
        float s = 18f;
        var rm = new SKRect(card.Right - 22f, y, card.Right - 4f, y + s);
        var ed = new SKRect(rm.Left - 20f, y, rm.Left - 2f, y + s);
        var rt = new SKRect(ed.Left - 20f, y, ed.Left - 2f, y + s);
        var lt = new SKRect(rt.Left - 20f, y, rt.Left - 2f, y + s);
        return (lt, rt, ed, rm);
    }

    private (int HopIdx, int Hotspot, bool OnAdd) HitTestPoint(Point p)
    {
        var hops = GetDisplayOrder();
        var (rects, addRect, _, _) = ComputeLayout(Math.Max(260, Bounds.Width));
        float px = (float)p.X, py = (float)p.Y;

        for (int i = hops.Count - 1; i >= 0; i--)
        {
            var r = GetVisualRect(i, hops, rects);
            if (!r.Contains(px, py)) continue;
            var (lt, rt, ed, rm) = GetHotspots(r);
            if (rm.Contains(px, py)) return (i, 3, false);
            if (ed.Contains(px, py)) return (i, 4, false);
            if (i < hops.Count - 1 && rt.Contains(px, py)) return (i, 2, false);
            if (i > 0 && lt.Contains(px, py)) return (i, 1, false);
            return (i, 0, false);
        }

        if (addRect.Contains(px, py)) return (-1, 0, true);
        return (-1, 0, false);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Group is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(this);
        var (hopIdx, hotspot, onAdd) = HitTestPoint(pos);

        if (onAdd)
        {
            Group.AddMemberCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (hopIdx >= 0 && hopIdx < Group.RelayHops.Count)
        {
            var hop = Group.RelayHops[hopIdx];
            if (hotspot == 3) { Group.RemoveMemberCommand.Execute(hop.NodeId); e.Handled = true; return; }
            if (hotspot == 4) { Group.OpenNodeCommand.Execute(hop.NodeId); e.Handled = true; return; }
            if (hotspot == 1 && hopIdx > 0) { Group.MoveRelayHop(hopIdx, hopIdx - 1); e.Handled = true; return; }
            if (hotspot == 2 && hopIdx < Group.RelayHops.Count - 1) { Group.MoveRelayHop(hopIdx, hopIdx + 1); e.Handled = true; return; }

            var (rects, _, _, _) = ComputeLayout(Math.Max(260, Bounds.Width));
            var r = GetVisualRect(hopIdx, Group.RelayHops.ToList(), rects);
            _pressHopIdx = hopIdx;
            _previewTargetIdx = hopIdx;
            _pressPoint = pos;
            _dragCursor = pos;
            _dragOffset = new Point(pos.X - r.Left, pos.Y - r.Top);
            _draggingInternal = false;
            _longPressTimer.Start();
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_pressHopIdx >= 0 && Group is not null)
        {
            _dragCursor = pos;
            double dist = Math.Sqrt(Math.Pow(pos.X - _pressPoint.X, 2) + Math.Pow(pos.Y - _pressPoint.Y, 2));
            if (!_draggingInternal && dist > 6)
            {
                _longPressTimer.Stop();
                _draggingInternal = true;
            }

            if (_draggingInternal)
            {
                var (rects, _, _, _) = ComputeLayout(Math.Max(260, Bounds.Width));
                int bestIdx = _previewTargetIdx;
                float bestDist = float.MaxValue;
                float cx = (float)(pos.X - _dragOffset.X + CardW * 0.5);
                float cy = (float)(pos.Y - _dragOffset.Y + CardH * 0.5);
                for (int i = 0; i < rects.Count; i++)
                {
                    float dx = cx - rects[i].MidX;
                    float dy = cy - rects[i].MidY;
                    float d = dx * dx + dy * dy;
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = i;
                    }
                }
                if (bestIdx >= 0 && bestIdx < Group.RelayHops.Count)
                    _previewTargetIdx = bestIdx;

                Cursor = new Cursor(StandardCursorType.SizeAll);
                InvalidateVisual();
                return;
            }
        }

        var (hopIdx, hotspot, onAdd) = HitTestPoint(pos);
        if (hopIdx != _hoverHopIdx || hotspot != _hoverHotspot || onAdd != _hoverAdd)
        {
            _hoverHopIdx = hopIdx;
            _hoverHotspot = hotspot;
            _hoverAdd = onAdd;
            Cursor = (hopIdx >= 0 || onAdd) ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _longPressTimer.Stop();
        if (_pressHopIdx >= 0 && Group is not null)
        {
            int from = _pressHopIdx;
            int to = _previewTargetIdx;
            bool wasDrag = _draggingInternal;

            _pressHopIdx = -1;
            _previewTargetIdx = -1;
            _draggingInternal = false;
            e.Pointer.Capture(null);
            Cursor = Cursor.Default;

            if (wasDrag)
            {
                if (to >= 0 && to != from && to < Group.RelayHops.Count)
                    Group.MoveRelayHop(from, to);
            }
            else if (from >= 0 && from < Group.RelayHops.Count)
            {
                Group.OpenNodeCommand.Execute(Group.RelayHops[from].NodeId);
            }
            InvalidateVisual();
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _longPressTimer.Stop();
        _pressHopIdx = -1;
        _previewTargetIdx = -1;
        _draggingInternal = false;
        Cursor = Cursor.Default;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_draggingInternal)
        {
            _hoverHopIdx = -1;
            _hoverHotspot = 0;
            _hoverAdd = false;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 1 || bounds.Height <= 1 || Group is null) return;

        float w = (float)bounds.Width;
        float h = (float)bounds.Height;
        var hops = GetDisplayOrder();
        var (layoutRects, addRect, extSlotRect, _) = ComputeLayout(w);

        string? draggedId = (_draggingInternal && _pressHopIdx >= 0 && _pressHopIdx < Group.RelayHops.Count)
            ? Group.RelayHops[_pressHopIdx].NodeId
            : null;

        bool showExt = extSlotRect.HasValue;
        int extGap = showExt ? Math.Clamp(_externalInsertGap, 0, hops.Count) : -1;

        var chainRects = new List<(SKRect Rect, bool IsGhost)>();
        for (int i = 0; i <= hops.Count; i++)
        {
            if (showExt && i == extGap)
                chainRects.Add((extSlotRect!.Value, true));
            if (i < hops.Count)
            {
                var r = GetVisualRect(i, hops, layoutRects);
                bool isHeld = draggedId is not null && string.Equals(hops[i].NodeId, draggedId, StringComparison.OrdinalIgnoreCase);
                chainRects.Add((r, isHeld));
            }
        }

        var renderHops = new List<RenderHopItem>(hops.Count);
        RenderHopItem? floating = null;

        for (int i = 0; i < hops.Count; i++)
        {
            var hop = hops[i];
            var rect = GetVisualRect(i, hops, layoutRects);
            int displayOrdinal = (showExt && i >= extGap) ? i + 2 : i + 1;
            bool isHeld = draggedId is not null && string.Equals(hop.NodeId, draggedId, StringComparison.OrdinalIgnoreCase);
            bool isHov = !_draggingInternal && _hoverHopIdx == i;
            bool inConn = i > 0 || (showExt && extGap == 0);
            bool outConn = i < hops.Count - 1 || (showExt && extGap > i);
            float pop = _animMap.TryGetValue(hop.NodeId, out var a) ? a.PopScale : 1f;

            renderHops.Add(new RenderHopItem(
                rect, hop, displayOrdinal, isHeld, isHov, isHov ? _hoverHotspot : 0,
                pop, i > 0, i < hops.Count - 1, inConn, outConn));

            if (isHeld)
            {
                float fx = (float)(_dragCursor.X - _dragOffset.X);
                float fy = (float)(_dragCursor.Y - _dragOffset.Y);
                floating = new RenderHopItem(
                    new SKRect(fx, fy, fx + CardW, fy + CardH),
                    hop, _previewTargetIdx + 1, false, true, 0, 1.05f, false, false, true, true);
            }
        }

        var snapshot = new RenderSnapshot(
            w, h, _time, _externalDragOver, _externalRejected, _externalRejectReason, _rejectShakePhase,
            extGap, extSlotRect, addRect, _hoverAdd, hops.Count, chainRects, renderHops, floating);

        context.Custom(new BlueprintDrawOp(bounds, snapshot));
    }

    private sealed class BlueprintDrawOp(Rect bounds, RenderSnapshot snap) : ICustomDrawOperation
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

    private static void DrawSkia(SKCanvas canvas, RenderSnapshot snap)
    {
        float w = snap.Width;
        float h = snap.Height;

        canvas.Save();
        // Horizontal shake impulse when an invalid / duplicate capsule hovers over this Relay chain!
        if (snap.RejectShakePhase > 0.01f)
        {
            float shakeX = MathF.Sin(snap.RejectShakePhase * MathF.PI * 5f) * 5.5f * snap.RejectShakePhase;
            canvas.Translate(shakeX, 0f);
        }

        // 1. Blueprint Bay Background (Mineral Obsidian + 16px schematic dot-matrix grid + corner L-marks)
        var bgCol = snap.ExternalRejected
            ? new SKColor(34, 18, 19)
            : (snap.ExternalDragOver ? new SKColor(17, 27, 23) : new SKColor(16, 19, 20));
        using var bgPaint = new SKPaint { Color = bgCol };
        canvas.DrawRect(0, 0, w, h, bgPaint);

        using (var gridDotPaint = new SKPaint { Color = new SKColor(221, 217, 206, 16), IsAntialias = false })
        {
            for (float gx = 16f; gx < w - 8f; gx += 16f)
            {
                for (float gy = 16f; gy < h - 8f; gy += 16f)
                    canvas.DrawRect(gx, gy, 1f, 1f, gridDotPaint);
            }
        }

        using var borderPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = snap.ExternalDragOver ? 1.4f : 1f,
            Color = snap.ExternalRejected
                ? new SKColor(210, 70, 66, 190)
                : (snap.ExternalDragOver ? new SKColor(103, 168, 133, 200) : new SKColor(36, 42, 44))
        };
        canvas.DrawRect(0.5f, 0.5f, w - 1f, h - 1f, borderPaint);

        // 4-corner schematic registration L-marks
        borderPaint.StrokeWidth = 1f;
        borderPaint.Color = snap.ExternalRejected
            ? new SKColor(210, 70, 66, 220)
            : (snap.ExternalDragOver ? new SKColor(103, 168, 133, 220) : new SKColor(56, 65, 68, 180));
        const float cm = 8f;
        canvas.DrawLine(4f, 4f, 4f + cm, 4f, borderPaint);
        canvas.DrawLine(4f, 4f, 4f, 4f + cm, borderPaint);
        canvas.DrawLine(w - 4f, 4f, w - 4f - cm, 4f, borderPaint);
        canvas.DrawLine(w - 4f, 4f, w - 4f, 4f + cm, borderPaint);
        canvas.DrawLine(4f, h - 4f, 4f + cm, h - 4f, borderPaint);
        canvas.DrawLine(4f, h - 4f, 4f, h - 4f - cm, borderPaint);
        canvas.DrawLine(w - 4f, h - 4f, w - 4f - cm, h - 4f, borderPaint);
        canvas.DrawLine(w - 4f, h - 4f, w - 4f, h - 4f - cm, borderPaint);

        // 2. Coaxial Sheathed Bezier Cables connecting chain[i].OutPin -> chain[i+1].InPin
        using var wirePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeCap = SKStrokeCap.Butt };
        for (int i = 0; i < snap.ChainRects.Count - 1; i++)
        {
            var from = snap.ChainRects[i].Rect;
            var to = snap.ChainRects[i + 1].Rect;
            var start = new SKPoint(from.Right, from.MidY);
            var end = new SKPoint(to.Left, to.MidY);

            using var path = BuildBlueprintWirePath(start, end, from, to);

            // Crisp dark outer coaxial sheath (zero blurry alpha glow)
            wirePaint.Shader = null;
            wirePaint.PathEffect = null;
            wirePaint.Color = new SKColor(9, 11, 12);
            wirePaint.StrokeWidth = 3.6f;
            canvas.DrawPath(path, wirePaint);

            using (var grad = SKShader.CreateLinearGradient(
                start, end,
                [new SKColor(207, 160, 82, 225), new SKColor(229, 83, 46, 240)],
                null, SKShaderTileMode.Clamp))
            {
                wirePaint.Shader = grad;
                wirePaint.StrokeWidth = 1.7f;
                canvas.DrawPath(path, wirePaint);
                wirePaint.Shader = null;
            }

            using var measure = new SKPathMeasure(path, false);
            float len = measure.Length;
            if (len > 10f)
            {
                float t = (snap.Time * 0.52f + i * 0.27f) % 1f;
                float segStart = MathF.Max(0f, (t - 0.14f) * len);
                float segEnd = t * len;
                using var pulsePath = new SKPath();
                if (measure.GetSegment(segStart, segEnd, pulsePath, true))
                {
                    wirePaint.Color = new SKColor(241, 237, 226, 230);
                    wirePaint.StrokeWidth = 2.2f;
                    canvas.DrawPath(pulsePath, wirePaint);
                }
            }
        }

        // Animated dashed guide wire from last hop -> [+ 加一阶]
        if (snap.ChainRects.Count > 0)
        {
            var last = snap.ChainRects[^1].Rect;
            var s = new SKPoint(last.Right, last.MidY);
            var ePt = new SKPoint(snap.AddRect.Left, snap.AddRect.MidY);
            using var guide = BuildBlueprintWirePath(s, ePt, last, snap.AddRect);
            using var dash = SKPathEffect.CreateDash([4f, 4f], -snap.Time * 14f);
            wirePaint.Color = new SKColor(221, 217, 206, snap.HoverAdd ? (byte)165 : (byte)54);
            wirePaint.StrokeWidth = 1.1f;
            wirePaint.PathEffect = dash;
            canvas.DrawPath(guide, wirePaint);
            wirePaint.PathEffect = null;
        }

        // 3. External Insertion Slot Preview (marching phosphor-green accept slot!)
        if (snap.ExternalSlotRect.HasValue)
            DrawDashedSlot(canvas, snap.ExternalSlotRect.Value, $"插入第 {snap.ExternalInsertGap + 1:D2} 阶", snap.Time, isAccept: true);

        // 4. Each Hop Blueprint Module (or dashed placeholder while lifted!)
        foreach (var item in snap.Hops)
        {
            if (item.IsHeldPlaceholder)
                DrawDashedSlot(canvas, item.Rect, $"移至第 {item.Ordinal:D2} 阶", snap.Time, isAccept: false);
            else
                DrawHopModule(canvas, item, elevated: false, snap.Time);
        }

        // 5. Trailing [+ 加一阶] slot
        DrawAddSlot(canvas, snap.AddRect, snap.HoverAdd, snap.Time);

        // 6. < 2 hops hint
        if (snap.HopCount < 2)
        {
            using var hintPaint = new SKPaint { Color = new SKColor(140, 147, 146), IsAntialias = true, Typeface = SkiaTextHelper.UiFont, TextSize = 11.5f, TextAlign = SKTextAlign.Left };
            SkiaTextHelper.DrawTextWithFallback(canvas, "链式代理至少需要 2 个节点：从左侧拖入节点，或点击「+ 加一阶」", PadX, h - 9f, hintPaint, SkiaTextHelper.UiFont);
        }

        // 7. Floating lifted dragged hop module on top (with subtle tilt & neutral shadow!)
        if (snap.FloatingHop is not null)
            DrawHopModule(canvas, snap.FloatingHop, elevated: true, snap.Time);

        canvas.Restore();
    }

    private static SKPath BuildBlueprintWirePath(SKPoint start, SKPoint end, SKRect fromRect, SKRect toRect)
    {
        var path = new SKPath();
        path.MoveTo(start);

        if (end.X >= start.X - 4f && MathF.Abs(end.Y - start.Y) < CardH * 0.6f)
        {
            float bend = MathF.Max(22f, (end.X - start.X) * 0.55f);
            path.CubicTo(start.X + bend, start.Y, end.X - bend, end.Y, end.X, end.Y);
        }
        else
        {
            float laneY = (fromRect.Bottom + toRect.Top) * 0.5f;
            float r = 14f;
            path.CubicTo(start.X + r, start.Y, start.X + r, laneY, start.X, laneY);
            path.LineTo(end.X, laneY);
            path.CubicTo(end.X - r, laneY, end.X - r, end.Y, end.X, end.Y);
        }
        return path;
    }

    private static SKPath BuildChamferPath(SKRect r, float cut = 7f)
    {
        var p = new SKPath();
        p.MoveTo(r.Left, r.Top);
        p.LineTo(r.Right - cut, r.Top);
        p.LineTo(r.Right, r.Top + cut);
        p.LineTo(r.Right, r.Bottom);
        p.LineTo(r.Left, r.Bottom);
        p.Close();
        return p;
    }

    private static void DrawHopModule(SKCanvas canvas, RenderHopItem item, bool elevated, float time)
    {
        var rect = item.Rect;
        var hop = item.Hop;

        canvas.Save();
        float scale = elevated ? 1.04f : (item.IsHover ? item.PopScale * 1.012f : item.PopScale);
        if (MathF.Abs(scale - 1f) > 0.001f || elevated)
        {
            canvas.Translate(rect.MidX, rect.MidY);
            if (elevated) canvas.RotateDegrees(-1.2f);
            canvas.Scale(scale, scale);
            canvas.Translate(-rect.MidX, -rect.MidY);
        }

        using var shape = BuildChamferPath(rect, 7f);

        if (elevated)
        {
            using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 12f);
            using var shadowPaint = new SKPaint { Color = new SKColor(0, 0, 0, 200), MaskFilter = blur };
            canvas.DrawPath(shape, shadowPaint);
        }

        var fillCol = elevated
            ? new SKColor(36, 42, 44)
            : (item.IsHover ? new SKColor(30, 35, 37) : new SKColor(23, 27, 28));

        using var fillPaint = new SKPaint { Color = fillCol, IsAntialias = true };
        canvas.DrawPath(shape, fillPaint);

        float pulseAlpha = 140f + 95f * (0.5f + 0.5f * MathF.Sin(time * 6.5f));
        var borderCol = elevated
            ? new SKColor(229, 83, 46)
            : hop.IsTesting
                ? new SKColor(122, 163, 173, (byte)pulseAlpha)
                : (item.IsHover ? new SKColor(91, 99, 100) : new SKColor(42, 49, 52));

        using var strokePaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = elevated ? 1.5f : (hop.IsTesting ? 1.35f : 1f),
            Color = borderCol,
            IsAntialias = true
        };
        canvas.DrawPath(shape, strokePaint);

        // Top-left solid vermilion ordinal stencil stamp [01]
        var badgeRect = new SKRect(rect.Left + 9f, rect.Top + 8f, rect.Left + 31f, rect.Top + 22f);
        using var badgeBg = new SKPaint { Color = new SKColor(229, 83, 46) };
        canvas.DrawRect(badgeRect, badgeBg);

        using var badgeTextPaint = new SKPaint { Color = new SKColor(13, 15, 16), IsAntialias = true, Typeface = SkiaTextHelper.MonoFont, TextSize = 9.5f, TextAlign = SKTextAlign.Center };
        SkiaTextHelper.DrawTextWithFallback(canvas, $"{item.Ordinal:D2}", badgeRect.MidX, badgeRect.MidY + 3.2f, badgeTextPaint, SkiaTextHelper.MonoFont);

        using var protoPaint = new SKPaint { Color = new SKColor(207, 160, 82), IsAntialias = true, Typeface = SkiaTextHelper.MonoFont, TextSize = 9.5f, TextAlign = SKTextAlign.Left };
        SkiaTextHelper.DrawTextWithFallback(canvas, hop.ProtocolBadge, badgeRect.Right + 6f, rect.Top + 18.5f, protoPaint, SkiaTextHelper.MonoFont);

        if (item.IsHover && !elevated)
        {
            var (lt, rt, ed, rm) = GetHotspots(rect);
            DrawMiniAction(canvas, rm, MiniActionKind.Remove, item.HoverHotspot == 3, danger: true);
            DrawMiniAction(canvas, ed, MiniActionKind.Edit, item.HoverHotspot == 4, danger: false);
            if (item.CanMoveRight) DrawMiniAction(canvas, rt, MiniActionKind.MoveRight, item.HoverHotspot == 2, danger: false);
            if (item.CanMoveLeft) DrawMiniAction(canvas, lt, MiniActionKind.MoveLeft, item.HoverHotspot == 1, danger: false);
        }
        else if (hop.IsTesting)
        {
            int dotCount = ((int)(time * 3.5f) % 3) + 1;
            var testingLabel = "测速中" + new string('.', dotCount);
            using var latPaint = new SKPaint
            {
                Color = new SKColor(122, 163, 173, (byte)pulseAlpha),
                IsAntialias = true,
                Typeface = SkiaTextHelper.UiFont,
                TextSize = 9.5f,
                TextAlign = SKTextAlign.Right
            };
            SkiaTextHelper.DrawTextWithFallback(canvas, testingLabel, rect.Right - 12f, rect.Top + 18.5f, latPaint, SkiaTextHelper.UiFont);
        }
        else if (hop.IsTimeout)
        {
            using var latPaint = new SKPaint
            {
                Color = new SKColor(210, 70, 66),
                IsAntialias = true,
                Typeface = SkiaTextHelper.UiFont,
                TextSize = 9.5f,
                TextAlign = SKTextAlign.Right
            };
            SkiaTextHelper.DrawTextWithFallback(canvas, "超时", rect.Right - 12f, rect.Top + 18.5f, latPaint, SkiaTextHelper.UiFont);
        }
        else if (!string.IsNullOrEmpty(hop.LatencyText))
        {
            using var latPaint = new SKPaint { Color = new SKColor(140, 147, 146), IsAntialias = true, Typeface = SkiaTextHelper.MonoFont, TextSize = 9.5f, TextAlign = SKTextAlign.Right };
            SkiaTextHelper.DrawTextWithFallback(canvas, hop.LatencyText, rect.Right - 12f, rect.Top + 18.5f, latPaint, SkiaTextHelper.MonoFont);
        }

        canvas.Save();
        canvas.ClipRect(new SKRect(rect.Left + 9f, rect.Top + 26f, rect.Right - 10f, rect.Bottom - 6f));
        using var namePaint = new SKPaint { Color = new SKColor(221, 217, 206), IsAntialias = true, Typeface = SkiaTextHelper.UiFont, TextSize = 12.5f, TextAlign = SKTextAlign.Left };
        SkiaTextHelper.DrawTextWithFallback(canvas, hop.Name, rect.Left + 9f, rect.Top + 45f, namePaint, SkiaTextHelper.UiFont);
        canvas.Restore();

        float pinR = item.IsHover ? 4.8f : 4.0f;
        DrawBlueprintPin(canvas, new SKPoint(rect.Left, rect.MidY), item.InConnected, new SKColor(207, 160, 82), pinR);
        DrawBlueprintPin(canvas, new SKPoint(rect.Right, rect.MidY), item.OutConnected, new SKColor(229, 83, 46), pinR);

        canvas.Restore();
    }

    private static void DrawMiniAction(SKCanvas canvas, SKRect r, MiniActionKind kind, bool hot, bool danger)
    {
        if (hot)
        {
            using var bg = new SKPaint { Color = danger ? new SKColor(229, 83, 46, 56) : new SKColor(221, 217, 206, 28) };
            canvas.DrawRect(r, bg);
        }

        using var stroke = new SKPaint
        {
            Color = hot ? (danger ? new SKColor(229, 83, 46) : new SKColor(241, 237, 226)) : new SKColor(140, 147, 146),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.35f,
            StrokeCap = SKStrokeCap.Square,
            StrokeJoin = SKStrokeJoin.Miter,
            IsAntialias = true
        };

        float cx = r.MidX;
        float cy = r.MidY;
        switch (kind)
        {
            case MiniActionKind.Remove:
                canvas.DrawLine(cx - 3.3f, cy - 3.3f, cx + 3.3f, cy + 3.3f, stroke);
                canvas.DrawLine(cx + 3.3f, cy - 3.3f, cx - 3.3f, cy + 3.3f, stroke);
                break;

            case MiniActionKind.MoveLeft:
                canvas.DrawLine(cx + 3.8f, cy, cx - 3.6f, cy, stroke);
                canvas.DrawLine(cx - 0.6f, cy - 3.0f, cx - 3.8f, cy, stroke);
                canvas.DrawLine(cx - 0.6f, cy + 3.0f, cx - 3.8f, cy, stroke);
                break;

            case MiniActionKind.MoveRight:
                canvas.DrawLine(cx - 3.8f, cy, cx + 3.6f, cy, stroke);
                canvas.DrawLine(cx + 0.6f, cy - 3.0f, cx + 3.8f, cy, stroke);
                canvas.DrawLine(cx + 0.6f, cy + 3.0f, cx + 3.8f, cy, stroke);
                break;

            case MiniActionKind.Edit:
                using (var pencil = new SKPath())
                {
                    pencil.MoveTo(cx - 3.6f, cy + 3.6f);
                    pencil.LineTo(cx - 3.1f, cy + 1.1f);
                    pencil.LineTo(cx + 2.0f, cy - 4.0f);
                    pencil.LineTo(cx + 4.0f, cy - 2.0f);
                    pencil.LineTo(cx - 1.1f, cy + 3.1f);
                    pencil.Close();
                    canvas.DrawPath(pencil, stroke);
                }
                break;
        }
    }

    private static void DrawBlueprintPin(SKCanvas canvas, SKPoint center, bool lit, SKColor color, float r)
    {
        using var fill = new SKPaint { Color = lit ? color : new SKColor(16, 19, 20), IsAntialias = true };
        using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = color, IsAntialias = true };
        canvas.DrawCircle(center, r, fill);
        canvas.DrawCircle(center, r, stroke);
    }

    private static void DrawDashedSlot(SKCanvas canvas, SKRect r, string label, float time, bool isAccept)
    {
        var accent = isAccept ? new SKColor(103, 168, 133) : new SKColor(229, 83, 46);
        using var fill = new SKPaint { Color = accent.WithAlpha(24) };
        canvas.DrawRect(r, fill);

        using var dash = SKPathEffect.CreateDash([5f, 4f], -time * 22f);
        using var stroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f,
            Color = accent.WithAlpha(220),
            PathEffect = dash
        };
        canvas.DrawRect(r, stroke);

        using var tp = new SKPaint { Color = accent, IsAntialias = true, Typeface = SkiaTextHelper.UiFont, TextSize = 10.5f, TextAlign = SKTextAlign.Center };
        SkiaTextHelper.DrawTextWithFallback(canvas, label, r.MidX, r.MidY + 3.8f, tp, SkiaTextHelper.UiFont);
    }

    private static void DrawAddSlot(SKCanvas canvas, SKRect r, bool hover, float time)
    {
        using var shape = BuildChamferPath(r, 7f);
        using var fill = new SKPaint { Color = hover ? new SKColor(229, 83, 46, 36) : new SKColor(20, 24, 25, 230), IsAntialias = true };
        canvas.DrawPath(shape, fill);

        using var dash = hover ? null : SKPathEffect.CreateDash([4f, 4f], -time * 10f);
        using var stroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = hover ? 1.4f : 1.1f,
            Color = hover ? new SKColor(229, 83, 46) : new SKColor(56, 65, 68),
            PathEffect = dash,
            IsAntialias = true
        };
        canvas.DrawPath(shape, stroke);

        using var tp = new SKPaint { Color = hover ? new SKColor(241, 237, 226) : new SKColor(140, 147, 146), IsAntialias = true, Typeface = SkiaTextHelper.UiFont, TextSize = 12f, TextAlign = SKTextAlign.Center };
        SkiaTextHelper.DrawTextWithFallback(canvas, "+ 加一阶", r.MidX, r.MidY + 4.2f, tp, SkiaTextHelper.UiFont);
    }
}
