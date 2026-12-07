namespace DesktopPlanner.Domain;

internal sealed record LayoutRequest(int Index, MonitorPlacement Source, string SourceProfile,
    MonitorArea Preferred, bool IsSavedHere, bool IsOnOriginalMonitor);

internal static class LayoutRecovery
{
    private sealed record Position(WidgetBounds Bounds, ScreenRectangle Rectangle);

    public static WidgetBounds[] Arrange(LayoutRequest[] requests, IReadOnlyList<MonitorArea> monitors)
    {
        var saved = new WidgetBounds?[requests.Length];
        foreach (var request in requests.Where(r => r.IsSavedHere))
        {
            var bounds = request.Source.Project(request.Preferred);
            if (request.Preferred.WorkArea.Covers(bounds.On(request.Preferred), 0)) saved[request.Index] = bounds;
        }

        var pending = requests.Where(r => saved[r.Index] is null).ToArray();
        var staged = (WidgetBounds?[])saved.Clone();
        var occupied = Occupied(staged, monitors);
        foreach (var group in pending.OrderByDescending(r => r.IsOnOriginalMonitor)
                     .GroupBy(r => (r.SourceProfile, r.Source.Monitor, r.Preferred)))
        {
            var members = group.ToArray();
            var monitor = group.Key.Preferred;
            var desired = members.Select(r => r.Source.Project(monitor)).ToArray();
            var rectangles = desired.Select(bounds => bounds.On(monitor)).ToArray();
            if (rectangles.Where((rect, index) => rectangles.Take(index).Any(rect.Intersects)).Any()) continue;
            var shifted = Translations(desired, monitor, occupied).FirstOrDefault();
            if (shifted is null) continue;
            for (var index = 0; index < members.Length; index++) staged[members[index].Index] = shifted[index];
            occupied.AddRange(shifted.Select(bounds => bounds.On(monitor)));
        }

        foreach (var request in BySize(pending.Where(r => staged[r.Index] is null)))
        {
            var next = UsablePositions(request, monitors, occupied, minimum: false).FirstOrDefault();
            if (next is { } placed)
            {
                staged[request.Index] = placed.Bounds;
                occupied.Add(placed.Rectangle);
            }
        }
        if (staged.All(bounds => bounds.HasValue)) return Complete(staged);

        // A rigid group or an earlier greedy choice can occupy the space required by another
        // widget. Try repacking all projected widgets while retaining saved placements.
        if (TryPack(saved, pending, monitors, minimum: false, out var packed)) return Complete(packed);
        if (TryPack(saved, pending, monitors, minimum: true, out packed))
        {
            Grow(packed, pending, monitors);
            return Complete(packed);
        }
        // A widget newly added in another configuration can require some movement of the
        // saved widgets here. Preserve their profile and reflow only the displayed bounds.
        if (pending.Length < requests.Length)
        {
            var empty = new WidgetBounds?[requests.Length];
            if (TryPack(empty, requests, monitors, minimum: false, out packed)) return Complete(packed);
            if (TryPack(empty, requests, monitors, minimum: true, out packed))
            {
                Grow(packed, requests, monitors);
                return Complete(packed);
            }
        }

        // Predictable partial overlap on very small screens. These bounds are display-only.
        var offset = 0;
        foreach (var request in pending.Where(r => staged[r.Index] is null))
        {
            var monitor = request.Preferred;
            var inset = ++offset * 24 * monitor.DpiScale;
            var bounds = FitSize(request.Source.Project(monitor), monitor);
            staged[request.Index] = bounds with
            {
                X = monitor.X + Math.Min(inset, Math.Max(0, monitor.Width - bounds.PixelWidth(monitor.DpiScale))),
                Y = monitor.Y + Math.Min(inset, Math.Max(0, monitor.Height - bounds.PixelHeight(monitor.DpiScale)))
            };
        }
        return Complete(staged);
    }

    private static bool TryPack(WidgetBounds?[] saved, LayoutRequest[] requests, IReadOnlyList<MonitorArea> monitors,
        bool minimum, out WidgetBounds?[] result)
    {
        var placements = (WidgetBounds?[])saved.Clone();
        result = placements;
        var occupied = Occupied(placements, monitors);
        var order = BySize(requests).ToArray();
        // Keep the dispatcher responsive in tightly constrained configurations.
        var remainingAttempts = 3500;
        return PlaceNext(0);

        bool PlaceNext(int index)
        {
            if (index == order.Length) return true;
            foreach (var next in UsablePositions(order[index], monitors, occupied, minimum))
            {
                if (--remainingAttempts < 0) return false;
                placements[order[index].Index] = next.Bounds;
                occupied.Add(next.Rectangle);
                if (PlaceNext(index + 1)) return true;
                occupied.RemoveAt(occupied.Count - 1);
            }
            return false;
        }
    }

