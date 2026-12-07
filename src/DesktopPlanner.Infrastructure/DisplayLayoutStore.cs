using System.Text.Json;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;

namespace DesktopPlanner.Infrastructure;

public sealed class DisplayLayoutStore(IPlannerStore store)
{
    private const string Setting = "DisplayLayoutProfiles.v1";

    public async Task<DisplayLayoutProfiles> LoadAsync()
    {
        var json = await store.GetSettingAsync(Setting);
        return new(json is null ? [] : JsonSerializer.Deserialize<DisplayLayoutProfile[]>(json) ?? []);
    }

    public Task SaveAsync(DisplayLayoutProfiles profiles) => store.SaveSettingAsync(Setting, JsonSerializer.Serialize(profiles.Saved));
}
