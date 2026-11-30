namespace Tvivo.Core;

/// <summary>Value-only geometry and pointer hysteresis for shelf card expansion.</summary>
public static class CatalogCardExpansionPolicy
{
    public const double DefaultGap = 14;
    public const double MinimumOpenGridTextSlot = 150;
    public const double MinimumRealPointerMovement = 6;
    public static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan LeaveGrace = TimeSpan.FromMilliseconds(125);

    public enum ShelfDirection { Right, Left }

    public readonly record struct Widths(double Compact, double Expanded, double TextSlot, bool IsNarrow);
    public readonly record struct Point(double X, double Y);

    public static Widths GetWidths(double cardWidth, double gap, double viewportWidth)
    {
        var narrow = viewportWidth < 2 * cardWidth + gap;
        return new(cardWidth, narrow ? cardWidth : 2 * cardWidth + gap,
            narrow ? cardWidth : cardWidth + gap, narrow);
    }

    public static ShelfDirection DirectionFor(double cardLeft, double viewportRight, double expandedWidth) =>
        cardLeft + expandedWidth <= viewportRight ? ShelfDirection.Right : ShelfDirection.Left;

    public static bool HasTwoSlots(double cardWidth, double gap, double viewportWidth) =>
        viewportWidth >= 2 * cardWidth + gap;

    public static double OpenGridExtra(double cardWidth, double gap, double freeWidth, double minimumTextSlot = MinimumOpenGridTextSlot)
    {
        var extra = Math.Min(cardWidth + gap, Math.Max(0, freeWidth));
        return extra >= minimumTextSlot ? extra : 0;
    }

    public static bool SameVisualRow(double firstTop, double firstHeight, double secondTop, double secondHeight) =>
        Math.Abs(firstTop - secondTop) <= Math.Max(1, Math.Min(firstHeight, secondHeight) * 0.1);

    /// <summary>Returns true only for real movement of at least six pixels; layout re-hit events are ignored.</summary>
    public static bool IsRealMovement(Point previous, Point current, bool layoutInduced) =>
        !layoutInduced && Math.Sqrt(Math.Pow(current.X - previous.X, 2) + Math.Pow(current.Y - previous.Y, 2))
            >= MinimumRealPointerMovement;

    public static bool DwellElapsed(TimeSpan enteredAt, TimeSpan now) => now - enteredAt >= Dwell;
    public static bool LeaveGraceElapsed(TimeSpan leftAt, TimeSpan now) => now - leftAt >= LeaveGrace;
}
