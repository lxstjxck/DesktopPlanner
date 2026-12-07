using System.Globalization;

namespace DesktopPlanner.Domain;

public readonly record struct WidgetKey(WidgetType Type, string TrackerId)
{
    public static WidgetKey From(WidgetLayout layout) => new(layout.WidgetType, layout.TrackerId);
}

public sealed record MonitorPlacement(WidgetKey Widget, string Monitor, double X, double Y, double Width, double Height)
{
    public static MonitorPlacement Capture(WidgetKey widget, WidgetBounds bounds, MonitorArea monitor) =>
        new(widget, monitor.Identity, (bounds.X - monitor.X) / monitor.DpiScale,
            (bounds.Y - monitor.Y) / monitor.DpiScale, bounds.Width, bounds.Height);

    public WidgetBounds Project(MonitorArea monitor) =>
        new(monitor.X + X * monitor.DpiScale, monitor.Y + Y * monitor.DpiScale, Width, Height, monitor.Id);
}

public sealed record DisplayLayoutProfile(string Key, IReadOnlyList<MonitorPlacement> Placements);

public sealed class DisplayLayoutProfiles(IEnumerable<DisplayLayoutProfile> saved)
{
    private readonly List<DisplayLayoutProfile> profiles = [.. saved];
    public IReadOnlyList<DisplayLayoutProfile> Saved => profiles;

    // Virtual origin, primary flag and GDI alias can all change for the same physical set.
    public static string Key(IReadOnlyList<MonitorArea> monitors) => string.Join("|", monitors
        .Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Identity}/{m.Width:R}/{m.Height:R}/{m.DpiScale:R}"))
        .Order(StringComparer.Ordinal));

    public static bool SameSnapshot(IReadOnlyList<MonitorArea> first, IReadOnlyList<MonitorArea> second) =>
        first.OrderBy(m => m.Id, StringComparer.Ordinal).SequenceEqual(second.OrderBy(m => m.Id, StringComparer.Ordinal));

    public bool SeedLegacy(IReadOnlyList<WidgetLayout> layouts, IReadOnlyList<MonitorArea> monitors)
    {
        var known = profiles.SelectMany(p => p.Placements).Select(p => p.Widget).ToHashSet();
        var seeds = from layout in layouts
                    let widget = WidgetKey.From(layout)
                    where !known.Contains(widget)
                    let bounds = WidgetBounds.From(layout)
                    from monitor in monitors
                    where monitor.Id == bounds.MonitorId && monitor.WorkArea.Intersects(bounds.On(monitor))
                    select MonitorPlacement.Capture(widget, bounds, monitor);
        return Update(Key(monitors), seeds.ToArray());
    }

    public bool Remember(IReadOnlyList<WidgetLayout> layouts, IReadOnlyList<MonitorArea> monitors,
        IReadOnlySet<WidgetKey> edited)
    {
        var key = Key(monitors);
        var recorded = profiles.FirstOrDefault(profile => profile.Key == key)?.Placements.Select(p => p.Widget).ToHashSet() ?? [];
        var placements = from layout in layouts
                         let widget = WidgetKey.From(layout)
                         where edited.Contains(widget) || !recorded.Contains(widget)
                         let bounds = WidgetBounds.From(layout)
                         from monitor in monitors
                         where monitor.Id == bounds.MonitorId
                         select MonitorPlacement.Capture(widget, bounds, monitor);
        return Update(key, placements.ToArray());
    }

    public bool Remove(WidgetKey widget)
    {
        var changed = false;
        for (var index = profiles.Count - 1; index >= 0; index--)
        {
            var profile = profiles[index];
            var remaining = profile.Placements.Where(placement => placement.Widget != widget).ToArray();
            if (remaining.Length == profile.Placements.Count) continue;
            if (remaining.Length == 0) profiles.RemoveAt(index);
            else profiles[index] = profile with { Placements = remaining };
            changed = true;
        }
        return changed;
    }

    private bool Update(string key, IReadOnlyList<MonitorPlacement> placements)
    {
        if (placements.Count == 0) return false;
        var current = profiles.FindIndex(p => p.Key == key);
        var previous = current >= 0 ? profiles[current].Placements : [];
        var updated = previous.ToDictionary(p => p.Widget);
        foreach (var placement in placements) updated[placement.Widget] = placement;
        if (previous.SequenceEqual(updated.Values)) return false;
        if (current >= 0) profiles.RemoveAt(current);
        profiles.Add(new(key, updated.Values.ToArray()));
        return true;
    }

    public WidgetBounds[] Resolve(IReadOnlyList<WidgetLayout> layouts, IReadOnlyList<MonitorArea> monitors)
    {
        if (monitors.Count == 0) return layouts.Select(WidgetBounds.From).ToArray();
        var key = Key(monitors);
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.MinBy(m => m.Identity, StringComparer.Ordinal)!;
        var byIdentity = monitors.ToDictionary(m => m.Identity);
        var stored = profiles.AsEnumerable().Reverse().SelectMany(profile =>
            profile.Placements.Select(placement => (profile.Key, Placement: placement))).ToLookup(p => p.Placement.Widget);
        var legacyOrigins = layouts.GroupBy(layout => layout.MonitorId).ToDictionary(group => group.Key,
            group => (X: group.Min(layout => layout.X) - 24, Y: group.Min(layout => layout.Y) - 24));

        var requests = layouts.Select((layout, index) =>
        {
            var widget = WidgetKey.From(layout);
            var history = stored[widget].ToArray();
            var source = history.FirstOrDefault(entry => entry.Key == key);
            if (source.Placement is null)
                source = history.FirstOrDefault(entry => byIdentity.ContainsKey(entry.Placement.Monitor));
            if (source.Placement is null) source = history.FirstOrDefault();
            if (source.Placement is { } placement)
            {
                var target = byIdentity.GetValueOrDefault(placement.Monitor);
                return new LayoutRequest(index, placement, source.Key, target ?? primary, source.Key == key, target is not null);
            }

            var legacyMonitor = monitors.FirstOrDefault(monitor => monitor.Id == layout.MonitorId);
            var origin = legacyOrigins[layout.MonitorId];
            // Before the first upgrade a disconnected screen has no recorded work area or DPI.
            var legacyArea = legacyMonitor ?? new MonitorArea(layout.MonitorId, origin.X, origin.Y, 0, 0, 1, false);
            var legacy = MonitorPlacement.Capture(widget, WidgetBounds.From(layout), legacyArea);
            return new LayoutRequest(index, legacy, "", legacyMonitor ?? primary, false, legacyMonitor is not null);
        }).ToArray();

        return LayoutRecovery.Arrange(requests, monitors);
    }
}
