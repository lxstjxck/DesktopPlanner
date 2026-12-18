using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopPlanner.Infrastructure;

public sealed class UpdateRelease
{
    internal UpdateRelease(Version version, string notes, UpdateAsset installer, UpdateAsset checksum)
    {
        Version = version;
        Notes = notes;
        Installer = installer;
        Checksum = checksum;
    }

    public Version Version { get; }
    public string Notes { get; }
    public string InstallerSha256 => Installer.Sha256;
    internal UpdateAsset Installer { get; }
    internal UpdateAsset Checksum { get; }
}

internal sealed record UpdateAsset(Uri Url, long Size, string Sha256);

public class UpdateException(string message) : Exception(message);

public sealed class UpdateNetworkException(string message, DateTimeOffset? retryAfter = null) : UpdateException(message)
{
    public DateTimeOffset? RetryAfter { get; } = retryAfter;
}

public sealed partial class GitHubUpdates
{
    private const string Repository = "lxstjxck/DesktopPlanner";
    private const string InstallerPrefix = "DesktopPlanner-Setup-";
    private const long MaxInstallerSize = 1024L * 1024 * 1024;
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private static readonly HttpClient SharedClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient client;

    public GitHubUpdates() : this(SharedClient) { }
    internal GitHubUpdates(HttpClient client) => this.client = client;

    [GeneratedRegex(@"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex StableTag();

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    internal static Version? ParseTag(string? tag) =>
        tag is not null && StableTag().IsMatch(tag) && Version.TryParse(tag.TrimStart('v'), out var version)
            ? version : null;

    public static string InstallerName(Version version) => $"{InstallerPrefix}{version.ToString(3)}-win-x64.exe";

    public async Task<UpdateRelease?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await SendAsync(Latest, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(response);
        using var json = JsonDocument.Parse(await ReadSmallAsync(response, 1024 * 1024, timeout.Token).ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        var tag = release.GetProperty("tag_name").GetString();
        var version = ParseTag(tag) ?? throw new UpdateException("Номер версии релиза имеет неподдерживаемый формат.");
        if (version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;

        var assets = release.GetProperty("assets");
        var installer = InstallerName(version);
        var notes = release.TryGetProperty("body", out var body) ? body.GetString() : null;
        return new UpdateRelease(version, notes ?? "", FindAsset(assets, tag!, installer, MaxInstallerSize),
            FindAsset(assets, tag!, installer + ".sha256", 1024));
    }

    private static UpdateAsset FindAsset(JsonElement assets, string tag, string name, long sizeLimit)
    {
        var matches = assets.EnumerateArray().Where(asset => asset.GetProperty("name").GetString() == name).ToArray();
        if (matches.Length != 1)
            throw new UpdateException($"В релизе должен быть ровно один файл {name}.");

        var asset = matches[0];
        var url = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
        var size = asset.GetProperty("size").GetInt64();
        var digest = asset.GetProperty("digest").GetString();
        if (asset.GetProperty("state").GetString() != "uploaded" || size <= 0 || size > sizeLimit
            || asset.GetProperty("browser_download_url").GetString() != url
            || digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || !Sha256Pattern().IsMatch(digest[7..]))
            throw new UpdateException($"GitHub вернул некорректные метаданные файла {name}.");

        return new UpdateAsset(new Uri(url), size, digest[7..]);
    }

    public async Task DownloadAsync(UpdateRelease release, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        using var checksumResponse = await OpenAssetAsync(release.Checksum.Url, token).ConfigureAwait(false);
        var checksum = await ReadSmallAsync(checksumResponse, (int)release.Checksum.Size, token).ConfigureAwait(false);
        if (checksum.LongLength != release.Checksum.Size || !MatchesHash(SHA256.HashData(checksum), release.Checksum.Sha256))
            throw new UpdateException("Файл контрольной суммы не совпадает с метаданными GitHub.");
        var fields = Encoding.UTF8.GetString(checksum).Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[1].TrimStart(' ', '\t', '*') != InstallerName(release.Version)
            || !string.Equals(fields[0], release.Installer.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("Опубликованная сумма установщика не совпадает с метаданными GitHub.");

        using var response = await OpenAssetAsync(release.Installer.Url, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != release.Installer.Size)
            throw new UpdateException("Размер установщика не совпадает с метаданными релиза.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
        await CopyAsync(input, output, release.Installer.Size, progress, token).ConfigureAwait(false);
        if (output.Length != release.Installer.Size)
            throw new UpdateException("Установщик скачан не полностью.");
        output.Position = 0;
        if (!await VerifyAsync(output, release.Installer.Sha256, token).ConfigureAwait(false))
            throw new UpdateException("Контрольная сумма установщика не совпадает с опубликованной.");
    }

    public static async Task<bool> VerifyAsync(Stream stream, string expected, CancellationToken token) =>
        MatchesHash(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false), expected);

    private static bool MatchesHash(byte[] actual, string expected) =>
        Sha256Pattern().IsMatch(expected) && CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected));

    private async Task<HttpResponseMessage> OpenAssetAsync(Uri url, CancellationToken token)
    {
        // The release path was checked against the pinned repository and release tag.
        var response = await SendAsync(url, token).ConfigureAwait(false);
        if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
        {
            var redirect = response.Headers.Location;
            response.Dispose();
            if (redirect is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }
                || redirect.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new UpdateException("GitHub перенаправил загрузку на недоверенный адрес.");
            response = await SendAsync(redirect, token).ConfigureAwait(false);
        }
        try { EnsureSuccess(response); return response; }
        catch { response.Dispose(); throw; }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("DesktopPlanner");
        if (url == Latest)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        }
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var now = DateTimeOffset.UtcNow;
            var retry = response.Headers.RetryAfter;
            var retryAt = retry?.Date ?? (retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now ? now + delta : now);
            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resets)
                && long.TryParse(resets.FirstOrDefault(), out var epoch) && epoch is > 0 and <= 253402300799)
            {
                var reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
                if (reset > retryAt) retryAt = reset;
            }
            throw new UpdateNetworkException("GitHub ограничил доступ к обновлениям. Повторите попытку позже.", retryAt);
        }
        if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
            throw new UpdateNetworkException($"GitHub вернул ошибку HTTP {(int)response.StatusCode}. Повторите попытку позже.");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new UpdateException($"GitHub вернул ошибку HTTP {(int)response.StatusCode}. Повторите попытку позже.");
    }

    private static async Task<byte[]> ReadSmallAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        await CopyAsync(input, output, limit, null, token).ConfigureAwait(false);
        return output.ToArray();
    }

    private static async Task CopyAsync(Stream input, Stream output, long limit, IProgress<int>? progress,
        CancellationToken token)
    {
        var buffer = new byte[65536];
        long total = 0;
        var lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            total += read;
            if (total > limit) throw new UpdateException("Размер файла превышает ожидаемый.");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            var percent = (int)(total * 100 / limit);
            if (progress is not null && percent != lastPercent)
            {
                progress.Report(percent);
                lastPercent = percent;
            }
        }
    }
}