    private static void Grow(WidgetBounds?[] packed, LayoutRequest[] requests, IReadOnlyList<MonitorArea> monitors)
    {
        foreach (var request in BySize(requests))
        {
            var bounds = packed[request.Index]!.Value;
            var monitor = monitors.Single(m => m.Id == bounds.MonitorId);
            var occupied = Occupied(packed, monitors, request.Index);
            var desired = FitSize(bounds with { Width = request.Source.Width, Height = request.Source.Height }, monitor);
            var larger = Translations([desired], monitor, occupied).FirstOrDefault();
            if (larger is not null) packed[request.Index] = larger[0];
        }
    }

    private static IEnumerable<Position> UsablePositions(LayoutRequest request,
        IReadOnlyList<MonitorArea> monitors, List<ScreenRectangle> occupied, bool minimum)
    {
        foreach (var monitor in monitors.OrderByDescending(m => m == request.Preferred)
                     .ThenByDescending(m => m.IsPrimary).ThenBy(m => m.Identity, StringComparer.Ordinal))
        {
            var desired = request.Source.Project(monitor);
            if (minimum) desired = desired with { Width = WidgetLayout.MinWidth, Height = WidgetLayout.MinHeight };
            foreach (var position in Translations([desired], monitor, occupied))
                yield return new(position[0], position[0].On(monitor));
        }
    }

    private static IEnumerable<WidgetBounds[]> Translations(WidgetBounds[] desired, MonitorArea monitor,
        List<ScreenRectangle> occupied)
    {
        var rectangles = desired.Select(bounds => bounds.On(monitor)).ToArray();
        var area = monitor.WorkArea;
        var minX = area.Left - rectangles.Min(rect => rect.Left);
        var maxX = area.Right - rectangles.Max(rect => rect.Right);
        var minY = area.Top - rectangles.Min(rect => rect.Top);
        var maxY = area.Bottom - rectangles.Max(rect => rect.Bottom);
        if (minX > maxX || minY > maxY) yield break;

        HashSet<double> xs = [minX, maxX, Math.Clamp(0, minX, maxX)];
        HashSet<double> ys = [minY, maxY, Math.Clamp(0, minY, maxY)];
        var blockers = occupied.Where(area.Intersects).ToArray();
        foreach (var rect in rectangles)
        foreach (var blocker in blockers)
        {
            xs.Add(blocker.Left - rect.Right);
            xs.Add(blocker.Right - rect.Left);
            ys.Add(blocker.Top - rect.Bottom);
            ys.Add(blocker.Bottom - rect.Top);
        }

        var offsets = from x in xs where x >= minX && x <= maxX
                      from y in ys where y >= minY && y <= maxY
                      orderby x * x + y * y, y, x
                      select (x, y);
        foreach (var (x, y) in offsets)
        {
            if (rectangles.Any(rect => blockers.Any(blocker =>
                blocker.Intersects(new(rect.Left + x, rect.Top + y, rect.Right + x, rect.Bottom + y))))) continue;
            // Offsets are physical pixels. Preserve fractional coordinates on a zero shift.
            yield return desired.Select(bounds => bounds with
            {
                X = x == 0 ? bounds.X : Math.Round(bounds.X) + x,
                Y = y == 0 ? bounds.Y : Math.Round(bounds.Y) + y
            }).ToArray();
        }
    }

    private static List<ScreenRectangle> Occupied(WidgetBounds?[] placements, IReadOnlyList<MonitorArea> monitors, int except = -1) =>
        placements.Where((bounds, index) => index != except && bounds.HasValue)
            .Select(bounds => bounds!.Value.On(monitors.Single(m => m.Id == bounds.Value.MonitorId))).ToList();

    private static IOrderedEnumerable<LayoutRequest> BySize(IEnumerable<LayoutRequest> requests) =>
        requests.OrderByDescending(r => r.Source.Width * r.Source.Height).ThenBy(r => r.Index);

    private static WidgetBounds FitSize(WidgetBounds bounds, MonitorArea monitor) => bounds with
    {
        Width = Math.Min(bounds.Width, Math.Max(WidgetLayout.MinWidth, monitor.Width / monitor.DpiScale)),
        Height = Math.Min(bounds.Height, Math.Max(WidgetLayout.MinHeight, monitor.Height / monitor.DpiScale))
    };

    private static WidgetBounds[] Complete(WidgetBounds?[] placements) => placements.Select(bounds => bounds!.Value).ToArray();
}
