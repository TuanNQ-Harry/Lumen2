using System.Net.Http;
using System.Security.Cryptography;
using Lumen2.Core.Models;
using RapidOcrNet;

namespace Lumen2.Translation;

/// <summary>
/// Describes a downloadable PP-OCR ONNX model pack for offline burned-in subtitle recognition.
/// </summary>
public sealed record OcrModelPackDescriptor(
    string PackId,
    string DisplayName,
    long ApproximateSizeBytes,
    string Subdirectory,
    string DetFileName,
    string? DetUrl,
    string? DetSha256,
    string ClsFileName,
    string? ClsUrl,
    string? ClsSha256,
    string RecFileName,
    string RecUrl,
    string? RecSha256,
    string KeysFileName,
    string KeysUrl,
    string? KeysSha256,
    bool UsesPPOCRv6);

/// <summary>
/// Manages local storage, resolution, and atomic SHA-256-verified downloads of PP-OCR ONNX subtitle models.
/// Default storage matches Whisper models under <c>%LOCALAPPDATA%\Lumen\Models\Ocr\</c>.
/// </summary>
public sealed class OcrModelManager
{
    public const string DefaultMultilingualPackId = "ppocr-v6-small";
    public const string KoreanPackId = "ppocr-v5-korean";

    private const string RapidOcrReleaseBase = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0";

    private static readonly OcrModelPackDescriptor V6MultilingualSmall = new(
        PackId: DefaultMultilingualPackId,
        DisplayName: "PP-OCRv6 Small (ZH / JA / EN / 50+ langs)",
        ApproximateSizeBytes: 31_240_000,
        Subdirectory: "v6",
        DetFileName: "PP-OCRv6_det_small.onnx",
        DetUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx",
        DetSha256: "090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f",
        ClsFileName: "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        ClsUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        ClsSha256: "54379ae5174d026780215fc748a7f31910dee36818e63d49e17dc598ecc82df7",
        RecFileName: "PP-OCRv6_rec_small.onnx",
        RecUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx",
        RecSha256: "6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884",
        KeysFileName: "ppocrv6_small_dict.txt",
        KeysUrl: $"{RapidOcrReleaseBase}/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt",
        KeysSha256: "b5f2bfe2bdd9448429e3e82b51c789775d9b42f2403d082b00662eb77e401c5d",
        UsesPPOCRv6: true);

    private static readonly OcrModelPackDescriptor V5Korean = new(
        PackId: KoreanPackId,
        DisplayName: "PP-OCRv5 Mobile (Korean Hangul + EN)",
        ApproximateSizeBytes: 12_800_000,
        Subdirectory: "v5",
        DetFileName: "ch_PP-OCRv5_mobile_det.onnx",
        DetUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx",
        DetSha256: null,
        ClsFileName: "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        ClsUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        ClsSha256: "54379ae5174d026780215fc748a7f31910dee36818e63d49e17dc598ecc82df7",
        RecFileName: "korean_PP-OCRv5_rec_mobile.onnx",
        RecUrl: $"{RapidOcrReleaseBase}/onnx/PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile.onnx",
        RecSha256: "cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b",
        KeysFileName: "ppocrv5_korean_dict.txt",
        KeysUrl: $"{RapidOcrReleaseBase}/paddle/PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile/ppocrv5_korean_dict.txt",
        KeysSha256: null,
        UsesPPOCRv6: false);

    private readonly HttpClient? _httpClient;
    private readonly bool _allowBundledFallback;

    public OcrModelManager(string? modelsDirectory = null, HttpClient? httpClient = null, bool allowBundledFallback = true)
    {
        ModelsDirectory = string.IsNullOrWhiteSpace(modelsDirectory)
            ? GetDefaultModelsDirectory()
            : Path.GetFullPath(modelsDirectory);
        _httpClient = httpClient;
        _allowBundledFallback = allowBundledFallback;
    }

    public string ModelsDirectory { get; }

