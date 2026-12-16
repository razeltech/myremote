using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace MyRemote.Desktop.Services;

public sealed record ReleaseUpdateInfo(
    string Version,
    string Title,
    string ReleaseUrl,
    string DownloadUrl,
    string AssetName,
    long? AssetSize,
    string? ExpectedSha256);

public sealed record SelfUpdateTarget(bool CanSwapInPlace, string TargetPath, string? OldExeToDelete);

/// <summary>
/// Checks GitHub Releases asynchronously, downloads and verifies SHA-256 digests, and swaps the portable executable safely on restart.
/// </summary>
public static partial class UpdateCheckService
{
    private const string LatestApiUrl = "https://api.github.com/repos/razeltech/myremote/releases/latest";
    private const string FallbackReleasesUrl = "https://github.com/razeltech/myremote/releases/latest";

    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(8));
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(10));

    [GeneratedRegex("^[A-Za-z0-9._-]+\\.exe$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeExeNameRegex();

    [GeneratedRegex("\\b[a-fA-F0-9]{64}\\b", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexRegex();

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyRemote-UpdateCheck/1.0");
        return client;
    }

    public static async Task<ReleaseUpdateInfo?> CheckAsync(string currentVersion, ILogger? logger = null, CancellationToken ct = default)
    {
        try
        {
            using var response = await ApiHttp.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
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
        var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

        string? downloadUrl = null;
        string assetName = $"MyRemote-{latestVersion}.exe";
        long? assetSize = null;
        string? sha256 = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (name is not null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsTrustedGitHubUrl(url))
                {
                    downloadUrl = url;
                    assetName = SanitizeExeFileName(name, latestVersion);
                    if (asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var sz)) assetSize = sz;
                    if (asset.TryGetProperty("digest", out var digestProp))
                    {
                        var digest = digestProp.GetString();
                        if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            sha256 = digest[7..].Trim().ToLowerInvariant();
                        }
                    }
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(sha256) && !string.IsNullOrEmpty(body))
        {
            var match = Sha256HexRegex().Match(body);
            if (match.Success) sha256 = match.Value.ToLowerInvariant();
        }

        var releaseUrl = IsTrustedGitHubUrl(htmlUrl) ? htmlUrl! : FallbackReleasesUrl;
        return new ReleaseUpdateInfo(
            latestVersion,
            string.IsNullOrWhiteSpace(title) ? $"MyRemote {latestVersion}" : title!,
            releaseUrl,
            downloadUrl ?? releaseUrl,
            assetName,
            assetSize,
            sha256);
    }

    public static string SanitizeExeFileName(string? rawName, string version)
    {
        var leaf = Path.GetFileName(rawName ?? string.Empty);
        return SafeExeNameRegex().IsMatch(leaf) ? leaf : $"MyRemote-{version}.exe";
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
        if (clean.Contains('-')) return false; // ignore pre-release tags when comparing stable releases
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

    public static async Task<string> DownloadAndVerifyAsync(
        ReleaseUpdateInfo info,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsTrustedGitHubUrl(info.DownloadUrl) || !info.DownloadUrl.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Release does not have a direct executable asset URL.");
        }

        var stagingDir = Path.Combine(Path.GetTempPath(), "MyRemote-update");
        Directory.CreateDirectory(stagingDir);
        var partPath = Path.Combine(stagingDir, $"{info.AssetName}.part");
        var finalPath = Path.Combine(stagingDir, info.AssetName);
        if (File.Exists(partPath)) File.Delete(partPath);
        if (File.Exists(finalPath)) File.Delete(finalPath);

        try
        {
            using var response = await DownloadHttp.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? info.AssetSize ?? -1L;
            await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var fileStream = File.Create(partPath))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    totalRead += read;
                    if (totalBytes > 0) progress?.Report(Math.Clamp((double)totalRead / totalBytes, 0, 0.99));
                }
            }

            if (!VerifyDownloadedBinary(partPath, hasher.GetHashAndReset(), info.ExpectedSha256))
            {
                throw new InvalidDataException("Downloaded executable failed integrity verification (SHA-256 mismatch or invalid binary).");
            }

            File.Move(partPath, finalPath, overwrite: true);
            progress?.Report(1.0);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { /* ignore */ }
            throw;
        }
    }

    public static bool VerifyDownloadedBinary(string filePath, byte[] actualSha256Bytes, string? expectedSha256Hex)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length < 1024) return false;

        Span<byte> header = stackalloc byte[2];
        using (var fs = File.OpenRead(filePath))
        {
            if (fs.Read(header) < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z') return false;
        }

        if (string.IsNullOrWhiteSpace(expectedSha256Hex)) return true;
        var actualHex = Convert.ToHexString(actualSha256Bytes);
        return string.Equals(actualHex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static SelfUpdateTarget ResolveTarget(string? currentProcessPath, string newAssetName)
    {
        var safeName = SanitizeExeFileName(newAssetName, "update");
        if (string.IsNullOrWhiteSpace(currentProcessPath) ||
            !currentProcessPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateTarget(false, string.Empty, null);
        }

        var exeName = Path.GetFileName(currentProcessPath);
        if (exeName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("testhost.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateTarget(false, string.Empty, null);
        }

        var dir = Path.GetDirectoryName(currentProcessPath);
        if (string.IsNullOrEmpty(dir)) return new SelfUpdateTarget(false, string.Empty, null);

        var targetPath = Path.Combine(dir, safeName);
        var oldToDelete = !string.Equals(currentProcessPath, targetPath, StringComparison.OrdinalIgnoreCase)
            ? currentProcessPath
            : null;
        return new SelfUpdateTarget(true, targetPath, oldToDelete);
    }

    public static bool LaunchSwapAndRestart(string verifiedStagedExePath, SelfUpdateTarget target, int currentPid)
    {
        if (!target.CanSwapInPlace || !File.Exists(verifiedStagedExePath)) return false;

        var stagingDir = Path.GetDirectoryName(verifiedStagedExePath) ?? Path.GetTempPath();
        var scriptPath = Path.Combine(stagingDir, "apply-update.cmd");

        var deleteOldLine = target.OldExeToDelete is { } oldExe
            ? $"if exist \"{oldExe}\" del /F /Q \"{oldExe}\" >nul 2>&1"
            : string.Empty;

        var script = $$"""
            @echo off
            setlocal
            set "PID={{currentPid}}"
            set /a TRIES=0
            :waitloop
            tasklist /FI "PID eq %PID%" 2>NUL | find /I "%PID%" >NUL
            if not errorlevel 1 (
              set /a TRIES+=1
              if %TRIES% GEQ 40 goto swap
              timeout /t 1 /nobreak >NUL
              goto waitloop
            )
            :swap
            copy /Y "{{verifiedStagedExePath}}" "{{target.TargetPath}}" >NUL
            if errorlevel 1 (
              timeout /t 1 /nobreak >NUL
              copy /Y "{{verifiedStagedExePath}}" "{{target.TargetPath}}" >NUL
            )
            if not errorlevel 1 (
              del /F /Q "{{verifiedStagedExePath}}" >nul 2>&1
              {{deleteOldLine}}
              start "" "{{target.TargetPath}}"
            )
            del /F /Q "%~f0" >nul 2>&1
            """;

        File.WriteAllText(scriptPath, script);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        return true;
    }
}
