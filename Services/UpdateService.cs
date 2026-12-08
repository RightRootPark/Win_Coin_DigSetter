using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EncryptionMinerControl.Services;

public record UpdateInfo(
    Version CurrentVersion,
    Version LatestVersion,
    string TagName,
    string ReleaseNotes,
    string AssetName,
    string DownloadUrl,
    long AssetSize,
    string? ExpectedSha256,
    string HtmlUrl,
    bool IsUpdateAvailable);

/// <summary>
/// Thrown when the GitHub REST API reports its rate limit is exhausted (403/429).
/// GitHub API 요청 한도 초과(403/429) 시 발생. ResetUtc까지 API 호출 보류. 261208Pjg
/// </summary>
public sealed class GitHubRateLimitException : InvalidOperationException
{
    public DateTime ResetUtc { get; }

    public GitHubRateLimitException(DateTime resetUtc)
        : base($"GitHub API 요청 한도 초과. {resetUtc.ToLocalTime():HH:mm} 이후 다시 시도하세요.")
    {
        ResetUtc = resetUtc;
    }
}

/// <summary>
/// Checks GitHub Releases, verifies SHA-256 checksums, stages single-file updates, and replaces the running executable.
/// GitHub Releases 조회, SHA-256 무결성 검증, 단일 파일 업데이트 스테이징 및 자가 교체를 담당함.
/// </summary>
public static class UpdateService
{
    private const string AppRepo = "RightRootPark/Win_Coin_DigSetter";
    private const string SrbMinerRepo = "doktor83/SRBMiner-Multi";
    private const string RigelRepo = "rigelminer/rigel";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{AppRepo}/releases/latest";
    private const string SrbMinerLatestReleaseUrl = $"https://api.github.com/repos/{SrbMinerRepo}/releases/latest";
    private const string RigelLatestReleaseUrl = $"https://api.github.com/repos/{RigelRepo}/releases/latest";

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient NoRedirectHttp = CreateNoRedirectHttpClient(TimeSpan.FromSeconds(15));

    // Process-wide API block (UTC) shared by app-update and miner-download fallbacks.
    // 앱 업데이트/마이너 다운로드 API 폴백 공용 차단 시각 (UTC). 261208Pjg
    private static readonly object RateLimitLock = new();
    private static DateTime _apiBlockedUntilUtc = DateTime.MinValue;

    // Extra random delay (s) after reset so many PCs behind one IP do not retry at the same second.
    // 리셋 직후 동일 공인 IP 다수 PC 동시 재요청 분산용 추가 지연 (초). 261208Pjg
    private const int RateLimitJitterMinSec = 30;
    private const int RateLimitJitterMaxSec = 300;

    // Bounds for the computed block window / 차단 시간 하한·상한
    private static readonly TimeSpan RateLimitMinBlock = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RateLimitMaxBlock = TimeSpan.FromHours(2);

    /// <summary>
    /// Raised (on a background thread) when a new or longer API block starts; used to persist it across restarts.
    /// 새 API 차단(또는 연장) 발생 시 알림 (백그라운드 스레드). 재시작 후 유지를 위한 settings.json 저장용. 261208Pjg
    /// </summary>
    public static event Action<DateTime>? ApiRateLimited;

    /// <summary>
    /// Restores a persisted block (UTC) at startup. Past values are ignored; values beyond the max window are clamped.
    /// 저장된 차단 시각 복원. 이미 지난 값은 무시, 최대 차단 범위(2시간 + 지연 상한) 초과 시 잘라냄. 261208Pjg
    /// </summary>
    public static void RestoreApiBlock(DateTime? untilUtc)
    {
        if (untilUtc is not DateTime until) return;
        until = until.Kind switch
        {
            DateTimeKind.Local => until.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(until, DateTimeKind.Utc),
            _ => until
        };

        DateTime now = DateTime.UtcNow;
        if (until <= now) return;
        DateTime maxUntil = now + RateLimitMaxBlock + TimeSpan.FromSeconds(RateLimitJitterMaxSec);
        if (until > maxUntil) until = maxUntil;

        lock (RateLimitLock)
        {
            if (until > _apiBlockedUntilUtc) _apiBlockedUntilUtc = until;
        }
    }

