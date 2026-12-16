using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MyRemote.Desktop.Services;

public sealed record ReleaseUpdateInfo(string Version, string Title, string ReleaseUrl, string DownloadUrl);

/// <summary>
/// Checks GitHub Releases asynchronously for a newer MyRemote release without blocking startup or downloading files automatically.
/// </summary>
public static class UpdateCheckService
{
    private const string LatestApiUrl = "https://api.github.com/repos/razeltech/myremote/releases/latest";
    private const string FallbackReleasesUrl = "https://github.com/razeltech/myremote/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyRemote-UpdateCheck/1.0");
        return client;
    }

    public static async Task<ReleaseUpdateInfo?> CheckAsync(string currentVersion, ILogger? logger = null, CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return ParseLatestReleaseJson(doc.RootElement, currentVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "Update check skipped");
            return null;
        }
    }

    public static ReleaseUpdateInfo? ParseLatestReleaseJson(JsonElement root, string currentVersion)
    {
        if (root.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean()) return null;

        var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag)) return null;
        if (!TryParseNewerVersion(currentVersion, tag, out var latestVersion)) return null;

        var title = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
        var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() : null;
        string? downloadUrl = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (name is not null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsTrustedGitHubUrl(url))
                {
                    downloadUrl = url;
                    break;
                }
            }
        }

        var releaseUrl = IsTrustedGitHubUrl(htmlUrl) ? htmlUrl! : FallbackReleasesUrl;
        return new ReleaseUpdateInfo(
            latestVersion,
            string.IsNullOrWhiteSpace(title) ? $"MyRemote {latestVersion}" : title!,
            releaseUrl,
            downloadUrl ?? releaseUrl);
    }

    public static bool TryParseNewerVersion(string currentVersion, string latestTag, out string normalizedLatest)
    {
        normalizedLatest = string.Empty;
        if (!TryParseSemVer(currentVersion, out var cur) || !TryParseSemVer(latestTag, out var latest)) return false;
        if (latest <= cur) return false;
        normalizedLatest = $"{latest.Major}.{latest.Minor}.{latest.Build}";
        return true;
    }

    private static bool TryParseSemVer(string raw, out Version parsed)
    {
        parsed = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V')) clean = clean[1..];
        var dash = clean.IndexOf('-');
        if (dash >= 0) return false; // ignore pre-release tags when comparing stable releases
        if (!Version.TryParse(clean, out var v)) return false;
        parsed = new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
        return true;
    }

    public static bool IsTrustedGitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/razeltech/myremote/", StringComparison.OrdinalIgnoreCase);

    public static void OpenTrustedUrl(string url)
    {
        if (!IsTrustedGitHubUrl(url)) return;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
