using System.Diagnostics;
using System.IO;
using System.Net.Http;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

internal sealed class AutomaticUpdateDeferredException : Exception;

// Owned by the WPF dispatcher. Only the download and staging I/O run off-dispatcher.
internal sealed class AutomaticUpdates<T>(
    Func<CancellationToken, Task<T?>> download,
    Func<bool> canInstall,
    Func<T, CancellationToken, Task> install,
    Action<Exception> report,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IDisposable where T : class, IAsyncDisposable
{
    internal static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    internal static readonly TimeSpan NetworkRetry = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan SafetyPoll = TimeSpan.FromSeconds(15);
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private CancellationTokenSource? active;
    private Task running = Task.CompletedTask;
    private bool manual, disposed;
    private DateTimeOffset retryAfter;
    internal bool Enabled { get; private set; }

    internal void SetEnabled(bool enabled)
    {
        if (Enabled == enabled || disposed) return;
        Enabled = enabled;
        if (enabled) Start();
        else active?.Cancel();
    }

    internal async Task RunManualAsync(Func<Task> action)
    {
        if (manual || disposed) return;
        manual = true;
        try
        {
            active?.Cancel();
            await running;
            if (!disposed) await action();
        }
        finally
        {
            manual = false;
            Start();
        }
    }

    private void Start()
    {
        if (!Enabled || manual || disposed) return;
        var source = new CancellationTokenSource();
        var previous = running;
        active = source;
        running = RunAsync(previous, source);
    }

    private async Task RunAsync(Task previous, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            await previous;
            var next = FirstCheck;
            while (true)
            {
                var rateLimitDelay = retryAfter - DateTimeOffset.UtcNow;
                // Task.Delay has a finite maximum even when a server supplies a distant reset date.
                var interval = rateLimitDelay > next ? rateLimitDelay : next;
                await wait(interval > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : interval, token);
                token.ThrowIfCancellationRequested();
                if (retryAfter > DateTimeOffset.UtcNow) continue;
                next = CheckInterval;
                try
                {
                    var checkStarted = Stopwatch.GetTimestamp();
                    await using var staged = await download(token);
                    token.ThrowIfCancellationRequested();
                    if (staged is null) continue;
                    // Refresh long-waiting releases at the regular check interval.
                    while (Stopwatch.GetElapsedTime(checkStarted) < CheckInterval && !canInstall())
                        await wait(SafetyPoll, token);
                    if (Stopwatch.GetElapsedTime(checkStarted) >= CheckInterval)
                    {
                        next = TimeSpan.Zero;
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    await install(staged, token);
                    return;
                }
                catch (AutomaticUpdateDeferredException) { next = FirstCheck; }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    report(ex);
                    if (ex is UpdateNetworkException network)
                    {
                        if (network.RetryAfter is { } retry && retry > retryAfter) retryAfter = retry;
                        next = NetworkRetry;
                    }
                    else if (ex is HttpRequestException or HttpIOException or OperationCanceledException or EndOfStreamException)
                        next = NetworkRetry;
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(active, source)) active = null;
            source.Dispose();
        }
    }

    public void Dispose()
    {
        disposed = true;
        active?.Cancel();
    }
}
