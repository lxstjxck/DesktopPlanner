using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.Infrastructure.Tests;

public sealed class GitHubUpdatesTests
{
    private const string RepoUrl = "https://github.com/lxstjxck/DesktopPlanner/releases/download/v1.10.0/";
    private const string Name = "DesktopPlanner-Setup-1.10.0-win-x64.exe";
    private static readonly byte[] Installer = "mock installer"u8.ToArray();
    private static readonly byte[] Checksum = Encoding.UTF8.GetBytes($"{Hash(Installer)}  {Name}\n");

    [Theory]
    [InlineData("v1.10.0", "1.9.9", false, false, true)]
    [InlineData("1.10.0", "1.9.9.0", false, false, true)]
    [InlineData("v1.10.0", "1.10.0.0", false, false, false)]
    [InlineData("v1.10.0", "2.0.0", false, false, false)]
    [InlineData("v1.10.0", "1.9.9", true, false, false)]
    [InlineData("v1.10.0-rc.1", "1.9.9", false, true, false)]
    public async Task ChoosesOnlyNewerStableVersions(string tag, string current, bool draft, bool prerelease, bool available)
    {
        using var client = CreateClient(_ => Release(tag, draft, prerelease));
        var update = await new GitHubUpdates(client).CheckAsync(Version.Parse(current), default);
        Assert.Equal(available, update is not null);
    }

    [Theory]
    [InlineData("v1.10.0-rc.1")]
    [InlineData("1.10.0.1")]
    [InlineData("1.010.0")]
    [InlineData("1.10")]
    [InlineData("1.2147483648.0")]
    public void RejectsUnsupportedTags(string tag) => Assert.Null(GitHubUpdates.ParseTag(tag));

