using System.Net;

namespace DesktopPlanner.Infrastructure;

internal sealed class A09ReleaseSource : HttpMessageHandler
{
    private const string Latest = "https://api.github.com/repos/lxstjxck/DesktopPlanner/releases/latest";
    private const string AssetBase = "https://github.com/lxstjxck/DesktopPlanner/releases/download/v1.0.3/";
    private const string Installer = "DesktopPlanner-Setup-1.0.3-win-x64.exe";

    internal static HttpClient CreateClient() => new(new A09ReleaseSource());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Environment.GetEnvironmentVariable("DESKTOPPLANNER_A09_FIXTURE");
        if (string.IsNullOrEmpty(root)) throw new HttpRequestException("Set DESKTOPPLANNER_A09_FIXTURE to the local A09 kit.");
        var file = request.RequestUri?.AbsoluteUri switch
        {
            Latest => "release.json",
            AssetBase + Installer => Installer,
            AssetBase + Installer + ".sha256" => Installer + ".sha256",
            _ => null
        };
        if (request.Method != HttpMethod.Get || file is null)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        var path = Path.Combine(root, file);
        if (file == Installer && File.Exists(Path.Combine(root, "a09-corrupt")))
        {
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }

        var stream = File.OpenRead(path);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream) { Headers = { ContentLength = stream.Length } }
        });
    }
}
