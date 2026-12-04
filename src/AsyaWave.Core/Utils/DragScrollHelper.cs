namespace AsyaWave.Core.Utils;

/// <summary>
/// Pure geometry helpers for wheel scrolling and edge auto-scrolling during tactile drag-and-drop.
/// </summary>
public static class DragScrollHelper
{
    public static double ComputeWheelScrollOffset(
        double currentOffset,
        double maxOffset,
        double wheelDeltaY,
        double stepPixels = 84.0)
    {
        if (maxOffset <= 0.0)
            return 0.0;

        return Math.Clamp(currentOffset - wheelDeltaY * stepPixels, 0.0, maxOffset);
    }

    public static double ComputeEdgeAutoScrollDelta(
        double localY,
        double viewportHeight,
        double edgeZonePx = 64.0,
        double minSpeedPx = 3.0,
        double maxSpeedPx = 18.0)
    {
        if (viewportHeight <= 0.0 || edgeZonePx <= 0.0)
            return 0.0;

        double zone = Math.Min(edgeZonePx, viewportHeight * 0.35);
        if (localY < zone)
        {
            double t = Math.Clamp((zone - localY) / zone, 0.0, 1.0);
            return -(minSpeedPx + (maxSpeedPx - minSpeedPx) * t * t);
        }

        if (localY > viewportHeight - zone)
        {
            double t = Math.Clamp((localY - (viewportHeight - zone)) / zone, 0.0, 1.0);
            return minSpeedPx + (maxSpeedPx - minSpeedPx) * t * t;
        }

        return 0.0;
    }
}
