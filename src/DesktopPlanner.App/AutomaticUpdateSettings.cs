using DesktopPlanner.Application;

namespace DesktopPlanner.App;

internal sealed class AutomaticUpdateSettings(IPlannerStore store)
{
    private const string EnabledKey = "AutomaticUpdates";
    private const string AttemptKey = "AutomaticUpdateAttemptVersion";

    internal async Task<bool> IsEnabledAsync() => bool.TryParse(await store.GetSettingAsync(EnabledKey), out var enabled) && enabled;
    internal Task SetEnabledAsync(bool enabled) => store.SaveSettingAsync(EnabledKey, enabled.ToString());
    internal async Task<Version?> LastAttemptAsync() => Version.TryParse(await store.GetSettingAsync(AttemptKey), out var version) ? version : null;
    internal Task RecordAttemptAsync(Version? version) => store.SaveSettingAsync(AttemptKey, version?.ToString(3) ?? "");
}
