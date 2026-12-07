using System.Windows.Threading;
using DesktopPlanner.Domain;
using DesktopPlanner.Infrastructure;
using Serilog;

namespace DesktopPlanner.App;

public partial class App
{
    private readonly DispatcherTimer displayTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer profileTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly SemaphoreSlim profileSaveGate = new(1, 1);
    private IReadOnlyList<MonitorArea> activeMonitors = [];
    private IReadOnlyList<MonitorArea> sampledMonitors = [];
    private DisplayLayoutStore displayLayoutStore = null!;
    private DisplayLayoutProfiles displayProfiles = null!;
    private int displayVersion, settledDisplayVersion, sampledDisplayVersion;
    private int profileVersion, savedProfileVersion;
    private bool reapplyDisplayBounds;

    private bool DisplayChangePending => Volatile.Read(ref displayVersion) != settledDisplayVersion;

    private async Task<IReadOnlyList<MonitorArea>> ReadStartupMonitorsAsync()
    {
        var previous = overlay.GetMonitors();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(displayTimer.Interval);
            var current = overlay.GetMonitors();
            if (current.Count > 0 && DisplayLayoutProfiles.SameSnapshot(previous, current)) return current;
            previous = current;
        }
        throw new InvalidOperationException("Windows did not report a stable display configuration");
    }

    private void StartDisplayLayoutMonitoring()
    {
        displayTimer.Tick += (_, _) => RecoverDisplayLayout();
        profileTimer.Tick += async (_, _) =>
        {
            try { await SaveDisplayProfilesAsync(); }
            catch (Exception ex) { ShowSaveError(ex); }
        };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        VerifyDisplaySnapshot();
    }

    private void DisplaySettingsChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref displayVersion);
        _ = Dispatcher.InvokeAsync(QueueDisplayRecovery, DispatcherPriority.Send);
    }

    private void QueueDisplayRecovery()
    {
        if (exiting) return;
        displayTimer.Stop();
        displayTimer.Start();
    }

    private bool VerifyDisplaySnapshot()
    {
        if (!DisplayChangePending && DisplayLayoutProfiles.SameSnapshot(activeMonitors, overlay.GetMonitors())
            && !DisplayChangePending) return true;
        Interlocked.Increment(ref displayVersion);
        QueueDisplayRecovery();
        return false;
    }

    private void RecoverDisplayLayout()
    {
        if (LifecycleBusy || trackerChangePending || widgets.Any(widget => widget.IsMoving)) return;
        try
        {
            var version = Volatile.Read(ref displayVersion);
            var monitors = overlay.GetMonitors();
            if (monitors.Count == 0 || version != Volatile.Read(ref displayVersion))
            {
                sampledMonitors = [];
                return;
            }
            if (sampledDisplayVersion != version || !DisplayLayoutProfiles.SameSnapshot(sampledMonitors, monitors))
            {
                sampledDisplayVersion = version;
                sampledMonitors = monitors;
                return;
            }

            var changed = !DisplayLayoutProfiles.SameSnapshot(activeMonitors, monitors);
            if (changed || reapplyDisplayBounds)
            {
                var legacy = widgets.Select(widget => widget.Layout.WithBounds(widget.LegacyBounds)).ToArray();
                var nextProfiles = new DisplayLayoutProfiles(displayProfiles.Saved);
                var seeded = nextProfiles.SeedLegacy(legacy, monitors);
                var bounds = nextProfiles.Resolve(legacy, monitors);
                if (version != Volatile.Read(ref displayVersion)) return;
                reapplyDisplayBounds = true;
                ApplyWidgetBounds(bounds, monitors);
                if (version != Volatile.Read(ref displayVersion)) return;
                if (seeded)
                {
                    displayProfiles = nextProfiles;
                    MarkDisplayProfilesDirty();
                }
            }

            activeMonitors = monitors;
            reapplyDisplayBounds = false;
            settledDisplayVersion = version;
            sampledMonitors = [];
            displayTimer.Stop();
            if (changed) Log.Information("Widget layout restored for {Count} screens", monitors.Count);
            QueueDesktopRefresh();
        }
        catch (Exception ex)
        {
            // The same version is retried if Explorer replaced a window during native placement.
            Log.Warning(ex, "Display layout recovery will retry");
        }
    }

    private void RecoverWidgetBounds(IReadOnlyList<MonitorArea> monitors)
    {
        var legacy = widgets.Select(widget => widget.Layout.WithBounds(widget.LegacyBounds)).ToArray();
        ApplyWidgetBounds(displayProfiles.Resolve(legacy, monitors), monitors);
    }

    private void ApplyWidgetBounds(WidgetBounds[] bounds, IReadOnlyList<MonitorArea> monitors)
    {
        for (var index = 0; index < widgets.Count; index++) ApplyWidgetBounds(widgets[index], bounds[index], monitors);
    }

    private static void ApplyWidgetBounds(WidgetWindow widget, WidgetBounds bounds, IReadOnlyList<MonitorArea> monitors) =>
        widget.ApplyDisplayBounds(bounds, monitors.FirstOrDefault(monitor => monitor.Id == bounds.MonitorId)?.DpiScale ?? 1);

    private bool CommitWidgetGeometry(WidgetWindow widget, WidgetBounds bounds)
    {
        if (!VerifyDisplaySnapshot())
        {
            reapplyDisplayBounds = true;
            return false;
        }

        var previous = WidgetBounds.From(widget.Layout);
        ApplyWidgetBounds(widget, bounds, activeMonitors);
        if (DisplayChangePending)
        {
            reapplyDisplayBounds = true;
            previous.ApplyTo(widget.Layout);
            return false;
        }
        RememberWidgetBounds([widget]);
        return true;
    }

    private void RememberWidgetBounds(IReadOnlyList<WidgetWindow> edited)
    {
        if (edited.Count == 0) return;
        var changed = edited.Select(widget => WidgetKey.From(widget.Layout)).ToHashSet();
        if (displayProfiles.Remember(widgets.Select(widget => widget.Layout).ToArray(), activeMonitors, changed))
            MarkDisplayProfilesDirty();
    }

    private void MarkDisplayProfilesDirty()
    {
        profileVersion++;
        profileTimer.Stop();
        profileTimer.Start();
    }

    private async Task SaveDisplayProfilesAsync()
    {
        profileTimer.Stop();
        await profileSaveGate.WaitAsync();
        try
        {
            var version = profileVersion;
            if (version == savedProfileVersion) return;
            await displayLayoutStore.SaveAsync(displayProfiles);
            savedProfileVersion = version;
        }
        finally { profileSaveGate.Release(); }
    }
}
