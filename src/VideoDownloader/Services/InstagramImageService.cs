using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using VideoDownloader.Helpers;
using VideoDownloader.Models;

namespace VideoDownloader.Services;

/// <summary>
/// Handles downloading Instagram photo posts and multi-image carousels (including mixed photo+video carousels),
/// automatically creating a dedicated subdirectory per post under the chosen output directory.
/// </summary>
public sealed class InstagramImageService
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly YtDlpService _ytDlp;

    public InstagramImageService(YtDlpService ytDlp)
    {
        _ytDlp = ytDlp;
    }

    public static string BuildSubdirectoryName(string? title, string? postId, string fallbackUrl)
    {
        var cleanTitle = SanitizePathSegment(title);
        var cleanId = SanitizePathSegment(postId);

        if (string.IsNullOrEmpty(cleanId))
            cleanId = ExtractInstagramShortcode(fallbackUrl);

        if (cleanTitle.Length > 80)
            cleanTitle = cleanTitle[..80].TrimEnd(' ', '.');

        if (!string.IsNullOrEmpty(cleanTitle) && !string.IsNullOrEmpty(cleanId))
        {
            if (cleanTitle.Contains(cleanId, StringComparison.OrdinalIgnoreCase))
                return cleanTitle;
            return $"{cleanTitle} [{cleanId}]";
        }

        if (!string.IsNullOrEmpty(cleanTitle))
            return cleanTitle;

        if (!string.IsNullOrEmpty(cleanId))
            return $"Instagram_{cleanId}";

        return $"Instagram_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    public async Task<string> DownloadGalleryAsync(
        DownloadRequest request,
        Action<YtDlpDownloadUpdate> onUpdate,
        Action<VideoInfo>? onResolvedInfo = null,
        CancellationToken ct = default)
    {
        var items = request.ImageItems;
        string title = request.Title;
        string postId = request.PostId;

        // If the user queued an Instagram URL directly without parsing first, resolve its metadata now
        if (items is null || items.Count == 0)
        {
            onUpdate(new YtDlpDownloadUpdate(false, 0, 0, 0, null, "正在解析 Instagram 帖子媒体列表…", null, "正在解析 Instagram 帖子…"));
            var info = await _ytDlp.ExtractInfoAsync(
                request.Url,
                request.PlaylistMode,
                request.CookiesSource,
                request.ProxyUrl,
                request.Impersonate,
                request.ForceIpv4,
                request.EnableJsRuntimes,
                request.VideoPassword,
                request.ExtraArguments,
                ct);

            onResolvedInfo?.Invoke(info);

            // If this Instagram post is actually a pure video / Reel, fall back seamlessly to yt-dlp video download
            if (!info.IsImageGallery || info.ImageItems.Count == 0)
            {
                onUpdate(new YtDlpDownloadUpdate(false, 0, 0, 0, null, "检测到纯视频帖，切换视频引擎下载…", null, "检测到视频内容，交由 yt-dlp 下载"));
                return await _ytDlp.DownloadAsync(request, onUpdate, ct);
            }

            items = info.ImageItems;
            if (!string.IsNullOrWhiteSpace(info.Title))
                title = info.Title;
            if (!string.IsNullOrWhiteSpace(info.VideoId))
                postId = info.VideoId;
        }

        var selectedItems = FilterByPlaylistItems(items, request.PlaylistItems);
        if (selectedItems.Count == 0)
            throw new InvalidOperationException("所选范围内没有可下载的图片或媒体项。");

        // Automatically create a dedicated subdirectory for this Instagram post
        Directory.CreateDirectory(request.OutputDirectory);
        var subDirName = BuildSubdirectoryName(title, postId, request.Url);
        var targetDir = Path.Combine(request.OutputDirectory, subDirName);
        Directory.CreateDirectory(targetDir);

        AppLogger.Info($"Instagram gallery download start: {request.Url} -> {targetDir} ({selectedItems.Count} items)");
        onUpdate(new YtDlpDownloadUpdate(
            false, 0, 0, 0, null,
            $"已新建子目录：{subDirName}（共 {selectedItems.Count} 项）",
            targetDir,
            $"保存子目录: {targetDir}"));

        int padWidth = selectedItems.Count >= 100 ? 3 : 2;
        long totalDownloadedBytes = 0;
        var sw = Stopwatch.StartNew();

        using var customHttpClient = CreateOptionalProxyClient(request.ProxyUrl);
        var httpClient = customHttpClient ?? HttpClientProvider.Shared;

        for (int i = 0; i < selectedItems.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var media = selectedItems[i];
            int displayIndex = i + 1;
            var indexPrefix = media.Index.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0');
            var safeItemId = SanitizePathSegment(media.Id);
            var baseFileName = string.IsNullOrEmpty(safeItemId) ? indexPrefix : $"{indexPrefix}_{safeItemId}";

            if (media.IsVideo)
            {
                onUpdate(new YtDlpDownloadUpdate(
                    false,
                    totalDownloadedBytes,
                    0,
                    0,
                    null,
                    $"正在下载第 {displayIndex}/{selectedItems.Count} 项（视频）…",
                    targetDir,
                    $"[{displayIndex}/{selectedItems.Count}] 下载混排视频: {media.Id}",
                    (displayIndex - 1) * 100.0 / selectedItems.Count));

                var videoReq = new DownloadRequest
                {
                    Url = string.IsNullOrWhiteSpace(media.VideoPageUrl) ? request.Url : media.VideoPageUrl,
                    Title = media.Title,
                    OutputDirectory = targetDir,
                    OutputTemplate = $"{baseFileName}.%(ext)s",
                    FormatSpec = string.IsNullOrWhiteSpace(request.FormatSpec) ? "bv*+ba/b" : request.FormatSpec,
                    FormatSort = request.FormatSort,
                    Container = request.Container,
                    RemuxVideo = request.RemuxVideo,
                    ConcurrentFragments = request.ConcurrentFragments,
                    UseAria2Acceleration = request.UseAria2Acceleration,
                    Aria2Connections = request.Aria2Connections,
                    RateLimit = request.RateLimit,
                    CookiesSource = request.CookiesSource,
                    ProxyUrl = request.ProxyUrl,
                    Impersonate = request.Impersonate,
                    ForceIpv4 = request.ForceIpv4,
                    EnableJsRuntimes = request.EnableJsRuntimes,
                    NoMtime = request.NoMtime,
                    PlaylistMode = PlaylistParseMode.SingleVideoOnly
                };

                var videoFile = await _ytDlp.DownloadAsync(videoReq, _ => { }, ct);
                if (!string.IsNullOrEmpty(videoFile) && File.Exists(videoFile))
                {
                    try { totalDownloadedBytes += new FileInfo(videoFile).Length; } catch { }
                }

                onUpdate(new YtDlpDownloadUpdate(
                    false,
                    totalDownloadedBytes,
                    0,
                    sw.Elapsed.TotalSeconds > 0.1 ? totalDownloadedBytes / sw.Elapsed.TotalSeconds : 0,
                    null,
                    $"已完成 {displayIndex}/{selectedItems.Count} 项（共 {FormatHelpers.HumanSize(totalDownloadedBytes)}）",
                    targetDir,
                    $"[{displayIndex}/{selectedItems.Count}] 视频已保存",
                    displayIndex * 100.0 / selectedItems.Count));
            }
            else
            {
                if (string.IsNullOrWhiteSpace(media.MediaUrl))
                    continue;

                onUpdate(new YtDlpDownloadUpdate(
                    false,
                    totalDownloadedBytes,
                    0,
                    sw.Elapsed.TotalSeconds > 0.2 ? totalDownloadedBytes / sw.Elapsed.TotalSeconds : 0,
                    null,
                    $"正在下载图片 {displayIndex}/{selectedItems.Count}…",
                    targetDir,
                    null,
                    (displayIndex - 1) * 100.0 / selectedItems.Count));

                var savedPath = await DownloadSingleImageAsync(
                    httpClient,
                    media.MediaUrl,
                    targetDir,
                    baseFileName,
                    ct);

                long itemBytes = 0;
                if (File.Exists(savedPath))
                {
                    try { itemBytes = new FileInfo(savedPath).Length; } catch { }
                }

                totalDownloadedBytes += itemBytes;
                double speed = sw.Elapsed.TotalSeconds > 0.1 ? totalDownloadedBytes / sw.Elapsed.TotalSeconds : 0;

                onUpdate(new YtDlpDownloadUpdate(
                    false,
                    totalDownloadedBytes,
                    0,
                    speed,
                    null,
                    $"已下载 {displayIndex}/{selectedItems.Count} 张（共 {FormatHelpers.HumanSize(totalDownloadedBytes)}）",
                    targetDir,
                    $"[{displayIndex}/{selectedItems.Count}] 已保存: {Path.GetFileName(savedPath)} ({FormatHelpers.HumanSize(itemBytes)})",
                    displayIndex * 100.0 / selectedItems.Count));
            }
        }

        AppLogger.Info($"Instagram gallery download completed: {targetDir} ({selectedItems.Count} items, {totalDownloadedBytes} bytes)");
        return targetDir;
    }

    private static async Task<string> DownloadSingleImageAsync(
        HttpClient client,
        string imageUrl,
        string targetDir,
        string baseFileName,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, imageUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.instagram.com/");
        req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var ext = ResolveImageExtension(resp.Content.Headers.ContentType?.MediaType, imageUrl);
        var finalPath = Path.Combine(targetDir, baseFileName + ext);
        var tempPath = finalPath + ".part";

        try
        {
            await using (var input = await resp.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await input.CopyToAsync(output, ct);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }

    private static HttpClient? CreateOptionalProxyClient(string? proxyUrl)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl))
            return null;

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            Proxy = new WebProxy(proxyUrl.Trim()),
            UseProxy = true
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
    }

    private static string ResolveImageExtension(string? mediaType, string url)
    {
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            var lower = mediaType.ToLowerInvariant();
            if (lower.Contains("jpeg") || lower.Contains("jpg")) return ".jpg";
            if (lower.Contains("png")) return ".png";
            if (lower.Contains("webp")) return ".webp";
            if (lower.Contains("heic")) return ".heic";
            if (lower.Contains("avif")) return ".avif";
            if (lower.Contains("gif")) return ".gif";
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath);
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".heic", StringComparison.OrdinalIgnoreCase))
            {
                return ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ext.ToLowerInvariant();
            }
        }

        return ".jpg";
    }

    private static List<ImageMediaItem> FilterByPlaylistItems(List<ImageMediaItem> items, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return items;

        var allowed = new HashSet<int>();
        foreach (var rawPart in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sepIdx = rawPart.IndexOfAny(['-', ':']);
            if (sepIdx > 0)
            {
                var left = rawPart[..sepIdx].Trim();
                var right = rawPart[(sepIdx + 1)..].Trim();
                if (int.TryParse(left, out int start) && int.TryParse(right, out int end))
                {
                    if (start > end) (start, end) = (end, start);
                    for (int n = Math.Max(1, start); n <= Math.Min(items.Count, end); n++)
                        allowed.Add(n);
                }
            }
            else if (int.TryParse(rawPart, out int single) && single >= 1 && single <= items.Count)
            {
                allowed.Add(single);
            }
        }

        return allowed.Count == 0
            ? items
            : items.Where(x => allowed.Contains(x.Index)).ToList();
    }

    private static string ExtractInstagramShortcode(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return string.Empty;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("p", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("reel", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("reels", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("tv", StringComparison.OrdinalIgnoreCase))
            {
                return SanitizePathSegment(segments[i + 1]);
            }
        }

        return string.Empty;
    }

    private static string SanitizePathSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch < 32 || Array.IndexOf(invalid, ch) >= 0)
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        while (cleaned.Contains("  ", StringComparison.Ordinal))
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);

        return cleaned;
    }
}
