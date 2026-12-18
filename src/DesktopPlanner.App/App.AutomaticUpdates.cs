using System.IO;
using System.Windows.Input;
using System.Windows.Interop;
using DesktopPlanner.Infrastructure;
using Serilog;

namespace DesktopPlanner.App;

public partial class App
{
    private static readonly TimeSpan AutomaticUpdateIdle = TimeSpan.FromMinutes(5);
    private AutomaticUpdateSettings automaticUpdateSettings = null!;
    private AutomaticUpdates<StagedAutomaticUpdate>? automaticUpdates;
    private bool automaticSettingPending, automaticSaving;

    private async Task StartAutomaticUpdatesAsync(string[] args)
    {
        automaticUpdates = new(DownloadAutomaticUpdateAsync, CanInstallAutomaticUpdate, InstallAutomaticUpdateAsync,
            ex => Log.Warning(ex, "Automatic update failed"));
        try { automaticUpdates.SetEnabled(await automaticUpdateSettings.IsEnabledAsync()); }
        catch (Exception ex) { Log.Warning(ex, "Could not read the automatic update setting"); }

        if (args is [UpdateHandoff.CleanupMode, _, _, UpdateHandoff.Automatic])
        {
            Log.Information("Automatic update installed successfully");
            tray?.Notify($"DesktopPlanner обновлён до версии {typeof(App).Assembly.GetName().Version!.ToString(3)}.");
        }
        else if (args is [UpdateHandoff.AutomaticFailure])
        {
            Log.Warning("DesktopPlanner restarted after an automatic installation failure");
            tray?.Notify("Не удалось установить обновление DesktopPlanner. Повторить попытку можно вручную через трей.");
        }
    }

    private async Task ToggleAutomaticUpdatesAsync()
    {
        var updates = automaticUpdates;
        if (updates is null || automaticSettingPending || (LifecycleBusy && !automaticSaving)) return;
        automaticSettingPending = true;
        var enable = !updates.Enabled;
        try
        {
            if (enable)
            {
                if (!GlassNotice.ShowPrompt("Включить автоматическое обновление?",
                    "DesktopPlanner будет автоматически устанавливать обновления и перезапускаться, когда вы не работаете за компьютером. " +
                    "Приложение сверяет SHA-256 установщика с данными релиза GitHub. Независимая проверка подписи издателя пока отсутствует.",
                    NoticeTone.Warning, retry: true, acceptText: "Включить", cancelText: "Отмена")) return;
            }
            else updates.SetEnabled(false);

            await automaticUpdateSettings.SetEnabledAsync(enable);
            if (enable) updates.SetEnabled(true);
        }
        catch (Exception ex)
        {
            if (!enable) updates.SetEnabled(true);
            ShowSaveError(ex);
        }
        finally { automaticSettingPending = false; }
    }

    private async Task<StagedAutomaticUpdate?> DownloadAutomaticUpdateAsync(CancellationToken token)
    {
        var lastAttempt = await automaticUpdateSettings.LastAttemptAsync();
        return await Task.Run(async () =>
        {
            var updater = new GitHubUpdates();
            var release = await updater.CheckAsync(typeof(App).Assembly.GetName().Version!, token);
            if (release is null || release.Version <= lastAttempt) return null;
            var executable = UpdateHandoff.RequireInstalledExecutable(Environment.ProcessPath);
            var staged = new StagedAutomaticUpdate(Guid.NewGuid(), executable, release, lastAttempt);
            try
            {
                var installer = Path.Combine(staged.Stage.DirectoryPath, GitHubUpdates.InstallerName(release.Version));
                await updater.DownloadAsync(release, installer, null, token);
                return staged;
            }
            catch
            {
                await staged.DisposeAsync();
                throw;
            }
        }, token);
    }

    private bool CanInstallAutomaticUpdate() =>
        automaticUpdates?.Enabled == true && !exiting && !resetPending && !updatePending
        && (!exitPending || automaticSaving) && !automaticSettingPending && !trackerChangePending && !DisplayChangePending
        && tray is { IsMenuOpen: false, LayoutOperationPending: false } && !planner.Calendar.EditorOpen
        && !planner.Calendar.OperationsPending && !planner.WritesPending
        && !ComponentDispatcher.IsThreadModal && Mouse.Captured is null && !widgets.Any(widget => widget.IsMoving)
        && WindowsUpdateSafety.IsIdleFor(AutomaticUpdateIdle) && !WindowsUpdateSafety.IsFullscreenOrPresenting();

    private async Task InstallAutomaticUpdateAsync(StagedAutomaticUpdate staged, CancellationToken token)
    {
        automaticSaving = true;
        try
        {
            RequireSafeAutomaticInstall();
            await SaveAndExitAsync(async () =>
            {
                RequireSafeAutomaticInstall();
                await UpdateHandoff.StartAsync(staged.Id, staged.Executable, staged.Release, token, async () =>
                {
                    RequireSafeAutomaticInstall();
                    await automaticUpdateSettings.RecordAttemptAsync(staged.Release.Version);
                    staged.AttemptRecorded = true;
                }, RequireSafeAutomaticInstall);
                staged.HandedOff = true;
            });
        }
        finally
        {
            automaticSaving = false;
            if (staged.AttemptRecorded && !staged.HandedOff)
                await automaticUpdateSettings.RecordAttemptAsync(staged.LastAttempt);
        }

        void RequireSafeAutomaticInstall()
        {
            token.ThrowIfCancellationRequested();
            if (!CanInstallAutomaticUpdate()) throw new AutomaticUpdateDeferredException();
        }
    }

    private sealed class StagedAutomaticUpdate(Guid id, string executable, UpdateRelease release, Version? lastAttempt) : IAsyncDisposable
    {
        internal Guid Id { get; } = id;
        internal string Executable { get; } = executable;
        internal UpdateRelease Release { get; } = release;
        internal Version? LastAttempt { get; } = lastAttempt;
        internal UpdateStaging Stage { get; } = new(UpdateStaging.Root, id, create: true);
        internal bool AttemptRecorded { get; set; }
        internal bool HandedOff { get; set; }

        public ValueTask DisposeAsync()
        {
            Stage.Dispose();
            return HandedOff ? ValueTask.CompletedTask : new(Task.Run(() =>
                UpdateStaging.Cleanup(UpdateStaging.Root, Id, inUse: UpdateHandoff.IsRunning)));
        }
    }
}
