using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using DesktopPlanner.Domain;
using Serilog;

namespace DesktopPlanner.App;

public partial class App
{
    private async Task VerifyDisplayLayoutSmokeAsync()
    {
        var primary = activeMonitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? activeMonitors[0];
        var original = widgets.Select(widget => WidgetBounds.From(widget.Layout)).ToArray();
        var locked = widgets.Select(widget => widget.Layout.IsPositionLocked).ToArray();
        var profileCount = displayProfiles.Saved.Count;
        var visibility = widgets.Select(widget => widget.Layout.IsVisible).ToArray();
        var appearance = widgets.Select(widget => (widget.Layout.Scale, widget.Layout.Opacity)).ToArray();
        var inset = Math.Floor(primary.Width / 8);
        var workArea = primary with { X = primary.X + inset, Width = primary.Width - inset };
        var simulated = activeMonitors.Select(monitor => monitor == primary ? workArea : monitor).ToArray();
        try
        {
            SetInteraction(true);
            foreach (var widget in widgets) widget.SetPositionLocked(true);
            RecoverWidgetBounds(simulated);
            var projected = widgets.Select(widget => WidgetBounds.From(widget.Layout)).ToArray();
            if (original.SequenceEqual(projected)) throw new InvalidOperationException("Display layout probe did not move any widget");
            for (var index = 0; index < widgets.Count; index++)
            {
                var widget = widgets[index];
                var native = overlay.GetPosition(widget.Handle);
                var bounds = projected[index];
                if (native.X != Math.Round(bounds.X) || native.Y != Math.Round(bounds.Y)
                    || IsWindowEnabled(widget.Handle) || !widget.Layout.IsPositionLocked
                    || widget.Layout.IsVisible != visibility[index] || (widget.Layout.Scale, widget.Layout.Opacity) != appearance[index])
                    throw new InvalidOperationException("Recovered desktop widget lost its geometry or settings");
            }
            foreach (var widget in widgets) await widget.FlushAsync();
            var saved = (await store.GetLayoutsAsync()).ToDictionary(WidgetKey.From);
            if (widgets.Any(widget => WidgetBounds.From(saved[WidgetKey.From(widget.Layout)]) != widget.LegacyBounds)
                || (await displayLayoutStore.LoadAsync()).Saved.Count != profileCount)
                throw new InvalidOperationException("Temporary layout was written to SQLite");
        }
        finally
        {
            RecoverWidgetBounds(activeMonitors);
            for (var index = 0; index < widgets.Count; index++) widgets[index].SetPositionLocked(locked[index]);
            SetInteraction(false);
        }
        if (!original.SequenceEqual(widgets.Select(widget => WidgetBounds.From(widget.Layout))))
            throw new InvalidOperationException("Original desktop layout was not restored");

        DisplaySettingsChanged(this, EventArgs.Empty);
        DisplaySettingsChanged(this, EventArgs.Empty);
        for (var sample = 0; sample < 30 && DisplayChangePending; sample++) await Task.Delay(100);
        if (DisplayChangePending || !original.SequenceEqual(widgets.Select(widget => WidgetBounds.From(widget.Layout)))
            || displayProfiles.Saved.Count != profileCount)
            throw new InvalidOperationException("Repeated display notifications did not settle without layout changes");

        var savedProfiles = new DisplayLayoutProfiles(displayProfiles.Saved);
        var resizable = widgets.First(widget => !widget.Layout.IsPositionLocked &&
            (widget.Width > widget.MinWidth + 12 || widget.Height > widget.MinHeight + 12));
        var thumb = (Thumb)resizable.FindName("ResizeThumb");
        var before = WidgetBounds.From(resizable.Layout);
        var dx = resizable.Width > resizable.MinWidth + 12 ? -12 : 0;
        var dy = dx == 0 ? -12 : 0;
        try
        {
            thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            thumb.RaiseEvent(new DragDeltaEventArgs(dx, dy) { RoutedEvent = Thumb.DragDeltaEvent });
            thumb.RaiseEvent(new DragCompletedEventArgs(dx, dy, false) { RoutedEvent = Thumb.DragCompletedEvent });
            await SaveDisplayProfilesAsync();
            var reopened = await displayLayoutStore.LoadAsync();
            var restored = reopened.Resolve(widgets.Select(widget => widget.Layout.WithBounds(widget.LegacyBounds)).ToArray(), activeMonitors);
            var resized = restored[widgets.IndexOf(resizable)];
            if (resized != WidgetBounds.From(resizable.Layout) || resized.Width != before.Width + dx || resized.Height != before.Height + dy)
                throw new InvalidOperationException("Manual resize was not persisted in the active display profile");
        }
        finally
        {
            displayProfiles = savedProfiles;
            MarkDisplayProfilesDirty();
            RecoverWidgetBounds(activeMonitors);
            await SaveDisplayProfilesAsync();
        }
        VerifyDesktopHostRecovery();
        Log.Information("Display layout probe passed: temporary native placement, locks, SQLite, restore, repeated events and manual resize; device identity available for {Identified}/{Total} screens",
            activeMonitors.Count(monitor => monitor.DeviceIdentity is not null), activeMonitors.Count);
    }

    private void VerifyDesktopHostRecovery()
    {
        var widget = widgets.First(item => item.Layout.IsVisible);
        var bounds = WidgetBounds.From(widget.Layout);
        var wasLocked = widget.Layout.IsPositionLocked;
        var lostHandle = widget.Handle;
        try
        {
            widget.SetPositionLocked(true);
            SetInteraction(true);
            overlay.DestroyDesktopHost(lostHandle);
            if (overlay.IsNativeWindowAlive(lostHandle)) throw new InvalidOperationException("Did not lose the native widget host");
            RecoverDesktopHosts();

            var handle = widget.Handle;
            if (!widget.IsVisible || !overlay.IsDesktopOwned(handle) || overlay.IsTopmost(handle)
                || IsWindowEnabled(handle) || !widget.Layout.IsPositionLocked || WidgetBounds.From(widget.Layout) != bounds)
                throw new InvalidOperationException("Native host recovery lost desktop ownership, bounds or locks");
        }
        finally
        {
            widget.SetPositionLocked(wasLocked);
            SetInteraction(false);
        }
        Log.Information("Desktop host recovery probe passed: recreated owned HWND with geometry and locks");
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint window);
}