    [Fact]
    public async Task SelectsMatchingX64InstallerAndItsChecksum()
    {
        using var client = CreateClient(_ => Release(assets:
            [Asset(Name.Replace("x64", "arm64")), Asset(Name.Replace("1.10.0", "1.9.0")), Asset(Name), Asset(Name + ".sha256")]));
        var update = Assert.IsType<UpdateRelease>(await new GitHubUpdates(client).CheckAsync(new Version(1, 0, 0), default));
        Assert.Equal(RepoUrl + Name, update.Installer.Url.AbsoluteUri);
        Assert.Equal(RepoUrl + Name + ".sha256", update.Checksum.Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("wrong-host")]
    [InlineData("wrong-repo")]
    [InlineData("wrong-tag")]
    [InlineData("missing-digest")]
    [InlineData("missing-checksum")]
    [InlineData("duplicate")]
    public async Task RejectsInvalidAssetMetadata(string reason)
    {
        var assets = new List<object>
        {
            reason switch
            {
                "wrong-host" => Asset(Name, urlBase: "https://example.com/"),
                "wrong-repo" => Asset(Name, urlBase: RepoUrl.Replace("lxstjxck", "fork")),
                "wrong-tag" => Asset(Name, urlBase: RepoUrl.Replace("1.10.0", "1.11.0")),
                "missing-digest" => Asset(Name, digest: ""),
                _ => Asset(Name)
            }
        };
        if (reason != "missing-checksum") assets.Add(Asset(Name + ".sha256"));
        if (reason == "duplicate") assets.Add(Asset(Name));
        using var client = CreateClient(_ => Release(assets: assets.ToArray()));
        await Assert.ThrowsAsync<UpdateException>(() => new GitHubUpdates(client).CheckAsync(new Version(1, 0, 0), default));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("installer-hash")]
    [InlineData("installer-size")]
    [InlineData("checksum-hash")]
    [InlineData("checksum-disagrees")]
    [InlineData("checksum-filename")]
    [InlineData("unsafe-redirect")]
    public async Task ValidatesDownloadBeforeReturning(string scenario)
    {
        var checksum = scenario switch
        {
            "checksum-disagrees" => Encoding.UTF8.GetBytes($"{new string('0', 64)}  {Name}\n"),
            "checksum-filename" => Encoding.UTF8.GetBytes($"{Hash(Installer)}  another.exe\n"),
            _ => Checksum
        };
        using var client = CreateClient(uri => uri.Host switch
        {
            "api.github.com" => Release(assets:
                [Asset(Name), Asset(Name + ".sha256", data: checksum, digest: scenario == "checksum-hash" ? Hash(Installer) : null)]),
            "github.com" => Redirect(new Uri(scenario == "unsafe-redirect"
                ? "http://release-assets.githubusercontent.com/file" : "https://release-assets.githubusercontent.com" + uri.AbsolutePath)),
            "release-assets.githubusercontent.com" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal) ? checksum
                    : scenario switch
                    {
                        "installer-hash" => new byte[Installer.Length],
                        "installer-size" => Installer[..^1],
                        _ => Installer
                    })
            },
            _ => throw new InvalidOperationException("Unexpected request.")
        });
        var updater = new GitHubUpdates(client);
        var update = Assert.IsType<UpdateRelease>(await updater.CheckAsync(new Version(1, 0, 0), default));
        var directory = Directory.CreateTempSubdirectory("DesktopPlanner-UpdateTest-");
        try
        {
            var path = Path.Combine(directory.FullName, Name);
            var progress = new RecordingProgress();
            if (scenario == "valid")
            {
                await updater.DownloadAsync(update, path, progress, default);
                Assert.Equal(Installer, await File.ReadAllBytesAsync(path));
                Assert.Equal(100, progress.LastValue);
            }
            else
            {
                await Assert.ThrowsAsync<UpdateException>(() => updater.DownloadAsync(update, path, progress, default));
                if (scenario.StartsWith("checksum", StringComparison.Ordinal) || scenario == "unsafe-redirect")
                    Assert.False(File.Exists(path));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ReportsGitHubRateLimit(HttpStatusCode status)
    {
        using var client = CreateClient(_ => new HttpResponseMessage(status));
        var error = await Assert.ThrowsAsync<UpdateNetworkException>(() => new GitHubUpdates(client).CheckAsync(new Version(1, 0, 0), default));
        Assert.Contains("GitHub ограничил", error.Message);
    }

    [Fact]
    public async Task HonorsLaterOfRetryAfterAndGitHubReset()
    {
        var reset = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
        using var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(45));
            response.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        });
        var error = await Assert.ThrowsAsync<UpdateNetworkException>(() => new GitHubUpdates(client).CheckAsync(new Version(1, 0, 0), default));
        Assert.Equal(reset, error.RetryAfter);
    }

    [Fact]
    public async Task ReportsNetworkFailureAndHonorsCancellation()
    {
        using var client = CreateClient(_ => throw new HttpRequestException("offline"));
        var updates = new GitHubUpdates(client);
        await Assert.ThrowsAsync<HttpRequestException>(() => updates.CheckAsync(new Version(1, 0, 0), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updates.CheckAsync(new Version(1, 0, 0), new CancellationToken(true)));
    }

    [Fact]
    public async Task HandlesMissingReleaseAndHttpTimeout()
    {
        using var missing = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await new GitHubUpdates(missing).CheckAsync(new Version(1, 0, 0), default));

        using var stalled = new HttpClient(new StalledHandler()) { Timeout = TimeSpan.FromMilliseconds(100) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitHubUpdates(stalled).CheckAsync(new Version(1, 0, 0), default));
    }

    [Fact]
    public async Task CancelsDownloadWaitingForAsset()
    {
        using var handler = new StalledHandler(respondWithRelease: true);
        using var client = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var updates = new GitHubUpdates(client);
        var release = Assert.IsType<UpdateRelease>(await updates.CheckAsync(new Version(1, 0, 0), default));
        var path = Path.Combine(Path.GetTempPath(), $"DesktopPlanner-DownloadTest-{Guid.NewGuid():N}.exe");
        var download = updates.DownloadAsync(release, path, new RecordingProgress(), cancellation.Token);
        await handler.AssetRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(File.Exists(path));
    }

    private static object Asset(string name, string? urlBase = null, byte[]? data = null, string? digest = null)
    {
        data ??= name.EndsWith(".sha256", StringComparison.Ordinal) ? Checksum : Installer;
        return new
        {
            name, state = "uploaded", size = data.Length, digest = $"sha256:{digest ?? Hash(data)}",
            browser_download_url = (urlBase ?? RepoUrl) + name
        };
    }

    private static HttpResponseMessage Release(string tag = "v1.10.0", bool draft = false, bool prerelease = false, object[]? assets = null) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease, body = "Fixture",
                assets = assets ?? [Asset(Name, RepoUrl.Replace("v1.10.0", tag)), Asset(Name + ".sha256", RepoUrl.Replace("v1.10.0", tag))]
            }))
        };

    private static HttpResponseMessage Redirect(Uri url) => new(HttpStatusCode.Redirect) { Headers = { Location = url } };
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static HttpClient CreateClient(Func<Uri, HttpResponseMessage> respond) => new(new TestHandler(respond));

    private sealed class RecordingProgress : IProgress<int>
    {
        public int LastValue { get; private set; }
        public void Report(int value) => LastValue = value;
    }

    private sealed class TestHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private sealed class StalledHandler(bool respondWithRelease = false) : HttpMessageHandler
    {
        internal TaskCompletionSource AssetRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "api.github.com" && respondWithRelease) return Release();
            AssetRequested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The delay should have been cancelled.");
        }
    }
}
