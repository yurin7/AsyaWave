using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AsyaWave.Core.Mihomo;

public sealed record AppReleaseInfo(
    string Version,
    string TagName,
    bool IsPrerelease,
    string DownloadUrl,
    string AssetName,
    string? Sha256SumsUrl,
    string ReleaseUrl,
    string BodySummary);

/// <summary>
/// Checks GitHub Releases for AsyaWave application updates (Release or Preview channel),
/// downloads the Windows installer with mirror fallback, and verifies SHA-256 checksums.
/// </summary>
public static partial class AppUpdateService
{
    private const string DefaultRepoApiBaseUrl = "https://api.github.com/repos/yurin7/AsyaWave";

    private static readonly string[] GithubMirrors =
    [
        "",
        "https://ghfast.top/",
        "https://gh-proxy.com/"
    ];

    private static readonly Regex SemVerRegex = MySemVerRegex();

    [GeneratedRegex(@"(?<![0-9A-Za-z])v?(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)(?:-(?<pre>[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*))?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MySemVerRegex();

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var m = SemVerRegex.Match(raw.Trim());
        if (!m.Success)
            return raw.Trim();
        var baseVer = $"{m.Groups["maj"].Value}.{m.Groups["min"].Value}.{m.Groups["pat"].Value}";
        var pre = m.Groups["pre"].Value;
        return string.IsNullOrWhiteSpace(pre) ? baseVer : $"{baseVer}-{pre}";
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion)
    {
        if (!TryParseSemVer(currentVersion, out var cur) || !TryParseSemVer(candidateVersion, out var cand))
            return false;

        if (cand.Major != cur.Major) return cand.Major > cur.Major;
        if (cand.Minor != cur.Minor) return cand.Minor > cur.Minor;
        if (cand.Patch != cur.Patch) return cand.Patch > cur.Patch;

        if (cur.IsPrerelease != cand.IsPrerelease)
            return cur.IsPrerelease && !cand.IsPrerelease; // Stable > Preview of same major.minor.patch

        if (!cur.IsPrerelease && !cand.IsPrerelease)
            return false;

        return cand.PreviewNumber > cur.PreviewNumber;
    }

    public static string? ParseExpectedSha256(string sha256SumsText, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsText) || string.IsNullOrWhiteSpace(assetFileName))
            return null;

        var lines = sha256SumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var hash = parts[0].Trim();
            var name = parts[^1].Trim().TrimStart('*');
            if (string.Equals(name, assetFileName, StringComparison.OrdinalIgnoreCase) &&
                hash.Length == 64 &&
                hash.All(Uri.IsHexDigit))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    public static async Task<(bool Success, AppReleaseInfo? Latest, bool HasUpdate, string Message)> CheckForUpdateAsync(
        HttpClient http,
        string currentVersion,
        string channel,
        CancellationToken ct = default,
        string? repoApiBaseUrl = null)
    {
        bool wantPreview = string.Equals(channel?.Trim(), "preview", StringComparison.OrdinalIgnoreCase);
        var baseUrl = string.IsNullOrWhiteSpace(repoApiBaseUrl) ? DefaultRepoApiBaseUrl : repoApiBaseUrl.TrimEnd('/');

        try
        {
            AppReleaseInfo? chosen = null;

            // Query direct tag/latest endpoint first so rolling preview or latest stable release is never lost beyond page 1.
            var directUrl = wantPreview ? $"{baseUrl}/releases/tags/preview" : $"{baseUrl}/releases/latest";
            using (var directReq = new HttpRequestMessage(HttpMethod.Get, directUrl))
            {
                directReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var directResp = await http.SendAsync(directReq, ct).ConfigureAwait(false);
                if (directResp.IsSuccessStatusCode)
                {
                    var directJson = await directResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var directDoc = JsonDocument.Parse(directJson);
                    if (directDoc.RootElement.ValueKind == JsonValueKind.Object &&
                        TryParseReleaseElement(directDoc.RootElement, wantPreview, out var directInfo))
                    {
                        chosen = directInfo;
                    }
                }
            }

            if (chosen is null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/releases?per_page=30");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return (false, null, false, "GitHub Release 返回格式无效");

                foreach (var rel in doc.RootElement.EnumerateArray())
                {
                    if (!TryParseReleaseElement(rel, wantPreview, out var candidate) || candidate is null)
                        continue;

                    if (chosen is null || IsNewerVersion(chosen.Version, candidate.Version))
                        chosen = candidate;
                }
            }

            if (chosen is null)
                return (true, null, false, wantPreview ? "暂未找到可用的 Preview 安装包" : "暂未找到可用的正式版安装包");

            bool hasUpdate = IsNewerVersion(currentVersion, chosen.Version);
            var cleanCurrent = NormalizeVersion(currentVersion);
            if (string.IsNullOrWhiteSpace(cleanCurrent))
                cleanCurrent = currentVersion;

            var msg = hasUpdate
                ? $"发现新版本 v{chosen.Version}"
                : $"当前已是最新 (v{cleanCurrent} · 远端{(wantPreview ? "预览版" : "正式版")} v{chosen.Version})";
            return (true, chosen, hasUpdate, msg);
        }
        catch (Exception ex)
        {
            return (false, null, false, $"检查更新失败: {ex.Message}");
        }
    }

