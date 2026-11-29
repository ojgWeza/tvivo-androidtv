using Tvivo.Core;
using Xunit;

namespace Tvivo.Core.Tests;

public sealed class CatalogCardExpansionPolicyTests
{
    [Fact]
    public void Computes_two_slot_width_and_text_slot()
    {
        var widths = CatalogCardExpansionPolicy.GetWidths(190, 14, 900);
        Assert.Equal(190, widths.Compact);
        Assert.Equal(394, widths.Expanded);
        Assert.Equal(204, widths.TextSlot);
        Assert.False(widths.IsNarrow);
    }

    [Fact]
    public void Uses_left_face_at_right_edge_and_right_elsewhere()
    {
        Assert.Equal(CatalogCardExpansionPolicy.ShelfDirection.Right,
            CatalogCardExpansionPolicy.DirectionFor(300, 900, 394));
        Assert.Equal(CatalogCardExpansionPolicy.ShelfDirection.Left,
            CatalogCardExpansionPolicy.DirectionFor(600, 900, 394));
        Assert.Equal(CatalogCardExpansionPolicy.ShelfDirection.Right,
            CatalogCardExpansionPolicy.DirectionFor(500, 900, 394));
    }

    [Fact]
    public void Narrow_viewport_is_detected_without_creating_two_slot_width()
    {
        var widths = CatalogCardExpansionPolicy.GetWidths(190, 14, 380);
        Assert.True(widths.IsNarrow);
        Assert.Equal(190, widths.Expanded);
        Assert.Equal(190, widths.TextSlot);
        Assert.False(CatalogCardExpansionPolicy.HasTwoSlots(190, 14, 380));
        Assert.True(CatalogCardExpansionPolicy.HasTwoSlots(190, 14, 394));
    }

    [Fact]
    public void Dwell_leave_grace_and_pointer_hysteresis_have_expected_thresholds()
    {
        Assert.False(CatalogCardExpansionPolicy.DwellElapsed(TimeSpan.Zero, TimeSpan.FromMilliseconds(299)));
        Assert.True(CatalogCardExpansionPolicy.DwellElapsed(TimeSpan.Zero, TimeSpan.FromMilliseconds(300)));
        Assert.False(CatalogCardExpansionPolicy.LeaveGraceElapsed(TimeSpan.Zero, TimeSpan.FromMilliseconds(124)));
        Assert.True(CatalogCardExpansionPolicy.LeaveGraceElapsed(TimeSpan.Zero, TimeSpan.FromMilliseconds(125)));
        Assert.False(CatalogCardExpansionPolicy.IsRealMovement(new(0, 0), new(5.9, 0), false));
        Assert.True(CatalogCardExpansionPolicy.IsRealMovement(new(0, 0), new(6, 0), false));
        Assert.False(CatalogCardExpansionPolicy.IsRealMovement(new(0, 0), new(20, 0), true));
    }
}
