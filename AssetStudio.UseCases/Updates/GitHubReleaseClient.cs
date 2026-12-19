#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Updates;

public interface IGitHubReleaseClient
{
    Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default);

    Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default);

    Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default);

    Task DownloadFileAsync(
        string url,
        string destinationFilePath,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Lightweight GitHub Releases REST API client using built-in <see cref="HttpClient"/> and
/// <see cref="System.Text.Json"/>, enforcing HTTPS and trusted GitHub asset hosts.
/// </summary>
public sealed class GitHubReleaseClient : IGitHubReleaseClient, IDisposable
{
    private static readonly string[] TrustedHosts =
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com",
        "codeload.github.com"
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _owner;
    private readonly string _repository;
    private readonly Uri _apiBaseUri;
    private readonly bool _allowCustomHosts;

    public GitHubReleaseClient(
        string userAgentVersion = "0.26.0",
        string owner = AppUpdateEnvironmentDetector.DefaultRepositoryOwner,
        string repository = AppUpdateEnvironmentDetector.DefaultRepositoryName,
        HttpMessageHandler? handler = null,
        Uri? apiBaseUri = null,
        bool allowCustomHosts = false)
    {
        _owner = string.IsNullOrWhiteSpace(owner) ? AppUpdateEnvironmentDetector.DefaultRepositoryOwner : owner.Trim();
        _repository = string.IsNullOrWhiteSpace(repository) ? AppUpdateEnvironmentDetector.DefaultRepositoryName : repository.Trim();
        _apiBaseUri = apiBaseUri ?? new Uri("https://api.github.com/", UriKind.Absolute);
        _allowCustomHosts = allowCustomHosts;

        _httpClient = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _ownsHttpClient = true;
        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AssetStudio", SanitizeUserAgentVersion(userAgentVersion)));
        _httpClient.DefaultRequestHeaders.Accept.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
    }

    public async Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
    {
        var relative = includePrereleases
            ? $"repos/{_owner}/{_repository}/releases?per_page=20"
            : $"repos/{_owner}/{_repository}/releases/latest";
        var requestUri = new Uri(_apiBaseUri, relative);
        ValidateUri(requestUri);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        using var response = await _httpClient.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            var single = ParseReleaseElement(document.RootElement);
            return single != null && !single.IsDraft && (includePrereleases || !single.IsPrerelease)
                ? single
                : null;
        }

        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            var releases = new List<GitHubReleaseInfo>();
            foreach (var elem in document.RootElement.EnumerateArray())
            {
                var parsed = ParseReleaseElement(elem);
                if (parsed == null || parsed.IsDraft)
                {
                    continue;
                }

                if (!includePrereleases && parsed.IsPrerelease)
                {
                    continue;
                }

                releases.Add(parsed);
            }

            return releases
                .OrderByDescending(static r => r.Version)
                .ThenByDescending(static r => r.PublishedAtUtc ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
        }

        return null;
    }

    public async Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tagOrVersion))
        {
            throw new ArgumentException("Release tag or version is required.", nameof(tagOrVersion));
        }

        var trimmed = tagOrVersion.Trim();
        if (!IsSafeTagToken(trimmed))
        {
            throw new ArgumentException($"Invalid release tag or version '{tagOrVersion}'.", nameof(tagOrVersion));
        }

        var candidates = new List<string>(2);
        if (SemanticVersion.TryParse(trimmed, out var parsed) && parsed != null)
        {
            var prefixed = parsed.PrefixedString;
            candidates.Add(prefixed);
            if (!string.Equals(prefixed, trimmed, StringComparison.Ordinal))
            {
                candidates.Add(trimmed);
            }
        }
        else
        {
            candidates.Add(trimmed);
        }

        foreach (var candidate in candidates)
        {
            var relative = $"repos/{_owner}/{_repository}/releases/tags/{Uri.EscapeDataString(candidate)}";
            var requestUri = new Uri(_apiBaseUri, relative);
            ValidateUri(requestUri);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            using var response = await _httpClient.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                continue;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            var release = ParseReleaseElement(document.RootElement);
            return release != null && !release.IsDraft ? release : null;
        }

        return null;
    }

    private static bool IsSafeTagToken(string tag)
    {
        if (tag.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < tag.Length; i++)
        {
            var c = tag[i];
            var ok = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c is '.' or '-' or '_' or '+';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public async Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
    {
        var uri = ParseAndValidateDownloadUri(url);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(
        string url,
        string destinationFilePath,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var uri = ParseAndValidateDownloadUri(url);
        var destDir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var fileStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = 0;
        var lastReportedBytes = -1L;

        progress?.Report(new AppUpdateDownloadProgress(0, totalBytes, "Downloading update package..."));

        while (true)
        {
            var bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (bytesRead <= 0)
            {
                break;
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            totalRead += bytesRead;

            if (totalRead - lastReportedBytes >= 65536 || (totalBytes.HasValue && totalRead >= totalBytes.Value))
            {
                lastReportedBytes = totalRead;
                progress?.Report(new AppUpdateDownloadProgress(totalRead, totalBytes, "Downloading update package..."));
            }
        }

        await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        fileStream.Flush(flushToDisk: true);
        progress?.Report(new AppUpdateDownloadProgress(totalRead, totalBytes ?? totalRead, "Download complete."));
    }

    public static GitHubReleaseInfo? ParseReleaseElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var tagName = GetString(element, "tag_name");
        if (string.IsNullOrWhiteSpace(tagName) || !SemanticVersion.TryParse(tagName, out var version) || version == null)
        {
            return null;
        }

        var name = GetString(element, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = tagName;
        }

        var body = GetString(element, "body");
        var htmlUrl = GetString(element, "html_url");
        var isPrerelease = GetBool(element, "prerelease") || version.IsPrerelease;
        var isDraft = GetBool(element, "draft");

        DateTimeOffset? publishedAt = null;
        var publishedRaw = GetString(element, "published_at");
        if (!string.IsNullOrWhiteSpace(publishedRaw)
            && DateTimeOffset.TryParse(publishedRaw, out var parsedDate))
        {
            publishedAt = parsedDate.ToUniversalTime();
        }

        var assets = new List<GitHubReleaseAsset>();
        if (element.TryGetProperty("assets", out var assetsElem) && assetsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetElem in assetsElem.EnumerateArray())
            {
                var assetName = GetString(assetElem, "name");
                var downloadUrl = GetString(assetElem, "browser_download_url");
                if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(downloadUrl))
                {
                    continue;
                }

                var size = assetElem.TryGetProperty("size", out var sizeElem) && sizeElem.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : 0L;
                var contentType = GetString(assetElem, "content_type");
                assets.Add(new GitHubReleaseAsset(assetName, downloadUrl, size, contentType));
            }
        }

        return new GitHubReleaseInfo(
            TagName: tagName,
            Version: version,
            Name: name,
            Body: body,
            HtmlUrl: htmlUrl,
            IsPrerelease: isPrerelease,
            IsDraft: isDraft,
            PublishedAtUtc: publishedAt,
            Assets: assets);
    }

    private Uri ParseAndValidateDownloadUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"Invalid update download URL: '{url}'.");
        }

        ValidateUri(uri);
        return uri;
    }

    private void ValidateUri(Uri uri)
    {
        if (_allowCustomHosts)
        {
            return;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing non-HTTPS update URL: '{uri}'.");
        }

        var host = uri.Host;
        var trusted = TrustedHosts.Any(h =>
            string.Equals(host, h, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
        if (!trusted)
        {
            throw new InvalidOperationException($"Refusing untrusted update download host '{host}'.");
        }
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;
    }

    private static bool GetBool(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.True;
    }

    private static string SanitizeUserAgentVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "0.26.0";
        }

        var cleaned = new string(version.Trim().Where(static c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return string.IsNullOrEmpty(cleaned) ? "0.26.0" : cleaned;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
