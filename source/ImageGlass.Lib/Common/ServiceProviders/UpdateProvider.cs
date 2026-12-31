/*
ImageGlass - A Fast, Seamless Photo Viewer
Copyright (C) 2010 - 2026 DUONG DIEU PHAP
Project homepage: https://imageglass.org

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/
using ImageGlass.Common.ServiceProviders.Update;
using ImageGlass.Common.Types;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ImageGlass.Common.ServiceProviders;

public partial class UpdateProvider : IUpdateProvider
{
    private static readonly HttpClient _httpClient = CreateHttpClient();
    private InterlockedBool _isChecking;

    /// <summary>Latest successful check, shared by all image windows.</summary>
    private static UpdateCheckResult? _latestResult;
    public static UpdateCheckResult? LatestResult => Volatile.Read(ref _latestResult);
    public static event EventHandler? LatestResultChanged;


    /// <summary>
    /// Gets whether enough time has elapsed since the last check to warrant a new silent check.
    /// </summary>
    public static bool ShouldCheck
    {
        get
        {
            var lastCheckTime = ParseLastCheckTime();

            // a fresh offset each read, so same-cadence installs do not all report on the same day
            var threshold = UpdateConstants.BackgroundCheckInterval
                + TimeSpan.FromMinutes(Random.Shared.Next(0, UpdateConstants.CheckJitterMinutes));

            return (DateTime.UtcNow - lastCheckTime) >= threshold;
        }
    }


    /// <summary>
    /// Checks for an available update by fetching the update manifest.
    /// </summary>
    /// <param name="isScheduled">
    /// <c>true</c> for the periodic background check. Only a scheduled check carries the usage
    /// tokens and moves the bookmark; a manual check must leave both alone, or the user-triggered
    /// request would report despite an opt-out and would shorten the next reported gap.
    /// </param>
    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct, bool isScheduled = false)
    {
        if (!_isChecking.SetTrue()) return UpdateCheckResult.Failed("Check already in progress.");
        try
        {
            var result = await CheckForUpdateCoreAsync(isScheduled, ct).ConfigureAwait(false);

            if (result.Status != UpdateCheckStatus.CheckFailed)
            {
                Volatile.Write(ref _latestResult, result);
                Dispatcher.UIThread.Post(() => LatestResultChanged?.Invoke(null, EventArgs.Empty));
            }

            if (isScheduled && result.Status != UpdateCheckStatus.CheckFailed)
            {
                // record the check time
                Core.Config.AutoUpdate = BHelper.FormatUtcRoundtrip(DateTime.UtcNow);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return UpdateCheckResult.Failed("Check was cancelled.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"❌❌❌ {nameof(CheckForUpdateAsync)}: {ex}");
            return UpdateCheckResult.Failed(ex.Message, ex);
        }
        finally
        {
            _isChecking.SetFalse();
        }
    }



    #region Private Methods

    /// <summary>
    /// Core logic: fetch release metadata (Gitee first, GitHub fallback) -> parse -> compare version.
    /// </summary>
    private static async Task<UpdateCheckResult> CheckForUpdateCoreAsync(bool isScheduled, CancellationToken ct)
    {
        Exception? lastError = null;

        // 1. 优先从 Gitee Release 获取最新版本（国内访问快）
        UpdateReleaseInfo? release = null;
        try
        {
            release = await FetchGitReleaseAsync(UpdateConstants.GiteeLatestReleaseUrl, isGitee: true, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lastError = ex;
            Debug.WriteLine($"[UpdateProvider] Gitee check failed, falling back to GitHub: {ex.Message}");
        }

        // 2. Gitee 不可达或对应平台安装包尚未上传完毕时，自动回退到 GitHub Release
        if (release is null)
        {
            try
            {
                release = await FetchGitReleaseAsync(UpdateConstants.GitHubLatestReleaseUrl, isGitee: false, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Debug.WriteLine($"[UpdateProvider] GitHub check failed: {ex.Message}");
            }
        }

        if (release is null || string.IsNullOrEmpty(release.Version))
        {
            return UpdateCheckResult.Failed(
                lastError?.Message ?? "无法从 Gitee 或 GitHub 获取有效更新信息。",
                lastError);
        }

        // version comparison - already up-to-date, but keep the release so UI can show its info
        if (CompareVersions(Core.BuildInfo.Version, release.Version) <= 0)
        {
            return UpdateCheckResult.NoUpdate(release);
        }

        return UpdateCheckResult.Available(release);
    }


    /// <summary>
    /// 从 Gitee 或 GitHub Latest Release API 拉取并解析当前平台对应的安装包信息。
    /// </summary>
    private static async Task<UpdateReleaseInfo?> FetchGitReleaseAsync(string endpointUrl, bool isGitee, CancellationToken ct)
    {
        var json = await FetchJsonAsync(endpointUrl, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;

        var ctx = new UpdateManifestJsonContext();
        var gitRelease = JsonSerializer.Deserialize(json, ctx.GitReleaseResponse);
        if (gitRelease is null || string.IsNullOrWhiteSpace(gitRelease.TagName)) return null;

        var version = gitRelease.TagName.Trim().TrimStart('v', 'V');
        if (!Version.TryParse(version.Split('-')[0], out _)) return null;

        var expectedFileName = GetExpectedPackageFileName(version);
        if (string.IsNullOrEmpty(expectedFileName)) return null;

        string? assetUrl = null;
        if (gitRelease.Assets is not null)
        {
            foreach (var asset in gitRelease.Assets)
            {
                if (string.Equals(asset.Name, expectedFileName, StringComparison.OrdinalIgnoreCase)
                    && Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var assetUri)
                    && assetUri.Scheme == Uri.UriSchemeHttps)
                {
                    assetUrl = asset.BrowserDownloadUrl;
                    break;
                }
            }
        }

        // 如果主源尚未匹配到当前平台安装包，返回 null 以便回退到备用源
        if (string.IsNullOrEmpty(assetUrl)) return null;

        var publishedDate = !string.IsNullOrWhiteSpace(gitRelease.PublishedAt)
            ? gitRelease.PublishedAt
            : gitRelease.CreatedAt;

        var fallbackUrl = isGitee
            ? $"{UpdateConstants.GitHubReleaseDownloadBaseUrl}/v{version}/{expectedFileName}"
            : string.Empty;

        var changelogUrl = !string.IsNullOrWhiteSpace(gitRelease.HtmlUrl)
            ? gitRelease.HtmlUrl
            : $"{UpdateConstants.GiteeReleasesPageUrl}/tag/v{version}";

        return new UpdateReleaseInfo
        {
            Version = version,
            Title = string.IsNullOrWhiteSpace(gitRelease.Name) ? $"ChuImage v{version}" : gitRelease.Name,
            Description = gitRelease.Body ?? string.Empty,
            PublishedDate = publishedDate,
            UpdateUrl = assetUrl,
            FallbackUpdateUrl = fallbackUrl,
            ChangelogUrl = changelogUrl,
        };
    }


    /// <summary>
    /// 按当前操作系统与 CPU 架构返回对应的 Release 安装包文件名。
    /// </summary>
    private static string GetExpectedPackageFileName(string version)
    {
        if (OperatingSystem.IsMacOS())
        {
            var isX64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.X64;
            return isX64
                ? $"ChuImage-{version}-mac-x64.zip"
                : $"ChuImage-{version}-mac-arm64.zip";
        }

        if (OperatingSystem.IsWindows())
        {
            return $"ChuImage_{version}_win-x64.msi";
        }

        return string.Empty;
    }


    /// <summary>
    /// Fetches JSON text from an HTTPS endpoint with size and timeout limits.
    /// </summary>
    private static async Task<string?> FetchJsonAsync(string url, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ChuImage/1.0");
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // enforce size limit
        var contentLength = response.Content.Headers.ContentLength ?? 0;
        if (contentLength > UpdateConstants.MaxMetadataSize)
        {
            throw new InvalidOperationException($"IGE: Metadata too large: {contentLength} bytes.");
        }

        var json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        if (json.Length > UpdateConstants.MaxMetadataSize)
        {
            throw new InvalidOperationException($"IGE: Metadata body exceeded limit: {json.Length} chars.");
        }

        return json;
    }


    /// <summary>
    /// Parses the last check time from <see cref="Core.Config.AutoUpdate"/>.
    /// </summary>
    private static DateTime ParseLastCheckTime()
    {
        var value = Core.Config.AutoUpdate;
        if (string.Equals(value, "0", StringComparison.Ordinal)) return DateTime.MinValue;

        return BHelper.TryParseUtcRoundtrip(value, out var dt) ? dt : DateTime.MinValue;
    }


    /// <summary>
    /// Compares two version strings. Returns positive if remote is newer, 0 if equal, negative if older.
    /// </summary>
    internal static int CompareVersions(string currentVersion, string remoteVersion)
    {
        var currentNumeric = currentVersion.Split('-')[0];
        var remoteNumeric = remoteVersion.Split('-')[0];

        var current = Version.Parse(currentNumeric);
        var remote = Version.Parse(remoteNumeric);

        return remote.CompareTo(current);
    }


    private static HttpClient CreateHttpClient()
    {
        // no default User-Agent: every request sets its own (see FetchMetadataAsync)
        return new HttpClient
        {
            Timeout = UpdateConstants.MetadataTimeout,
        };
    }

    #endregion // Private Methods

}