    public static string GetDefaultModelsDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lumen",
        "Models",
        "Ocr");

    public static OcrModelPackDescriptor SelectPackForLanguage(string? sourceLanguage)
    {
        string normalized = TranslationLanguages.NormalizeSourceLanguage(sourceLanguage);
        return string.Equals(normalized, "ko", StringComparison.OrdinalIgnoreCase)
            ? V5Korean
            : V6MultilingualSmall;
    }

    public bool IsModelPackInstalled(string? sourceLanguage) =>
        TryResolveModelSet(sourceLanguage, out _, out _);

    public bool TryResolveModelSet(
        string? sourceLanguage,
        out RapidOcrModelSet modelSet,
        out bool usesPPOCRv6)
    {
        OcrModelPackDescriptor pack = SelectPackForLanguage(sourceLanguage);
        usesPPOCRv6 = pack.UsesPPOCRv6;

        string? detPath = ResolveModelFilePath(pack.Subdirectory, pack.DetFileName);
        string? clsPath = ResolveClsFilePath(pack.ClsFileName);
        string? recPath = ResolveModelFilePath(pack.Subdirectory, pack.RecFileName);
        string? keysPath = ResolveModelFilePath(pack.Subdirectory, pack.KeysFileName);

        if (detPath is null || clsPath is null || recPath is null || keysPath is null)
        {
            modelSet = default!;
            return false;
        }

        RapidOcrModelSet baseSet = pack.UsesPPOCRv6
            ? RapidOcrModelSet.PPOCRv6Small
            : RapidOcrModelSet.PPOCRv5Latin;

        modelSet = baseSet with
        {
            DetModelPath = detPath,
            ClsModelPath = clsPath,
            RecModelPath = recPath,
            KeysPath = keysPath
        };
        return true;
    }

    public async Task<RapidOcrModelSet> DownloadModelPackAsync(
        string? sourceLanguage,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        OcrModelPackDescriptor pack = SelectPackForLanguage(sourceLanguage);
        string packDir = Path.Combine(ModelsDirectory, pack.Subdirectory);
        Directory.CreateDirectory(packDir);

        var items = new List<(string Url, string DestPath, string? ExpectedSha)>(4);

        if (ResolveModelFilePath(pack.Subdirectory, pack.DetFileName) is null && pack.DetUrl is not null)
        {
            items.Add((pack.DetUrl, Path.Combine(packDir, pack.DetFileName), pack.DetSha256));
        }

        if (ResolveClsFilePath(pack.ClsFileName) is null && pack.ClsUrl is not null)
        {
            string v5Dir = Path.Combine(ModelsDirectory, "v5");
            Directory.CreateDirectory(v5Dir);
            items.Add((pack.ClsUrl, Path.Combine(v5Dir, pack.ClsFileName), pack.ClsSha256));
        }

        if (ResolveModelFilePath(pack.Subdirectory, pack.RecFileName) is null)
        {
            items.Add((pack.RecUrl, Path.Combine(packDir, pack.RecFileName), pack.RecSha256));
        }

        if (ResolveModelFilePath(pack.Subdirectory, pack.KeysFileName) is null)
        {
            items.Add((pack.KeysUrl, Path.Combine(packDir, pack.KeysFileName), pack.KeysSha256));
        }

        HttpClient client = _httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        bool ownsClient = _httpClient is null;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                (string url, string dest, string? sha) = items[i];
                int stepIndex = i;
                var stepProgress = progress is null
                    ? null
                    : new Progress<double>(pct =>
                        progress.Report((stepIndex + Math.Clamp(pct, 0, 1)) / Math.Max(1, items.Count)));
                await DownloadFileAtomicAsync(client, url, dest, sha, stepProgress, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }

        progress?.Report(1.0);
        if (!TryResolveModelSet(sourceLanguage, out RapidOcrModelSet resolved, out _))
        {
            throw new InvalidOperationException($"OCR model pack '{pack.PackId}' remained incomplete after download.");
        }

        return resolved;
    }

    private string? ResolveModelFilePath(string subdir, string fileName)
    {
        if (!WhisperModelManager.IsSafeFileName(fileName))
        {
            return null;
        }

        string userPath = Path.Combine(ModelsDirectory, subdir, fileName);
        if (File.Exists(userPath) && new FileInfo(userPath).Length > 0)
        {
            return userPath;
        }

        if (_allowBundledFallback)
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "models", subdir, fileName);
            if (File.Exists(bundled) && new FileInfo(bundled).Length > 0)
            {
                return bundled;
            }
        }

        return null;
    }

    private string? ResolveClsFilePath(string clsFileName) =>
        ResolveModelFilePath("v5", clsFileName) ?? ResolveModelFilePath("v6", clsFileName);

    private static async Task DownloadFileAtomicAsync(
        HttpClient client,
        string url,
        string destinationPath,
        string? expectedSha256,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using HttpResponseMessage response = await client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            await using Stream networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, useAsync: true))
            {
                byte[] buffer = new byte[81_920];
                long downloaded = 0;
                int read;
                while ((read = await networkStream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    if (totalBytes is > 0)
                    {
                        progress?.Report((double)downloaded / totalBytes.Value);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var checkStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920, useAsync: true);
                byte[] hash = await SHA256.HashDataAsync(checkStream, ct).ConfigureAwait(false);
                string actualHex = Convert.ToHexString(hash).ToLowerInvariant();
                if (!string.Equals(actualHex, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-256 mismatch for '{Path.GetFileName(destinationPath)}' (expected {expectedSha256}, got {actualHex}).");
                }
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            throw;
        }
    }
}
