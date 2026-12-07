using DesktopPlanner.Application;
using DesktopPlanner.Domain;
using Microsoft.EntityFrameworkCore;

namespace DesktopPlanner.Infrastructure;

public sealed partial class SqlitePlannerStore
{
    private const string ActiveNotePageKey = "ActiveNotePage";

    public Task<NotePagesState> GetNotePagesAsync() => Run(async db =>
    {
        var pages = await db.NotePages.AsNoTracking().OrderBy(page => page.Position).ToListAsync();
        var setting = await db.Set<AppSetting>().FindAsync(ActiveNotePageKey);
        if (!Guid.TryParse(setting?.Value, out var active) || !pages.Any(page => page.Id == active))
            active = pages[0].Id;
        return new NotePagesState(pages, active);
    });

    public Task SaveNotePagesAsync(NotePagesState state)
    {
        var pages = state.Pages.ToArray();
        var ids = pages.Select(page => page.Id).ToHashSet();
        if (pages.Length == 0 || ids.Count != pages.Length || ids.Contains(Guid.Empty) ||
            !ids.Contains(state.ActivePageId) || pages.Where((page, index) => page.Position != index).Any())
            throw new ArgumentException("Note pages must be ordered and include the active page.", nameof(state));

        return Run(async db =>
        {
            var existing = await db.NotePages.ToDictionaryAsync(page => page.Id);
            foreach (var page in pages)
            {
                if (existing.Remove(page.Id, out var saved)) db.Entry(saved).CurrentValues.SetValues(page);
                else db.NotePages.Add(page);
            }
            db.NotePages.RemoveRange(existing.Values);
            await SetActiveNotePageAsync(db, state.ActivePageId);
            await db.SaveChangesAsync();
            return true;
        });
    }

    private static async Task SetActiveNotePageAsync(PlannerDbContext db, Guid id)
    {
        var setting = await db.Set<AppSetting>().FindAsync(ActiveNotePageKey);
        if (setting is null) db.Add(new AppSetting { Key = ActiveNotePageKey, Value = id.ToString() });
        else setting.Value = id.ToString();
    }
}
