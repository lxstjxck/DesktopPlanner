using DesktopPlanner.Application;
using DesktopPlanner.Domain;
using DesktopPlanner.Infrastructure;
using Microsoft.EntityFrameworkCore;
namespace DesktopPlanner.Infrastructure.Tests;
public sealed class PersistenceTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "DesktopPlannerTests", Guid.NewGuid().ToString("N"));
    private SqlitePlannerStore NewStore() => new(Path.Combine(directory, "test.db"));
    [Fact] public async Task LayoutAndNotesSurviveNewStoreInstance()
    {
        Guid secondPageId;
        using (var store = NewStore())
        {
            await store.InitializeAsync();
            var first = Assert.Single((await store.GetNotePagesAsync()).Pages);
            var second = new NotePage(Guid.NewGuid(), 1, "Second page");
            secondPageId = second.Id;
            await store.SaveNotePagesAsync(new NotePagesState([first with { Text = "First\nSecond — тест" }, second], second.Id));
            await store.SaveLayoutAsync(new WidgetLayout { WidgetType = WidgetType.Notes, X = -900, Y = 100, MonitorId = "left", Scale = 1.5, Opacity = .6, IsVisible = false, IsPositionLocked = true });
            await store.SaveLayoutAsync(new WidgetLayout { WidgetType = WidgetType.Todo });
        }
        using var reopened = NewStore(); await reopened.InitializeAsync();
        var state = await reopened.GetNotePagesAsync();
        Assert.Equal(["First\nSecond — тест", "Second page"], state.Pages.Select(page => page.Text));
        Assert.Equal(secondPageId, state.ActivePageId);
        var layouts = await reopened.GetLayoutsAsync(); Assert.Equal(2, layouts.Count);
        var notes = layouts.Single(l => l.WidgetType == WidgetType.Notes);
        Assert.Equal(-900, notes.X); Assert.Equal(1.5, notes.Scale); Assert.False(notes.IsVisible); Assert.True(notes.IsPositionLocked);
        notes.X = -800; await reopened.SaveLayoutAsync(notes);
        Assert.Equal(2, (await reopened.GetLayoutsAsync()).Count);
    }

    [Fact]
    public async Task DisplayProfilesSurviveRestartWhileOriginalMonitorIsDisconnected()
    {
        var original = new MonitorArea("DISPLAY1", 0, 0, 1920, 1040, 1, true, "original");
        var secondary = new MonitorArea("DISPLAY2", -1440, 0, 1440, 860, 1.25, false, "secondary");
        var remaining = secondary with { Id = "DISPLAY1", X = 0, IsPrimary = true };
        var initial = new WidgetLayout
        {
            WidgetType = WidgetType.MonthTracker, TrackerId = "extra", TrackerTitle = "Extra tracker", TrackerColorHex = "#7EE2A8",
            X = 1250, Y = 40, Width = 380, Height = 310, MonitorId = original.Id, Scale = 1.25, Opacity = .8,
            IsVisible = false, IsPositionLocked = true
        };
        var notes = new WidgetLayout
        {
            WidgetType = WidgetType.Notes, X = 100, Y = 40, Width = 380, Height = 310, MonitorId = original.Id
        };
        WidgetBounds[] projected;
        using (var store = NewStore())
        {
            await store.InitializeAsync();
            await store.SaveLayoutAsync(initial);
            await store.SaveLayoutAsync(notes);
            var settings = new DisplayLayoutStore(store);
            var profiles = await settings.LoadAsync();
            Assert.Empty(profiles.Saved);
            Assert.True(profiles.SeedLegacy(await store.GetLayoutsAsync(), [original, secondary]));
            await settings.SaveAsync(profiles);
            projected = profiles.Resolve([initial, notes], [remaining]);
        }

        var edited = projected[0] with { X = 650, Y = 280, Width = 320, Height = 250 };
        using (var store = NewStore())
        {
            await store.InitializeAsync();
            var settings = new DisplayLayoutStore(store);
            var profiles = await settings.LoadAsync();
            var layouts = (await store.GetLayoutsAsync()).OrderBy(layout => layout.Id).ToArray();
            Assert.False(profiles.SeedLegacy(layouts, [remaining]));
            Assert.Equal(projected, profiles.Resolve(layouts, [remaining]));
            WidgetLayout[] updated = [initial.WithBounds(edited), notes.WithBounds(projected[1])];
            HashSet<WidgetKey> editedKeys = [WidgetKey.From(initial)];
            Assert.True(profiles.Remember(updated, [remaining], editedKeys));
            Assert.False(profiles.Remember(updated, [remaining], editedKeys));
            await settings.SaveAsync(profiles);
        }

        using var reopened = NewStore();
        await reopened.InitializeAsync();
        var savedProfiles = await new DisplayLayoutStore(reopened).LoadAsync();
        var savedLayouts = (await reopened.GetLayoutsAsync()).OrderBy(layout => layout.Id).ToArray();
        var tracker = savedLayouts[0];
        Assert.Equal(2, savedProfiles.Saved.Count);
        Assert.Equal(new[] { edited, projected[1] }, savedProfiles.Resolve(savedLayouts, [remaining]));
        var reconnected = original with { Id = "DISPLAY5" };
        Assert.Equal(new[] { initial, notes }.Select(layout => WidgetBounds.From(layout) with { MonitorId = reconnected.Id }),
            savedProfiles.Resolve(savedLayouts, [secondary, reconnected]));
        Assert.Equal(WidgetBounds.From(initial), WidgetBounds.From(tracker));
        Assert.Equal(("extra", "Extra tracker", "#7EE2A8", 1.25, .8, false, true),
            (tracker.TrackerId, tracker.TrackerTitle, tracker.TrackerColorHex, tracker.Scale, tracker.Opacity,
                tracker.IsVisible, tracker.IsPositionLocked));
    }
    [Fact] public async Task TaskLifecycleAndReorderPersist()
    {
        using var store = NewStore(); await store.InitializeAsync(); var service = new PlannerService(store);
        await service.AddAsync("  first  "); await service.AddAsync("second"); await service.AddAsync("  ");
        var tasks = await service.GetTasksAsync(); Assert.Equal(2, tasks.Count); Assert.Equal("first", tasks[0].Title);
        await service.ReorderAsync([tasks[1].Id, tasks[0].Id]);
        Assert.Equal("second", (await service.GetTasksAsync())[0].Title);
        await service.CompleteAsync(tasks[0]); Assert.True((await service.GetTasksAsync()).Single(t => t.Id == tasks[0].Id).IsCompleted);
        await service.RestoreAsync(tasks[0]); Assert.Null((await service.GetTasksAsync()).Single(t => t.Id == tasks[0].Id).CompletedAt);
        await service.DeleteAsync(tasks[0]); Assert.Single(await service.GetTasksAsync());
    }
    [Fact] public async Task CalendarMappingRoundTripsAndDeletionUnlinksTask()
    {
        using var store = NewStore(); await store.InitializeAsync();
        var task = new TaskItem { Title = "Calendar mapping" };
        var item = SchedulingService.Schedule(task, new DateTime(2026, 9, 21, 9, 15, 0));
        item.ExternalId = "remote.ics"; item.ETag = "etag-1"; item.SyncStatus = SyncStatus.PendingUpload;
        await using (var db = store.CreateContext()) { db.Events.Add(item); await db.SaveChangesAsync(); }
        await using (var db = store.CreateContext())
        {
            var saved = await db.Events.Include(e => e.Task).SingleAsync();
            Assert.Equal(item.Start, saved.Start); Assert.Equal(item.End, saved.End); Assert.Equal("etag-1", saved.ETag);
            Assert.Equal(task.Id, saved.Task!.Id); Assert.Equal(SyncStatus.PendingUpload, saved.SyncStatus);
            db.Events.Remove(saved); await db.SaveChangesAsync();
        }
        Assert.Null((await store.GetTasksAsync()).Single().CalendarEventId);
    }
    [Fact] public async Task InvalidReorderDoesNotPartiallyWrite()
    {
        using var store = NewStore(); await store.InitializeAsync();
        await store.SaveTaskAsync(new TaskItem { Title = "one" });
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveTaskOrderAsync([Guid.NewGuid()]));
        Assert.Equal(0, (await store.GetTasksAsync()).Single().Order);
    }
    [Fact] public async Task ConcurrentNoteWritesAreSerialized()
    {
        using var store = NewStore(); await store.InitializeAsync();
        var first = Assert.Single((await store.GetNotePagesAsync()).Pages);
        var second = new NotePage(Guid.NewGuid(), 1, "Delete me");
        var save = store.SaveNotePagesAsync(new NotePagesState([first with { Text = "Before" }, second], second.Id));
        var delete = store.SaveNotePagesAsync(new NotePagesState([first with { Text = "After" }], first.Id));
        await Task.WhenAll(save, delete);
        var state = await store.GetNotePagesAsync();
        Assert.Equal(first with { Text = "After" }, Assert.Single(state.Pages));
        Assert.Equal(first.Id, state.ActivePageId);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveNotePagesAsync(new NotePagesState([], Guid.Empty)));
    }
    [Fact]
    public async Task NotePatchPreservesOrderAndRollsBackOnMissingPage()
    {
        using var store = NewStore();
        await store.InitializeAsync();
        var first = Assert.Single((await store.GetNotePagesAsync()).Pages);
        var second = new NotePage(Guid.NewGuid(), 1, "Second");
        await store.SaveNotePagesAsync(new NotePagesState([first, second], first.Id));

        await store.SaveNoteChangesAsync(new Dictionary<Guid, string> { [first.Id] = "Edited" }, second.Id);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            store.SaveNoteChangesAsync(new Dictionary<Guid, string> { [first.Id] = "Torn write", [Guid.NewGuid()] = "" }, first.Id));

        var notes = await store.GetNotePagesAsync();
        Assert.Equal(new[] { first with { Text = "Edited" }, second }, notes.Pages);
        Assert.Equal(second.Id, notes.ActivePageId);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
