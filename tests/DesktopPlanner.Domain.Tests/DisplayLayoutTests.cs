using DesktopPlanner.Domain;

namespace DesktopPlanner.Domain.Tests;

public sealed class DisplayLayoutTests
{
    private static readonly MonitorArea Main = new("DISPLAY1", 0, 24, 1920, 1040, 1, true, "main");
    private static readonly MonitorArea Left = new("DISPLAY2", -1920, -120, 1920, 1040, 1, false, "left");

    [Fact]
    public void EqualScreensKeepNegativeCoordinatesAndTransferTheGroupWhenPrimaryIsDisconnected()
    {
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 990, 50), Widget(WidgetType.Notes, Main, 1280, 50),
            Widget(WidgetType.Week, Left, 75, 120)];
        var profiles = Seed(widgets, Main, Left);
        Assert.Equal(-1845, profiles.Resolve(widgets, [Left, Main])[2].X);

        var remaining = Left with { Id = "DISPLAY1", X = 0, Y = 24, IsPrimary = true };
        var restored = profiles.Resolve(widgets, [remaining]);
        Assert.Equal(990, restored[0].X);
        Assert.Equal(290, restored[1].X - restored[0].X);
        Assert.Equal(74, restored[0].Y);
        Assert.Equal(75, restored[2].X);
        AssertNoOverlap(restored, remaining);
        Assert.Single(profiles.Saved);
    }

    [Fact]
    public void SmallerWorkAreaShiftsTheWholeGroupAndConvertsTheDipGapToTargetDpi()
    {
        var source = Main with { Y = 40, Width = 2560, Height = 1390, DpiScale = 1.25 };
        var target = Left with { X = -1300, Y = -75, Width = 1300, Height = 860, DpiScale = 1.5, IsPrimary = true };
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, source, 1220, 235), Widget(WidgetType.Notes, source, 1585, 235)];
        var profiles = Seed(widgets, source, target);

        var restored = profiles.Resolve(widgets, [target]);

        Assert.Equal(438, restored[1].X - restored[0].X);
        Assert.Equal(207, restored[0].Y);
        Assert.All(restored, bounds => Assert.Equal(260, bounds.Width));
        AssertNoOverlap(restored, target);
    }

    [Fact]
    public void ChangingPrimaryAndRenumberingDisplaysKeepLayoutsOnTheirPhysicalScreens()
    {
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 65, 50), Widget(WidgetType.Notes, Left, 110, 75)];
        var profiles = Seed(widgets, Main, Left);
        var newMain = Left with { Id = "DISPLAY7", X = 0, Y = 0, IsPrimary = true };
        var movedRight = Main with { Id = "DISPLAY8", X = 1920, Y = 168, IsPrimary = false };

        var restored = profiles.Resolve(widgets, [newMain, movedRight]);

        Assert.Equal(new WidgetBounds(1985, 218, 260, 180, "DISPLAY8"), restored[0]);
        Assert.Equal(new WidgetBounds(110, 75, 260, 180, "DISPLAY7"), restored[1]);
        Assert.Equal(DisplayLayoutProfiles.Key([Main, Left]), DisplayLayoutProfiles.Key([newMain, movedRight]));
        Assert.Single(profiles.Saved);
    }

    [Fact]
    public void RepeatedSnapshotsAreOrderIndependentAndProjectionDoesNotCreateProfiles()
    {
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 370, 235), Widget(WidgetType.Notes, Left, 30, 200)];
        var profiles = Seed(widgets, Main, Left);
        var target = Left with { X = 0, IsPrimary = true };

        Assert.True(DisplayLayoutProfiles.SameSnapshot([Main, Left], [Left, Main]));
        Assert.False(DisplayLayoutProfiles.SameSnapshot([Left], [target]));
        var first = profiles.Resolve(widgets, [target]);
        Assert.Equal(first, profiles.Resolve(widgets, [target]));
        Assert.False(profiles.SeedLegacy(widgets, [Main, Left]));
        Assert.Single(profiles.Saved);
    }

    [Fact]
    public void ReturningToOriginalDpiRestoresSizeAfterTemporaryShrink()
    {
        var widget = Widget(WidgetType.Week, Main, 10, 10);
        widget.Width = 800;
        widget.Height = 650;
        var profiles = Seed([widget], Main);
        var small = Main with { Width = 840, Height = 600, DpiScale = 1.5 };

        var reduced = Assert.Single(profiles.Resolve([widget], [small]));
        Assert.Equal(560, reduced.Width);
        Assert.Equal(400, reduced.Height);
        AssertNoOverlap([reduced], small);
        Assert.Equal(WidgetBounds.From(widget), Assert.Single(profiles.Resolve([widget], [Main])));
    }

    [Fact]
    public void ReflowUsesASecondAvailableMonitorWithoutChangingTrackerSettingsOrLock()
    {
        var survivor = Main with { Width = 520, Height = 180 };
        var other = Left with { X = 520, Y = 24, Width = 520, Height = 180 };
        var removed = Left with { Id = "DISPLAY3", DeviceIdentity = "removed" };
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, survivor, 0, 0), Widget(WidgetType.Notes, survivor, 260, 0),
            Widget(WidgetType.MonthTracker, removed, 20, 20, "a"), Widget(WidgetType.MonthTracker, removed, 380, 20, "b")];
        widgets[2].IsPositionLocked = true;
        widgets[2].IsVisible = false;
        widgets[2].Scale = 1.25;
        widgets[2].Opacity = .8;
        widgets[2].TrackerTitle = "Extra tracker";
        widgets[2].TrackerColorHex = "#7EE2A8";
        var profiles = Seed(widgets, survivor, other, removed);

        var restored = profiles.Resolve(widgets, [survivor, other]);
        Assert.Equal(2, restored.Count(bounds => bounds.MonitorId == other.Id));
        AssertNoOverlap(restored, survivor, other);
        var tracker = widgets[2].WithBounds(restored[2]);
        Assert.Equal(("a", "Extra tracker", "#7EE2A8", true, false, 1.25, .8),
            (tracker.TrackerId, tracker.TrackerTitle, tracker.TrackerColorHex, tracker.IsPositionLocked, tracker.IsVisible, tracker.Scale, tracker.Opacity));
    }

    [Fact]
    public void RepackingFindsSpaceWhenSeparateClampingWouldOverlap()
    {
        var target = Left with { Width = 540, Height = 390 };
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 960, 50), Widget(WidgetType.Completed, Main, 1260, 50),
            Widget(WidgetType.Notes, Main, 1560, 50), Widget(WidgetType.Week, Main, 960, 250)];
        var profiles = Seed(widgets, Main, target);

        var restored = profiles.Resolve(widgets, [target]);

        AssertNoOverlap(restored, target);
        Assert.All(restored, bounds => Assert.Equal((260d, 180d), (bounds.Width, bounds.Height)));
    }

    [Fact]
    public void WidgetsAddedInAnotherConfigurationCanReflowWithoutRewritingTheSavedProfile()
    {
        var target = Main with { Width = 780, Height = 180 };
        var saved = Widget(WidgetType.Notes, target, 250, 0);
        var profiles = Seed([saved], target);
        WidgetLayout[] widgets = [saved, Widget(WidgetType.MonthTracker, Left, 30, 30, "a"),
            Widget(WidgetType.MonthTracker, Left, 330, 30, "b")];

        var restored = profiles.Resolve(widgets, [target]);

        AssertNoOverlap(restored, target);
        Assert.NotEqual(WidgetBounds.From(saved), restored[0]);
        Assert.Equal(WidgetBounds.From(saved), Assert.Single(profiles.Resolve([saved], [target])));
        Assert.Single(Assert.Single(profiles.Saved).Placements);
    }

    [Fact]
    public void InsufficientSpaceHasDeterministicFallbackAndKeepsOriginalSizes()
    {
        var target = Left with { Width = 420, Height = 300 };
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 0, 0),
            Widget(WidgetType.Notes, Main, 380, 0), Widget(WidgetType.Week, Main, 760, 0)];
        foreach (var layout in widgets) { layout.Width = 340; layout.Height = 240; }
        var profiles = Seed(widgets, Main, target);

        var restored = profiles.Resolve(widgets, [target]);

        Assert.Equal(restored, profiles.Resolve(widgets, [target]));
        Assert.All(restored, bounds =>
        {
            Assert.True(bounds.Width >= WidgetLayout.MinWidth && bounds.Height >= WidgetLayout.MinHeight);
            Assert.True(target.WorkArea.Covers(bounds.On(target), 0));
        });
        Assert.True(restored[0].On(target).Intersects(restored[1].On(target)));
        Assert.Equal(widgets.Select(WidgetBounds.From), profiles.Resolve(widgets, [Main, target]));
    }

    [Fact]
    public void BelowMinimumTheFallbackStillRespectsWidgetMinimum()
    {
        var target = Left with { Width = 130, Height = 120, DpiScale = 2 };
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Main, 200, 300)];
        var restored = Assert.Single(Seed(widgets, Main, target).Resolve(widgets, [target]));
        Assert.Equal(new WidgetBounds(target.X, target.Y, WidgetLayout.MinWidth, WidgetLayout.MinHeight, target.Id), restored);
    }

    [Fact]
    public void UpgradeWithMissingLegacyScreenRetainsCoordinatesUntilItBecomesAvailable()
    {
        WidgetLayout[] widgets = [Widget(WidgetType.Todo, Left, 400, 45), Widget(WidgetType.Notes, Left, 750, 45)];
        var profiles = new DisplayLayoutProfiles([]);

        Assert.False(profiles.SeedLegacy(widgets, [Main]));
        AssertNoOverlap(profiles.Resolve(widgets, [Main]), Main);
        Assert.True(profiles.SeedLegacy(widgets, [Main, Left]));
        Assert.Equal(widgets.Select(WidgetBounds.From), profiles.Resolve(widgets, [Main, Left]));
    }

    private static DisplayLayoutProfiles Seed(IReadOnlyList<WidgetLayout> widgets, params MonitorArea[] monitors)
    {
        var profiles = new DisplayLayoutProfiles([]);
        Assert.True(profiles.SeedLegacy(widgets, monitors));
        return profiles;
    }

    private static WidgetLayout Widget(WidgetType type, MonitorArea monitor, double x, double y, string tracker = "") =>
        new() { WidgetType = type, TrackerId = tracker, MonitorId = monitor.Id, X = monitor.X + x, Y = monitor.Y + y, Width = 260, Height = 180 };

    private static void AssertNoOverlap(IReadOnlyList<WidgetBounds> bounds, params MonitorArea[] monitors)
    {
        var rectangles = bounds.Select(item =>
        {
            var monitor = monitors.Single(area => area.Id == item.MonitorId);
            var rectangle = item.On(monitor);
            Assert.True(monitor.WorkArea.Covers(rectangle, 0));
            return rectangle;
        }).ToArray();
        for (var index = 0; index < rectangles.Length; index++)
            Assert.DoesNotContain(rectangles.Take(index), rectangles[index].Intersects);
    }
}
