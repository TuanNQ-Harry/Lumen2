using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumen2.Services;

/// <summary>
/// Resolves <c>.gifv</c> files and URLs into directly playable video/GIF streams.
/// Binary MP4/WebM/GIF containers with a <c>.gifv</c> extension pass through unchanged;
/// Imgur-style HTML <c>.gifv</c> wrappers extract their embedded MP4/WebM source URL or local sibling file.
/// </summary>
public static partial class GifvSourceResolver
{
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lumen2", "1.0"));
        return client;
    });

    /// <summary>
    /// Represents the outcome of resolving a local or remote <c>.gifv</c> source.
    /// </summary>
    /// <param name="PlayableSource">Resolved local path or stream URL, or the original input when binary/passthrough.</param>
    /// <param name="IsHtmlWrapper">True when the input was an HTML wrapper rather than a raw video container.</param>
    /// <param name="IsResolvedToAlternative">True when a different target path/URL was extracted.</param>
    public sealed record ResolutionResult(
        string PlayableSource,
        bool IsHtmlWrapper,
        bool IsResolvedToAlternative);

    /// <summary>
    /// Synchronously resolves a local <c>.gifv</c> file path (or returns the input as-is for non-HTML containers).
    /// </summary>
    public static ResolutionResult ResolveLocalFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new ResolutionResult(filePath, false, false);
        }

        if (!string.Equals(Path.GetExtension(filePath), ".gifv", StringComparison.OrdinalIgnoreCase))
        {
            return new ResolutionResult(filePath, false, false);
        }

        try
        {
            byte[] buffer = ReadPrefixBytes(filePath, maxBytes: 128 * 1024);
            if (!LooksLikeHtml(buffer))
            {
                return new ResolutionResult(filePath, false, false);
            }

            string html = Encoding.UTF8.GetString(buffer);
            string? extracted = ExtractVideoUrlFromHtml(html);
            if (string.IsNullOrWhiteSpace(extracted))
            {
                return new ResolutionResult(filePath, true, false);
            }

            string? normalized = NormalizeExtractedTarget(extracted, Path.GetDirectoryName(filePath));
            return !string.IsNullOrWhiteSpace(normalized)
                ? new ResolutionResult(normalized, true, !string.Equals(normalized, filePath, StringComparison.OrdinalIgnoreCase))
                : new ResolutionResult(filePath, true, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ResolutionResult(filePath, false, false);
        }
    }

    /// <summary>
    /// Inspects a remote stream URL ending in <c>.gifv</c> and extracts the direct MP4/WebM stream URL when the server returns HTML.
    /// </summary>
    public static async Task<string> ResolveStreamUrlAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.Equals(Path.GetExtension(uri.AbsolutePath), ".gifv", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await SharedHttpClient.Value
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return TryRewriteImgurGifvUrl(uri) ?? url;
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
            {
                return response.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
            }

            string html = await ReadBoundedTextAsync(response.Content, maxBytes: 128 * 1024, ct).ConfigureAwait(false);
            string? extracted = ExtractVideoUrlFromHtml(html);
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                string? normalized = NormalizeRemoteTarget(extracted, response.RequestMessage?.RequestUri ?? uri);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    return normalized;
                }
            }

            return TryRewriteImgurGifvUrl(uri) ?? url;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return TryRewriteImgurGifvUrl(uri) ?? url;
        }
    }

    /// <summary>
    /// Checks whether a local <c>.gifv</c> file contains HTML wrapper markup instead of binary video bytes.
    /// </summary>
    public static bool IsHtmlGifvWrapper(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            !File.Exists(filePath) ||
            !string.Equals(Path.GetExtension(filePath), ".gifv", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            byte[] header = ReadPrefixBytes(filePath, maxBytes: 1024);
            return LooksLikeHtml(header);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the preferred playable video/GIF source URL or relative path from an HTML <c>.gifv</c> wrapper string.
    /// </summary>
    public static string? ExtractVideoUrlFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var candidates = new List<(string Url, int Priority)>();

        foreach (Match match in MetaTagRegex().Matches(html))
        {
            string tag = match.Value;
            string? key = ExtractAttribute(tag, "property") ?? ExtractAttribute(tag, "name");
            string? content = ExtractAttribute(tag, "content");
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (key.Equals("og:video:secure_url", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("og:video", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("og:video:url", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("twitter:player:stream", StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(candidates, content, basePriority: 10);
            }
        }

        foreach (Match match in SourceTagRegex().Matches(html))
        {
            string tag = match.Value;
            string? src = ExtractAttribute(tag, "src");
            if (!string.IsNullOrWhiteSpace(src))
            {
                AddCandidate(candidates, src, basePriority: 20);
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderBy(c => c.Priority)
            .Select(c => System.Net.WebUtility.HtmlDecode(c.Url).Trim())
            .FirstOrDefault();
    }

    internal static string? TryRewriteImgurGifvUrl(Uri uri)
    {
        if (!uri.Host.Contains("imgur.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var builder = new UriBuilder(uri);
        if (builder.Path.EndsWith(".gifv", StringComparison.OrdinalIgnoreCase))
        {
            builder.Path = string.Concat(builder.Path.AsSpan(0, builder.Path.Length - 5), ".mp4");
            return builder.Uri.AbsoluteUri;
        }

        return null;
    }

    private static void AddCandidate(List<(string Url, int Priority)> candidates, string rawUrl, int basePriority)
    {
        string decoded = System.Net.WebUtility.HtmlDecode(rawUrl).Trim();
        if (string.IsNullOrWhiteSpace(decoded) ||
            decoded.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            decoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int extPenalty = GetExtensionPriority(decoded);
        candidates.Add((decoded, basePriority + extPenalty));
    }

    private static int GetExtensionPriority(string urlOrPath)
    {
        int queryIdx = urlOrPath.IndexOfAny(['?', '#']);
        string clean = queryIdx >= 0 ? urlOrPath[..queryIdx] : urlOrPath;
        if (clean.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return 0;
        if (clean.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) return 1;
        if (clean.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)) return 2;
        if (clean.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return 5;
        if (clean.EndsWith(".gifv", StringComparison.OrdinalIgnoreCase)) return 9;
        return 3;
    }

    private static string? NormalizeExtractedTarget(string extracted, string? baseDirectory)
    {
        string trimmed = extracted.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = $"https:{trimmed}";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absUri))
        {
            if (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps)
            {
                return absUri.AbsoluteUri;
            }

            if (absUri.IsFile && File.Exists(absUri.LocalPath))
            {
                return absUri.LocalPath;
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            string relativeClean = trimmed.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string candidate = Path.GetFullPath(Path.Combine(baseDirectory, relativeClean));
            string normalizedBase = Path.GetFullPath(baseDirectory);
            if (candidate.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? NormalizeRemoteTarget(string extracted, Uri baseUri)
    {
        string trimmed = extracted.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = $"{baseUri.Scheme}:{trimmed}";
        }

        if (Uri.TryCreate(baseUri, trimmed, out Uri? resolved) &&
            (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
        {
            return resolved.AbsoluteUri;
        }

        return null;
    }

    private static bool LooksLikeHtml(ReadOnlySpan<byte> bytes)
    {
        int i = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            i = 3;
        }

        while (i < bytes.Length && bytes[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }

        if (i >= bytes.Length || bytes[i] != (byte)'<')
        {
            return false;
        }

        int probeLen = Math.Min(bytes.Length - i, 64);
        string head = Encoding.ASCII.GetString(bytes.Slice(i, probeLen));
        return head.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<meta", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<video", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] ReadPrefixBytes(string filePath, int maxBytes)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.SequentialScan);

        int len = (int)Math.Min(maxBytes, fs.Length);
        byte[] buffer = new byte[len];
        int total = 0;
        while (total < len)
        {
            int read = fs.Read(buffer, total, len - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total == len ? buffer : buffer[..total];
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[maxBytes];
        int total = 0;
        while (total < maxBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static string? ExtractAttribute(string tag, string attributeName)
    {
        Match m = Regex.Match(
            tag,
            $@"\b{Regex.Escape(attributeName)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>""']+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        if (!m.Success)
        {
            return null;
        }

        if (m.Groups[1].Success) return m.Groups[1].Value;
        if (m.Groups[2].Success) return m.Groups[2].Value;
        if (m.Groups[3].Success) return m.Groups[3].Value;
        return null;
    }

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"<(?:source|video)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceTagRegex();
}
