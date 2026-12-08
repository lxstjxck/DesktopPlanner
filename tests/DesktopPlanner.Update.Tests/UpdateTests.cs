using System.ComponentModel;
using System.Diagnostics;
using DesktopPlanner.App;
using Microsoft.Win32;

namespace DesktopPlanner.Update.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string sandbox = Directory.CreateTempSubdirectory("DesktopPlanner-update-tests-").FullName;
    private static string Self => Path.ChangeExtension(typeof(UpdateTests).Assembly.Location, ".exe");
    private static string JobName() => $@"Global\DesktopPlanner.Update.Test.{Guid.NewGuid():N}";

    [Fact]
    public void StagePinsDirectoriesAndVerifiedFileUntilReleased()
    {
        var root = Path.Combine(sandbox, "stage");
        var id = Guid.NewGuid();
        var directory = UpdateStaging.DirectoryFor(root, id);
        var installer = Path.Combine(directory, "DesktopPlanner-Setup-2.0.0-win-x64.exe");
        using (var stage = new UpdateStaging(root, id, create: true))
        {
            File.WriteAllText(installer, "fixture");
            using var verified = UpdateStaging.OpenVerifiedFile(installer);
            Assert.Throws<IOException>(() => File.WriteAllText(installer, "different"));
            Assert.Throws<IOException>(() => File.Move(installer, installer + ".old"));
            Assert.Throws<IOException>(() => Directory.Move(directory, directory + ".old"));
            UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(1));
            Assert.True(File.Exists(installer));
        }

        UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(-7));
        Assert.True(File.Exists(installer));
        File.WriteAllText(Path.Combine(directory, "backup.db"), "synthetic");
        UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(1));
        Assert.False(File.Exists(installer));
        Assert.True(File.Exists(Path.Combine(directory, "backup.db")));
        File.Delete(Path.Combine(directory, "backup.db"));
        UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(1), () => true);
        Assert.True(Directory.Exists(directory));
        UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(1), () => false);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void RejectsJunctionsAndFileLinks()
    {
        var root = Path.Combine(sandbox, "stage");
        var reference = Path.Combine(sandbox, "fixture.txt");
        File.WriteAllText(reference, "keep");
        var id = Guid.NewGuid();
        using (var stage = new UpdateStaging(root, id, create: true))
        {
            var hardLink = Path.Combine(stage.DirectoryPath, UpdateStaging.HelperName);
            MakeLink("/H", hardLink, reference);
            Assert.Throws<IOException>(() => UpdateStaging.OpenVerifiedFile(hardLink));
            File.Delete(hardLink);
            if (Equals(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock",
                    "AllowDevelopmentWithoutDevLicense", 0), 1))
            {
                var symlink = Path.Combine(stage.DirectoryPath, UpdateStaging.HelperName);
                File.CreateSymbolicLink(symlink, reference);
                Assert.Throws<IOException>(() => UpdateStaging.OpenVerifiedFile(symlink));
                File.Delete(symlink);
            }
        }
        var outside = Directory.CreateDirectory(Path.Combine(sandbox, "outside")).FullName;
        var linkId = Guid.NewGuid();
        var junction = UpdateStaging.DirectoryFor(root, linkId);
        MakeLink("/J", junction, outside);
        try
        {
            Assert.Throws<IOException>(() => new UpdateStaging(root, linkId, create: false));
            UpdateStaging.Sweep(root, DateTime.UtcNow.AddDays(1));
            Assert.True(Directory.Exists(junction));
            Assert.Equal("keep", File.ReadAllText(reference));
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void RejectsAnExistingRootWithoutThePrivateAcl()
    {
        var root = Directory.CreateDirectory(Path.Combine(sandbox, "ordinary")).FullName;
        Assert.Throws<IOException>(() => new UpdateStaging(root, Guid.NewGuid(), create: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallerFailureCanBeRetriedOrDeclined(bool retry)
    {
        var job = JobName();
        var attempts = new List<bool>();
        var decisions = new List<bool>();
        var updated = await UpdateInstaller.RunWithRetryAsync(async second =>
        {
            attempts.Add(second);
            var code = await UpdateInstaller.RunAsync(Self, ["exit", second ? "0" : "17"], () => { }, job);
            Assert.Equal(second ? 0 : 17, code);
            return code == 0 ? null : "setup failed";
        }, error =>
        {
            Assert.Equal("setup failed", error);
            return retry;
        }, decisions.Add);
        Assert.Equal(retry, updated);
        Assert.Equal(retry ? [false, true] : new[] { false }, attempts);
        Assert.Equal([retry], decisions);
        Assert.False(UpdateInstaller.IsRunning(job));
    }

    [Fact]
    public async Task SlowInstallerWarnsAndBlocksAnotherSetup()
    {
        var job = JobName();
        var warned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = Path.Combine(sandbox, "ready");
        var release = Path.Combine(sandbox, "release");
        var running = UpdateInstaller.RunAsync(Self, ["wait", ready, release], () => warned.TrySetResult(), job,
            TimeSpan.FromMilliseconds(10));
        try
        {
            await warned.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(UpdateInstaller.IsRunning(job));
            Assert.False(running.IsCompleted);
            await Assert.ThrowsAsync<Win32Exception>(() => UpdateInstaller.RunAsync(Self, ["exit", "0"], () => { }, job));
        }
        finally { File.WriteAllText(release, "done"); }
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(12)));
        Assert.False(UpdateInstaller.IsRunning(job));
    }

    [Fact]
    public async Task ActiveSetupSurvivesItsHelperAndKeepsTheGate()
    {
        var job = JobName();
        var ready = Path.Combine(sandbox, "ready");
        var release = Path.Combine(sandbox, "release");
        using var helper = Start(Self, "helper", job, ready, release);
        try
        {
            await WaitForAsync(() => File.Exists(ready));
            helper.Kill();
            await helper.WaitForExitAsync();
            Assert.True(UpdateInstaller.IsRunning(job));
        }
        finally { File.WriteAllText(release, "done"); }
        await WaitForAsync(() => !UpdateInstaller.IsRunning(job));
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is ["helper", var job, var ready, var release])
            return await UpdateInstaller.RunAsync(Self, ["wait", ready, release], () => { }, job);
        if (args is ["wait", var signal, var stop])
        {
            File.WriteAllText(signal, "ready");
            await WaitForAsync(() => File.Exists(stop));
            return 0;
        }
        // Optional isolated Inno fixture used for local release QA.
        if (args is ["inno", var installer, .. var switches])
        {
            using var verified = UpdateStaging.OpenVerifiedFile(installer);
            return await UpdateInstaller.RunAsync(installer, switches, () => { }, JobName());
        }
        return args is ["exit", var code] ? int.Parse(code) : 1;
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done()) await Task.Delay(50, timeout.Token);
    }

    private static void MakeLink(string kind, string link, string target)
    {
        using var cmd = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d", "/c", "mklink", kind, link, target);
        Assert.True(cmd.WaitForExit(5000));
        Assert.Equal(0, cmd.ExitCode);
    }

    private static Process Start(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    public void Dispose() => Directory.Delete(sandbox, recursive: true);
}
