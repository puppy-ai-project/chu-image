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
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ImageGlass.Common.ServiceProviders.Update;


/// <summary>
/// Source-generated JSON context for AOT-safe serialization of update manifest.
/// </summary>
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(UpdateReleaseInfo))]
[JsonSerializable(typeof(ChuImageVersionManifest))]
[JsonSerializable(typeof(PlatformUpdateManifest))]
[JsonSerializable(typeof(GitReleaseResponse))]
public partial class UpdateManifestJsonContext : JsonSerializerContext;

/// <summary>
/// Gitee / GitHub Release API 通用响应模型（两者字段名一致，AOT 源生成安全）.
/// </summary>
public sealed class GitReleaseResponse
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("body")] public string Body { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = string.Empty;
    [JsonPropertyName("published_at")] public string PublishedAt { get; set; } = string.Empty;
    [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = string.Empty;
    [JsonPropertyName("assets")] public List<GitReleaseAsset>? Assets { get; set; }
}

public sealed class GitReleaseAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
}

/// <summary>
/// Shared ChuImage release manifest used by the website and desktop updater.
/// </summary>
public sealed class ChuImageVersionManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("dateTime")] public string DateTime { get; set; } = string.Empty;
    [JsonPropertyName("appleUrl")] public string AppleUrl { get; set; } = string.Empty;
    [JsonPropertyName("intelUrl")] public string IntelUrl { get; set; } = string.Empty;
    [JsonPropertyName("win")] public string WinUrl { get; set; } = string.Empty;
}

public sealed class PlatformUpdateManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("dateTime")] public string DateTime { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("x64Url")] public string X64Url { get; set; } = string.Empty;
}


/// <summary>
/// Root response from the update metadata endpoint.
/// </summary>
public sealed class UpdateManifest
{
    [JsonPropertyName("apiVersion")]
    public double ApiVersion { get; set; }

    [JsonPropertyName("releases")]
    public UpdateReleases? Releases { get; set; }
}


/// <summary>
/// Contains release channels.
/// </summary>
public sealed class UpdateReleases
{
    [JsonPropertyName("stable")]
    public UpdateReleaseInfo? Stable { get; set; }

    [JsonPropertyName("beta")]
    public UpdateReleaseInfo? Beta { get; set; }
}


/// <summary>
/// Information about a single release.
/// </summary>
public sealed class UpdateReleaseInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("changelogUrl")]
    public string ChangelogUrl { get; set; } = string.Empty;

    /// <summary>
    /// URL to download/get the update. Falls back to <see cref="ChangelogUrl"/> when empty.
    /// </summary>
    [JsonPropertyName("updateUrl")]
    public string UpdateUrl { get; set; } = string.Empty;

    /// <summary>
    /// 备用安装包下载地址（如主链 Gitee 下载失败或被拦截时自动回退至 GitHub 直链）.
    /// </summary>
    [JsonPropertyName("fallbackUpdateUrl")]
    public string FallbackUpdateUrl { get; set; } = string.Empty;

    [JsonPropertyName("publishedDate")]
    public string PublishedDate { get; set; } = string.Empty;

    /// <summary>
    /// Per-platform artifacts (v2.0 schema). Null for v1.1.
    /// Key is <c>&lt;platform&gt;-&lt;arch&gt;-&lt;ext&gt;</c>, e.g. "win-x64-msix", "mac-arm64-dmg".
    /// </summary>
    [JsonPropertyName("artifacts")]
    public Dictionary<string, UpdateArtifactInfo>? Artifacts { get; set; }
}


/// <summary>
/// Information about a downloadable artifact for a specific platform.
/// </summary>
public sealed class UpdateArtifactInfo
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Lowercase hex SHA-256; required to auto-install, unverified bytes are never installed.
    /// </summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// Artifact size in bytes; <c>0</c> when the manifest omits it.
    /// </summary>
    [JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>
    /// Whether this artifact carries everything an auto-install needs.
    /// </summary>
    [JsonIgnore]
    public bool IsInstallable => !string.IsNullOrWhiteSpace(Url)
        && !string.IsNullOrWhiteSpace(Sha256);
}

