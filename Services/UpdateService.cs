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
        using var resp = await ApiHttp.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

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

            if (!string.IsNullOrEmpty(info.ExpectedSha256))
            {
                string actualSha = await ComputeSha256Async(downloadTempPath, ct).ConfigureAwait(false);
                if (!actualSha.Equals(info.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"SHA-256 무결성 검증 실패 (예상: {info.ExpectedSha256[..12]}..., 실제: {actualSha[..12]}...).");
                }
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
            using var resp = await ApiHttp.GetAsync(releaseApiUrl, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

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
