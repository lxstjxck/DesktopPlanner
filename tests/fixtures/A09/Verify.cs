using DesktopPlanner.Infrastructure;

var root = Environment.GetEnvironmentVariable("DESKTOPPLANNER_A09_FIXTURE")!;
var updater = new GitHubUpdates();
var release = await updater.CheckAsync(new Version(1, 0, 2), default);
if (release is null || release.Version != new Version(1, 0, 3) || await updater.CheckAsync(release.Version, default) is not null)
    throw new InvalidOperationException("Unexpected local release metadata.");

using var work = new TemporaryFiles(root);
await updater.DownloadAsync(release, work.Download, new Progress<int>(), default);
await using (var stream = File.OpenRead(work.Download))
    if (!await GitHubUpdates.VerifyAsync(stream, release.InstallerSha256, default))
        throw new InvalidOperationException("Downloaded fixture hash differs.");

using (File.Create(work.Corrupt)) { }
try
{
    await updater.DownloadAsync(release, work.Rejected, new Progress<int>(), default);
}
catch (UpdateException) when (File.Exists(work.Rejected))
{
    // Presence of the downloaded file demonstrates rejection after reading the payload.
    Console.WriteLine("PASS: offline release, asset and checksum accepted; modified installer rejected.");
    return;
}
throw new InvalidOperationException("Modified installer was not rejected.");

sealed class TemporaryFiles(string root) : IDisposable
{
    internal string Download { get; } = Path.Combine(root, "verify-download.exe");
    internal string Rejected { get; } = Path.Combine(root, "verify-rejected.exe");
    internal string Corrupt { get; } = Path.Combine(root, "a09-corrupt");

    public void Dispose()
    {
        File.Delete(Download);
        File.Delete(Rejected);
        File.Delete(Corrupt);
    }
}