    private static bool TryParseReleaseElement(JsonElement rel, bool expectedPrerelease, out AppReleaseInfo? info)
    {
        info = null;
        if (rel.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            return false;

        bool isPre = rel.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
        if (expectedPrerelease != isPre)
            return false;

        var tag = rel.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "") : "";
        var releaseName = rel.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? "") : "";
        var releaseUrl = rel.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? "") : "";
        var body = rel.TryGetProperty("body", out var bodyProp) ? (bodyProp.GetString() ?? "") : "";

        if (!rel.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            return false;

        string? installerUrl = null;
        string? installerName = null;
        string? shaUrl = null;

        foreach (var asset in assetsProp.EnumerateArray())
        {
            var assetName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
            var dl = asset.TryGetProperty("browser_download_url", out var du) ? (du.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(dl))
                continue;

            if (assetName.StartsWith("AsyaWave-Setup-", StringComparison.OrdinalIgnoreCase) &&
                assetName.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase))
            {
                installerUrl = dl;
                installerName = assetName;
            }
            else if (string.Equals(assetName, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                shaUrl = dl;
            }
        }

        if (string.IsNullOrWhiteSpace(installerUrl) || string.IsNullOrWhiteSpace(installerName))
            return false;

        var extractedVersion = ExtractVersionFromAssetOrTag(installerName, releaseName, tag);
        if (string.IsNullOrWhiteSpace(extractedVersion))
            return false;

        info = new AppReleaseInfo(
            Version: extractedVersion,
            TagName: tag,
            IsPrerelease: isPre,
            DownloadUrl: installerUrl,
            AssetName: installerName,
            Sha256SumsUrl: shaUrl,
            ReleaseUrl: releaseUrl,
            BodySummary: SummarizeBody(body));
        return true;
    }

    public static async Task<(bool Success, string InstallerPathOrError)> DownloadInstallerAsync(
        HttpClient http,
        AppReleaseInfo release,
        string updatesDir,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(updatesDir);
        var targetPath = Path.Combine(updatesDir, release.AssetName);
        var tempPath = targetPath + ".downloading";

        string? expectedSha = null;
        if (!string.IsNullOrWhiteSpace(release.Sha256SumsUrl))
        {
            progress?.Report("正在获取安装包校验文件...");
            expectedSha = await TryFetchExpectedSha256Async(http, release.Sha256SumsUrl!, release.AssetName, ct).ConfigureAwait(false);
        }

        string? lastErr = null;
        foreach (var mirror in GithubMirrors)
        {
            var url = string.IsNullOrEmpty(mirror) ? release.DownloadUrl : mirror + release.DownloadUrl;
            try
            {
                progress?.Report(string.IsNullOrEmpty(mirror)
                    ? $"正在下载 {release.AssetName}..."
                    : $"直连较慢，尝试镜像下载 {release.AssetName}...");

                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long? totalBytes = resp.Content.Headers.ContentLength;
                await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var local = File.Create(tempPath))
                {
                    var buffer = new byte[65536];
                    long copied = 0;
                    int lastPct = -10;
                    int read;
                    while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        copied += read;
                        if (totalBytes is > 0)
                        {
                            int pct = (int)(copied * 100 / totalBytes.Value);
                            if (pct - lastPct >= 10)
                            {
                                lastPct = pct;
                                progress?.Report($"正在下载更新 {pct}% ({copied / 1048576.0:0.1} / {totalBytes.Value / 1048576.0:0.1} MB)");
                            }
                        }
                    }
                }

                if (new FileInfo(tempPath).Length == 0)
                    throw new IOException("下载文件为空");

                if (!string.IsNullOrWhiteSpace(expectedSha))
                {
                    progress?.Report("正在校验 SHA-256 完整性...");
                    var actualSha = await ComputeSha256Async(tempPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(tempPath); } catch { /* ignore */ }
                        throw new InvalidDataException($"安装包 SHA-256 校验失败 (预期 {expectedSha[..12]}...，实际 {actualSha[..12]}...)");
                    }
                }

                File.Move(tempPath, targetPath, overwrite: true);
                return (true, targetPath);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex.Message;
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
            }
        }

        return (false, $"下载安装包失败: {lastErr ?? "网络异常"}");
    }

    private static async Task<string?> TryFetchExpectedSha256Async(
        HttpClient http,
        string shaUrl,
        string assetName,
        CancellationToken ct)
    {
        foreach (var mirror in GithubMirrors)
        {
            var url = string.IsNullOrEmpty(mirror) ? shaUrl : mirror + shaUrl;
            try
            {
                using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var parsed = ParseExpectedSha256(txt, assetName);
                if (!string.IsNullOrEmpty(parsed))
                    return parsed;
            }
            catch
            {
                // Try next mirror
            }
        }
        return null;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static string ExtractVersionFromAssetOrTag(string assetName, string releaseName, string tag)
    {
        const string prefix = "AsyaWave-Setup-";
        const string suffix = "-win-x64.exe";
        if (assetName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            assetName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            var mid = assetName[prefix.Length..^suffix.Length];
            if (TryParseSemVer(mid, out _))
                return mid;
        }

        var match = Regex.Match(releaseName, @"\d+\.\d+\.\d+(?:-[0-9A-Za-z\.\-]+)?");
        if (match.Success)
            return match.Value;

        return tag.TrimStart('v', 'V');
    }

    private static string SummarizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(6);
        return string.Join(Environment.NewLine, lines);
    }

    private static bool TryParseSemVer(
        string? raw,
        out (int Major, int Minor, int Patch, bool IsPrerelease, int PreviewNumber) parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var m = SemVerRegex.Match(raw.Trim());
        if (!m.Success) return false;

        if (!int.TryParse(m.Groups["maj"].Value, out int maj) ||
            !int.TryParse(m.Groups["min"].Value, out int min) ||
            !int.TryParse(m.Groups["pat"].Value, out int pat))
            return false;

        var pre = m.Groups["pre"].Value;
        bool isPre = !string.IsNullOrWhiteSpace(pre);
        int preNum = 0;
        if (isPre)
        {
            var numMatch = Regex.Match(pre, @"(\d+)\s*$");
            if (numMatch.Success)
                _ = int.TryParse(numMatch.Groups[1].Value, out preNum);
        }

        parsed = (maj, min, pat, isPre, preNum);
        return true;
    }
}