    /// <summary>Non-null while GitHub API calls are suspended. / API 호출 보류 중이면 해제 시각(UTC) 반환.</summary>
    public static DateTime? ApiRateLimitedUntilUtc
    {
        get
        {
            lock (RateLimitLock)
            {
                return DateTime.UtcNow < _apiBlockedUntilUtc ? _apiBlockedUntilUtc : null;
            }
        }
    }

    // GET a GitHub REST API URL with rate-limit awareness; caller disposes the response.
    // 요청 한도 인지형 GitHub API GET. 한도 초과 시 GitHubRateLimitException, 기타 실패 시 HttpRequestException. 261208Pjg
    private static async Task<HttpResponseMessage> GetGitHubApiAsync(string url, CancellationToken ct)
    {
        DateTime? blockedUntil = ApiRateLimitedUntilUtc;
        if (blockedUntil != null) throw new GitHubRateLimitException(blockedUntil.Value);

        var resp = await ApiHttp.GetAsync(url, ct).ConfigureAwait(false);
        if (TryGetRateLimitReset(resp, out DateTime resetUtc))
        {
            resp.Dispose();
            bool extended;
            lock (RateLimitLock)
            {
                extended = resetUtc > _apiBlockedUntilUtc;
                if (extended) _apiBlockedUntilUtc = resetUtc;
                resetUtc = _apiBlockedUntilUtc;
            }
            if (extended)
            {
                try { ApiRateLimited?.Invoke(resetUtc); } catch { /* Listener failure must not mask the rate limit */ }
            }
            throw new GitHubRateLimitException(resetUtc);
        }

        if (!resp.IsSuccessStatusCode)
        {
            var code = resp.StatusCode;
            resp.Dispose();
            throw new HttpRequestException($"GitHub API 응답 오류 ({(int)code} {code}).", null, code);
        }
        return resp;
    }

    // Detects primary/secondary rate limits: 429, or 403 with X-RateLimit-Remaining: 0 / Retry-After.
    // 1차·2차 요청 한도 판별: 429, 또는 Remaining=0/Retry-After가 있는 403. 일반 403(권한)은 제외.
    internal static bool TryGetRateLimitReset(HttpResponseMessage resp, out DateTime resetUtc)
    {
        DateTime now = DateTime.UtcNow;
        resetUtc = now;
        int code = (int)resp.StatusCode;
        if (code != 403 && code != 429) return false;

        bool remainingZero = resp.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) &&
                             rem.FirstOrDefault()?.Trim() == "0";
        var retryAfter = resp.Headers.RetryAfter;
        if (code == 403 && !remainingZero && retryAfter == null) return false;

