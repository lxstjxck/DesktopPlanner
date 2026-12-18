using System.Net.Http;
using System.Threading.Channels;
using DesktopPlanner.App;
using DesktopPlanner.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DesktopPlanner.Update.Tests;

public sealed class AutomaticUpdatesTests
{
    [Fact]
    public async Task PersistsOptInAndOptOutAcrossStoreReopen()
    {
        var directory = Directory.CreateTempSubdirectory("DesktopPlanner-auto-settings-");
        var path = Path.Combine(directory.FullName, "planner.db");
        try
        {
            using (var initial = new SqlitePlannerStore(path))
            {
                var settings = new AutomaticUpdateSettings(initial);
                await initial.InitializeAsync();
                Assert.False(await settings.IsEnabledAsync());
                await settings.SetEnabledAsync(true);
            }
            using (var reopened = new SqlitePlannerStore(path))
            {
                var settings = new AutomaticUpdateSettings(reopened);
                Assert.True(await settings.IsEnabledAsync());
                await settings.SetEnabledAsync(false);
            }
            using var final = new SqlitePlannerStore(path);
            var finalSettings = new AutomaticUpdateSettings(final);
            Assert.False(await finalSettings.IsEnabledAsync());
            var version = new Version(2, 0, 0);
            await finalSettings.RecordAttemptAsync(version);
            Assert.Equal(version, await finalSettings.LastAttemptAsync());
        }
        finally
        {
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString());
            SqliteConnection.ClearPool(pool);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartsOnlyAfterOptInAndCancelsScheduledCheckOnOptOut()
    {
        var clock = new TestDelay();
        using var updates = Create(clock, _ => throw new InvalidOperationException("Unexpected release check"));
        Assert.False(updates.Enabled);
        Assert.False(clock.HasWait);
        updates.SetEnabled(true);
        var first = await clock.TakeAsync(AutomaticUpdates<Stage>.FirstCheck);
        updates.SetEnabled(false);
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(updates.Enabled);
        updates.SetEnabled(true);
        await clock.TakeAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task OptOutCancelsActiveDownload()
    {
        var clock = new TestDelay();
        var downloading = NewSignal();
        var cancelled = NewSignal();
        using var updates = Create(clock, async token =>
        {
            downloading.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { if (token.IsCancellationRequested) cancelled.SetResult(); }
            return null;
        });
        updates.SetEnabled(true);
        (await clock.TakeAsync(TimeSpan.FromSeconds(60))).Release();
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        updates.SetEnabled(false);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task NoReleaseSchedulesSixHoursAndNewReleaseWaitsForIdle()
    {
        var clock = new TestDelay();
        var stage = new Stage();
        var idle = false;
        var checks = 0;
        var installs = 0;
        using var updates = Create(clock, _ => Task.FromResult(++checks == 1 ? null : stage), () => idle, (candidate, _) =>
        {
            Assert.Same(stage, candidate);
            installs++;
            return Task.CompletedTask;
        });
        updates.SetEnabled(true);
        (await clock.TakeAsync(TimeSpan.FromSeconds(60))).Release();
        (await clock.TakeAsync(TimeSpan.FromHours(6))).Release();
        var firstPoll = await clock.TakeAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, installs);
        firstPoll.Release();
        var secondPoll = await clock.TakeAsync(TimeSpan.FromSeconds(15));
        idle = true;
        secondPoll.Release();
        await stage.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, installs);
    }

    [Fact]
    public async Task ManualUpdateCancelsPendingAutomaticInstallAndWaitsForCleanup()
    {
        var clock = new TestDelay();
        var stage = new Stage();
        using var updates = Create(clock, _ => Task.FromResult<Stage?>(stage), () => false);
        updates.SetEnabled(true);
        (await clock.TakeAsync(TimeSpan.FromSeconds(60))).Release();
        var waiting = await clock.TakeAsync(TimeSpan.FromSeconds(15));
        var manualStarted = NewSignal();
        var manualFinish = NewSignal();
        var manual = updates.RunManualAsync(async () =>
        {
            Assert.True(stage.Disposed.Task.IsCompletedSuccessfully);
            manualStarted.SetResult();
            await manualFinish.Task;
        });
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiting.Token.IsCancellationRequested);
        Assert.False(clock.HasWait);
        manualFinish.SetResult();
        await manual.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.TakeAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task RetriesNetworkFailuresAfterThirtyMinutes()
    {
        var clock = new TestDelay();
        using var updates = Create(clock, _ => throw new HttpRequestException("offline"),
            report: error => Assert.IsType<HttpRequestException>(error));
        updates.SetEnabled(true);
        (await clock.TakeAsync(TimeSpan.FromSeconds(60))).Release();
        await clock.TakeAsync(TimeSpan.FromMinutes(30));
    }

    private static AutomaticUpdates<Stage> Create(TestDelay clock, Func<CancellationToken, Task<Stage?>> download,
        Func<bool>? eligible = null, Func<Stage, CancellationToken, Task>? install = null, Action<Exception>? report = null) =>
        new(download, eligible ?? (() => true), install ?? ((_, _) => throw new InvalidOperationException("Unexpected installation")),
            report ?? (ex => throw new InvalidOperationException("Unexpected update failure", ex)), clock.WaitAsync);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Stage : IAsyncDisposable
    {
        internal TaskCompletionSource Disposed { get; } = NewSignal();
        public ValueTask DisposeAsync() { Disposed.SetResult(); return ValueTask.CompletedTask; }
    }

    private sealed record Wait(TimeSpan Duration, CancellationToken Token)
    {
        internal TaskCompletionSource Signal { get; } = NewSignal();
        internal void Release() => Signal.SetResult();
    }

    private sealed class TestDelay
    {
        private readonly Channel<Wait> waits = Channel.CreateUnbounded<Wait>();
        internal bool HasWait => waits.Reader.TryPeek(out _);
        internal Task WaitAsync(TimeSpan duration, CancellationToken token)
        {
            var wait = new Wait(duration, token);
            waits.Writer.TryWrite(wait);
            return wait.Signal.Task.WaitAsync(token);
        }
        internal async Task<Wait> TakeAsync(TimeSpan duration)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var wait = await waits.Reader.ReadAsync(timeout.Token);
            Assert.Equal(duration, wait.Duration);
            return wait;
        }
    }
}