        DateTime target = now + TimeSpan.FromMinutes(60); // GitHub primary window default / 기본 1시간 창
        if (retryAfter?.Delta is TimeSpan delta) target = now + delta;
        else if (retryAfter?.Date is DateTimeOffset date) target = date.UtcDateTime;
        else if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
                 long.TryParse(reset.FirstOrDefault(), out long epochSec))
        {
            target = DateTimeOffset.FromUnixTimeSeconds(epochSec).UtcDateTime; // Unix epoch (s) / 유닉스 시간(초)
        }

        if (target < now + RateLimitMinBlock) target = now + RateLimitMinBlock;
        if (target > now + RateLimitMaxBlock) target = now + RateLimitMaxBlock;
        resetUtc = target.AddSeconds(Random.Shared.Next(RateLimitJitterMinSec, RateLimitJitterMaxSec + 1));
        return true;
    }

    private static HttpClient CreateNoRedirectHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"EncryptionMinerControl/{GetCurrentVersion().ToString(3)}");
        return client;
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"EncryptionMinerControl/{GetCurrentVersion().ToString(3)}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var raw = Assembly.GetEntryAssembly()?.GetName().Version;
        if (raw == null) return new Version(1, 0, 0);
        int major = Math.Max(0, raw.Major);
        int minor = Math.Max(0, raw.Minor);
        int build = Math.Max(0, raw.Build);
        return new Version(major, minor, build);
    }

    public static bool TryParseTagVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        string cleaned = tag.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOfAny(['-', '+']);
        if (dashIdx >= 0) cleaned = cleaned[..dashIdx];

        if (!Version.TryParse(cleaned, out var parsed)) return false;
        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build));
        return true;
    }

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        // 1. Primary: GitHub web redirect (0 API rate-limit usage) / API 제한 없는 리다이렉트 1순위 조회
        string? tagName = await ResolveLatestTagViaRedirectAsync(AppRepo, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(tagName) && TryParseTagVersion(tagName, out Version latestVersion))
        {
            Version currentVersion = GetCurrentVersion();
            string htmlUrl = $"https://github.com/{AppRepo}/releases/tag/{Uri.EscapeDataString(tagName)}";

            if (latestVersion <= currentVersion)
            {
                return new UpdateInfo(
                    currentVersion,
                    latestVersion,
                    tagName,
                    string.Empty,
                    "EncryptionMinerControl.exe",
                    string.Empty,
                    0,
                    null,
                    htmlUrl,
                    false);
            }

            string exeUrl = $"https://github.com/{AppRepo}/releases/download/{Uri.EscapeDataString(tagName)}/EncryptionMinerControl.exe";
            string shaUrl = $"https://github.com/{AppRepo}/releases/download/{Uri.EscapeDataString(tagName)}/SHA256SUMS.txt";

            var (exeOk, exeSize) = await TryHeadAssetLengthAsync(exeUrl, ct).ConfigureAwait(false);
            if (exeOk)
            {
                string? expectedSha = await FetchExpectedSha256Async(shaUrl, "EncryptionMinerControl.exe", ct).ConfigureAwait(false);
                return new UpdateInfo(
                    currentVersion,
                    latestVersion,
                    tagName,
                    string.Empty,
                    "EncryptionMinerControl.exe",
                    exeUrl,
                    exeSize,
                    expectedSha,
                    htmlUrl,
                    true);
            }
        }

        // 2. Fallback: GitHub REST API (for legacy manual .zip releases) / 구형 수동 ZIP 릴리즈용 폴백
        return await CheckForUpdateViaApiAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> ResolveLatestTagViaRedirectAsync(string repoOwnerAndName, CancellationToken ct)
    {
        string latestWebUrl = $"https://github.com/{repoOwnerAndName}/releases/latest";
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
        {
            try
            {
                using var req = new HttpRequestMessage(method, latestWebUrl);
                using var resp = await NoRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                string? location = resp.Headers.Location?.ToString();
                if (!string.IsNullOrEmpty(location))
                {
                    var match = Regex.Match(location, @"/releases/tag/([^/?#]+)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        return Uri.UnescapeDataString(match.Groups[1].Value);
                    }
                }
            }
            catch { /* Fall through to GET or API fallback */ }
        }
        return null;
    }

    private static async Task<(bool Success, long ContentLength)> TryHeadAssetLengthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await ApiHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, 0);
            return (true, resp.Content.Headers.ContentLength ?? 0);
        }
        catch
        {
            return (false, 0);
        }
    }

    private static async Task<UpdateInfo?> CheckForUpdateViaApiAsync(CancellationToken ct)
    {
        using var resp = await GetGitHubApiAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);

        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
        if (!TryParseTagVersion(tagName, out Version latestVersion))
        {
            return null;
        }

        string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? string.Empty) : string.Empty;
        string notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty) : string.Empty;

        string? exeAssetName = null, exeUrl = null;
        long exeSize = 0;
        string? zipAssetName = null, zipUrl = null;
        long zipSize = 0;
        string? shaSumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                long size = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sv) ? sv : 0;

                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    shaSumsUrl = url;
                }
                else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer exact EncryptionMinerControl.exe over fallback .exe assets
                    if (exeUrl == null || name.Equals("EncryptionMinerControl.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeAssetName = name;
                        exeUrl = url;
                        exeSize = size;
                    }
                }
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("EncryptionMinerControl", StringComparison.OrdinalIgnoreCase))
                {
                    if (zipUrl == null)
                    {
                        zipAssetName = name;
                        zipUrl = url;
                        zipSize = size;
                    }
                }
            }
        }

        string chosenName = exeAssetName ?? zipAssetName ?? string.Empty;
        string chosenUrl = exeUrl ?? zipUrl ?? string.Empty;
        long chosenSize = exeUrl != null ? exeSize : zipSize;

        if (string.IsNullOrEmpty(chosenUrl))
        {
            return null;
        }

        string? expectedSha256 = null;
        if (!string.IsNullOrEmpty(shaSumsUrl))
        {
            expectedSha256 = await FetchExpectedSha256Async(shaSumsUrl, chosenName, ct).ConfigureAwait(false);
        }

        Version currentVersion = GetCurrentVersion();
        bool isUpdateAvailable = latestVersion > currentVersion;

        return new UpdateInfo(
            currentVersion,
            latestVersion,
            tagName,
            notes,
            chosenName,
            chosenUrl,
            chosenSize,
            expectedSha256,
            htmlUrl,
            isUpdateAvailable);
    }

    private static async Task<string?> FetchExpectedSha256Async(string shaSumsUrl, string assetName, CancellationToken ct)
    {
        try
        {
            string text = await ApiHttp.GetStringAsync(shaSumsUrl, ct).ConfigureAwait(false);
            foreach (string rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var match = Regex.Match(rawLine.Trim(), @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
                if (!match.Success) continue;

                string fileName = Path.GetFileName(match.Groups[2].Value.Trim());
                if (fileName.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return match.Groups[1].Value.ToLowerInvariant();
                }
            }
        }
        catch { /* Treat missing or unreadable checksum as unavailable */ }

        return null;
    }

    public static async Task<(string CurrentExePath, string StagedExePath)> DownloadAndStageUpdateAsync(
        UpdateInfo info,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        string? currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            throw new InvalidOperationException("현재 실행 파일 경로(Environment.ProcessPath)를 확인할 수 없음.");
        }

        string appDir = Path.GetDirectoryName(currentExePath)
            ?? throw new InvalidOperationException("실행 디렉터리를 확인할 수 없음.");
        string stagedExePath = Path.Combine(appDir, "EncryptionMinerControl.exe.new");
        string downloadTempPath = info.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetTempPath(), $"emc_dl_{Guid.NewGuid():N}.zip")
            : stagedExePath;

        // SHA-256 is mandatory: retry SHA256SUMS.txt once next to the asset, abort if still missing.
        // SHA-256 필수: 체크섬 누락 시 같은 릴리즈의 SHA256SUMS.txt 1회 재조회, 그래도 없으면 업데이트 중단. 261208Pjg
        string? expectedSha256 = info.ExpectedSha256;
        if (string.IsNullOrEmpty(expectedSha256))
        {
            string? shaUrl = BuildSiblingAssetUrl(info.DownloadUrl, "SHA256SUMS.txt");
            if (shaUrl != null)
            {
                expectedSha256 = await FetchExpectedSha256Async(shaUrl, info.AssetName, ct).ConfigureAwait(false);
            }
        }
        if (string.IsNullOrEmpty(expectedSha256))
        {
            throw new InvalidOperationException(
                $"릴리즈 {info.TagName}에서 {info.AssetName}의 SHA-256 체크섬(SHA256SUMS.txt)을 확인하지 못해 업데이트를 중단함.");
        }

        if (File.Exists(stagedExePath)) File.Delete(stagedExePath);

        try
        {
            using var dlClient = CreateHttpClient(TimeSpan.FromMinutes(10));
            using var resp = await dlClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSize;
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var localStream = new FileStream(downloadTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;
                while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;
                    if (totalBytes > 0)
                    {
                        progress?.Report(Math.Min(100.0, (totalRead * 100.0) / totalBytes));
                    }
                }
            }

            string actualSha = await ComputeSha256Async(downloadTempPath, ct).ConfigureAwait(false);
            if (!actualSha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SHA-256 무결성 검증 실패 (예상: {expectedSha256[..12]}..., 실제: {actualSha[..12]}...).");
            }

            if (info.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ZipFile.OpenRead(downloadTempPath);
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("EncryptionMinerControl.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("다운로드된 ZIP 안에 EncryptionMinerControl.exe가 없음.");

                entry.ExtractToFile(stagedExePath, overwrite: true);
            }

            ValidateStagedExecutable(stagedExePath);
            progress?.Report(100.0);
            return (currentExePath, stagedExePath);
        }
        catch
        {
            if (File.Exists(stagedExePath))
            {
                try { File.Delete(stagedExePath); } catch { }
            }
            throw;
        }
        finally
        {
            if (!string.Equals(downloadTempPath, stagedExePath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(downloadTempPath))
            {
                try { File.Delete(downloadTempPath); } catch { }
            }
        }
    }

    // ".../releases/download/{tag}/{asset}" -> ".../releases/download/{tag}/{siblingName}" / 같은 릴리즈의 다른 에셋 URL
    internal static string? BuildSiblingAssetUrl(string? assetUrl, string siblingName)
    {
        if (string.IsNullOrWhiteSpace(assetUrl)) return null;
        int slash = assetUrl.LastIndexOf('/');
        if (slash <= 0 || !assetUrl.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase)) return null;
        return assetUrl[..(slash + 1)] + Uri.EscapeDataString(siblingName);
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ValidateStagedExecutable(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length < 1024L * 1024L)
        {
            throw new InvalidOperationException("다운로드된 실행 파일 크기가 비정상임 (< 1 MB).");
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z')
        {
            throw new InvalidOperationException("다운로드된 파일이 유효한 Windows 실행 파일(PE)이 아님.");
        }
    }

    public static void LaunchSelfReplaceScript(string currentExePath, string stagedExePath, int currentPid)
    {
        string backupExePath = currentExePath + ".bak";
        string scriptPath = Path.Combine(Path.GetTempPath(), $"emc_update_{Guid.NewGuid():N}.cmd");

        // Wait for app exit, swap .exe atomically with .bak rollback, restart app, and self-delete
        string script =
            "@echo off\r\n" +
            "chcp 65001 >nul\r\n" +
            $"set \"PID_WAIT={currentPid}\"\r\n" +
            $"set \"CUR_EXE={currentExePath}\"\r\n" +
            $"set \"NEW_EXE={stagedExePath}\"\r\n" +
            $"set \"BAK_EXE={backupExePath}\"\r\n" +
            "for /L %%i in (1,1,30) do (\r\n" +
            "  tasklist /FI \"PID eq %PID_WAIT%\" 2>nul | find \"%PID_WAIT%\" >nul\r\n" +
            "  if errorlevel 1 goto SWAP\r\n" +
            "  timeout /t 1 /nobreak >nul\r\n" +
            ")\r\n" +
            ":SWAP\r\n" +
            "timeout /t 1 /nobreak >nul\r\n" +
            "for /L %%r in (1,1,5) do (\r\n" +
            "  move /Y \"%CUR_EXE%\" \"%BAK_EXE%\" >nul 2>&1\r\n" +
            "  if not errorlevel 1 goto INSTALL\r\n" +
            "  timeout /t 1 /nobreak >nul\r\n" +
            ")\r\n" +
            "goto FAIL\r\n" +
            ":INSTALL\r\n" +
            "move /Y \"%NEW_EXE%\" \"%CUR_EXE%\" >nul 2>&1\r\n" +
            "if errorlevel 1 (\r\n" +
            "  move /Y \"%BAK_EXE%\" \"%CUR_EXE%\" >nul 2>&1\r\n" +
            "  goto FAIL\r\n" +
            ")\r\n" +
            "start \"\" \"%CUR_EXE%\"\r\n" +
            ":FAIL\r\n" +
            "del \"%~f0\" >nul 2>&1\r\n";

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    public static Task<(string ExePath, string TagName)> DownloadAndInstallSrbMinerAsync(
        string minersDirectory,
        IProgress<double>? progress,
        CancellationToken ct = default)
        => DownloadAndInstallMinerFromGitHubAsync(
            SrbMinerRepo,
            SrbMinerLatestReleaseUrl,
            "win64.zip",
            tag => $"SRBMiner-Multi-{tag.TrimStart('v', 'V').Replace('.', '-')}-win64.zip",
            "SRBMiner-MULTI.exe",
            "WinRing0x64.sys",
            minersDirectory,
            "SRBMiner-MULTI",
            progress,
            ct);

    public static Task<(string ExePath, string TagName)> DownloadAndInstallRigelAsync(
        string minersDirectory,
        IProgress<double>? progress,
        CancellationToken ct = default)
        => DownloadAndInstallMinerFromGitHubAsync(
            RigelRepo,
            RigelLatestReleaseUrl,
            "win",
            tag => $"rigel-{tag.TrimStart('v', 'V')}-win.zip",
            "rigel.exe",
            null,
            minersDirectory,
            "Rigel",
            progress,
            ct);

    private static async Task<(string ExePath, string TagName)> DownloadAndInstallMinerFromGitHubAsync(
        string repoOwnerAndName,
        string releaseApiUrl,
        string zipNameKeyword,
        Func<string, string> directAssetNameBuilder,
        string exeFileName,
        string? optionalDriverFileName,
        string minersDirectory,
        string displayName,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        string? tagName = null;
        string? zipUrl = null;
        long zipSize = 0;

        // 1. Primary: GitHub web redirect (0 API rate-limit usage)
        string? directTag = await ResolveLatestTagViaRedirectAsync(repoOwnerAndName, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(directTag))
        {
            string candidateUrl = $"https://github.com/{repoOwnerAndName}/releases/download/{Uri.EscapeDataString(directTag)}/{directAssetNameBuilder(directTag)}";
            var (ok, len) = await TryHeadAssetLengthAsync(candidateUrl, ct).ConfigureAwait(false);
            if (ok)
            {
                tagName = directTag;
                zipUrl = candidateUrl;
                zipSize = len;
            }
        }

        // 2. Fallback: GitHub REST API
        if (string.IsNullOrEmpty(zipUrl))
        {
            using var resp = await GetGitHubApiAsync(releaseApiUrl, ct).ConfigureAwait(false);

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "latest") : "latest";

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                        !name.Contains(zipNameKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    zipUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                    zipSize = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sv) ? sv : 0;
                    if (!string.IsNullOrEmpty(zipUrl)) break;
                }
            }
        }

        tagName ??= "latest";

        if (string.IsNullOrEmpty(zipUrl))
        {
            throw new InvalidOperationException($"GitHub에서 {displayName} Windows ZIP 릴리즈 파일을 찾지 못함.");
        }

        string tempZip = Path.Combine(Path.GetTempPath(), $"miner_dl_{Guid.NewGuid():N}.zip");
        try
        {
            using var dlClient = CreateHttpClient(TimeSpan.FromMinutes(10));
            using var dlResp = await dlClient.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            dlResp.EnsureSuccessStatusCode();

            long totalBytes = dlResp.Content.Headers.ContentLength ?? zipSize;
            await using (var remoteStream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var localStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;
                while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;
                    if (totalBytes > 0)
                    {
                        progress?.Report(Math.Min(90.0, (totalRead * 90.0) / totalBytes));
                    }
                }
            }

            Directory.CreateDirectory(minersDirectory);
            string destExe = Path.Combine(minersDirectory, exeFileName);

            using var archive = ZipFile.OpenRead(tempZip);
            var exeEntry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals(exeFileName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"다운로드된 ZIP 안에 {exeFileName}가 없음.");

            exeEntry.ExtractToFile(destExe, overwrite: true);

            if (!string.IsNullOrEmpty(optionalDriverFileName))
            {
                var drvEntry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals(optionalDriverFileName, StringComparison.OrdinalIgnoreCase));
                if (drvEntry != null)
                {
                    string destDrv = Path.Combine(minersDirectory, optionalDriverFileName);
                    try { drvEntry.ExtractToFile(destDrv, overwrite: true); } catch { /* Optional driver file */ }
                }
            }

            ValidateStagedExecutable(destExe);
            progress?.Report(100.0);
            return (destExe, tagName);
        }
        catch (Exception ex) when (IsDefenderBlockedException(ex))
        {
            throw new InvalidOperationException(
                $"Windows Defender가 {exeFileName}를 차단함. Windows 보안에서 Miners 폴더를 제외 경로로 추가한 뒤 다시 시도하세요.",
                ex);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { }
            }
        }
    }

    private static bool IsDefenderBlockedException(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is not IOException ioEx) return false;
        const int ErrorVirusInfected = unchecked((int)0x800700E1);
        return ioEx.HResult == ErrorVirusInfected ||
               ioEx.Message.Contains("virus", StringComparison.OrdinalIgnoreCase) ||
               ioEx.Message.Contains("unwanted", StringComparison.OrdinalIgnoreCase);
    }
}
