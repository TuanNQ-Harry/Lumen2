using System.Buffers;
using Lumen2.Core.Models;
using Whisper.net.Ggml;

namespace Lumen2.Translation;

/// <summary>
/// Availability status for a catalogued offline Whisper translation model.
/// </summary>
public sealed record TranslationModelStatus(
    TranslationModelOption Option,
    string LocalPath,
    bool IsInstalled,
    long InstalledBytes);

/// <summary>
/// Manages local storage, lookup, and atomic download of Whisper GGML and Silero VAD models.
/// Default directory is <c>%LOCALAPPDATA%\Lumen\Models\Whisper\</c> so existing models are reused automatically.
/// </summary>
public sealed class WhisperModelManager
{
    private const long EstimatedSileroVadBytes = 1_000_000L;
    private const int DownloadBufferSize = 81_920;

    private readonly string _modelsDirectory;
    private readonly Func<GgmlType, QuantizationType, CancellationToken, Task<Stream>> _modelStreamFactory;
    private readonly Func<CancellationToken, Task<Stream>> _vadStreamFactory;

    /// <summary>
    /// Initializes a new <see cref="WhisperModelManager"/>.
    /// </summary>
    /// <param name="modelsDirectory">Optional custom directory for unit testing; defaults to <see cref="GetDefaultModelsDirectory"/>.</param>
    /// <param name="modelStreamFactory">Optional stream provider overriding <see cref="WhisperGgmlDownloader"/>.</param>
    /// <param name="vadStreamFactory">Optional VAD stream provider overriding <see cref="WhisperGgmlDownloader"/>.</param>
    public WhisperModelManager(
        string? modelsDirectory = null,
        Func<GgmlType, QuantizationType, CancellationToken, Task<Stream>>? modelStreamFactory = null,
        Func<CancellationToken, Task<Stream>>? vadStreamFactory = null)
    {
        _modelsDirectory = string.IsNullOrWhiteSpace(modelsDirectory)
            ? GetDefaultModelsDirectory()
            : Path.GetFullPath(modelsDirectory);

        // Verified against Whisper.net 1.9.1: WhisperGgmlDownloader.Default.GetGgmlModelAsync & GetGgmlSileroVadModelAsync
        _modelStreamFactory = modelStreamFactory
            ?? ((type, quant, ct) => WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, quant, ct));
        _vadStreamFactory = vadStreamFactory
            ?? (ct => WhisperGgmlDownloader.Default.GetGgmlSileroVadModelAsync(SileroVadType.V6_2_0, ct));
    }

    /// <summary>Directory where GGML and VAD models are stored.</summary>
    public string ModelsDirectory => _modelsDirectory;

    /// <summary>
    /// Returns the default Whisper model directory (<c>%LOCALAPPDATA%\Lumen\Models\Whisper</c>).
    /// </summary>
    public static string GetDefaultModelsDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lumen",
        "Models",
        "Whisper");

    /// <summary>
    /// Returns the supported translation model catalog.
    /// </summary>
    public static IReadOnlyList<TranslationModelOption> GetCatalog() => TranslationModelOption.Catalog;

    /// <summary>
    /// Resolves a model filename inside <see cref="ModelsDirectory"/>, rejecting directory traversal.
    /// </summary>
    public string GetModelPath(string modelFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelFileName);
        string trimmed = modelFileName.Trim();
        if (!IsSafeFileName(trimmed))
        {
            throw new ArgumentException("Model filename must be a plain file name without directory traversal.", nameof(modelFileName));
        }

        return Path.Combine(_modelsDirectory, trimmed);
    }

    /// <summary>Returns the local path for the Silero v6.2.0 VAD model.</summary>
    public string GetVadModelPath() => GetModelPath(TranslationModelOption.VadModelFileName);

    /// <summary>Returns true if the specified model file exists on disk and is non-empty.</summary>
    public bool IsModelInstalled(string modelFileName) => IsValidNonEmptyFile(GetModelPath(modelFileName));

    /// <summary>Returns true if the Silero VAD model exists on disk and is non-empty.</summary>
    public bool IsVadModelInstalled() => IsValidNonEmptyFile(GetVadModelPath());

    /// <summary>
    /// Resolves an installed translation model path, checking <paramref name="preferredFileName"/> first
    /// and falling back through recommended/installed catalog models.
    /// </summary>
    public string? ResolveAvailableModelPath(string? preferredFileName = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredFileName) &&
            IsSafeFileName(preferredFileName) &&
            IsModelInstalled(preferredFileName))
        {
            return GetModelPath(preferredFileName);
        }

        string[] fallbackOrder =
        [
            TranslationModelOption.DefaultModelFileName,
            TranslationModelOption.FallbackModelFileName,
            TranslationModelOption.LargeModelFileName
        ];

        foreach (string candidate in fallbackOrder)
        {
            if (IsModelInstalled(candidate))
            {
                return GetModelPath(candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// Returns installation status for every model in <see cref="TranslationModelOption.Catalog"/>.
    /// </summary>
    public IReadOnlyList<TranslationModelStatus> GetModelStatuses()
    {
        var catalog = TranslationModelOption.Catalog;
        var results = new List<TranslationModelStatus>(catalog.Count);

        foreach (TranslationModelOption option in catalog)
        {
            string localPath = GetModelPath(option.FileName);
            var info = new FileInfo(localPath);
            bool installed = info.Exists && info.Length > 0;
            results.Add(new TranslationModelStatus(option, localPath, installed, installed ? info.Length : 0L));
        }

        return results;
    }

    /// <summary>
    /// Maps a supported catalog model filename to its Whisper.net <see cref="GgmlType"/> and <see cref="QuantizationType"/>.
    /// </summary>
    public static (GgmlType Type, QuantizationType Quantization, long ApproximateBytes) ResolveCatalogSpec(string modelFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelFileName);

        return modelFileName.Trim() switch
        {
            TranslationModelOption.FallbackModelFileName =>
                (GgmlType.Base, QuantizationType.NoQuantization, TranslationModelOption.Catalog[0].ApproximateSizeBytes),
            TranslationModelOption.DefaultModelFileName =>
                (GgmlType.Medium, QuantizationType.Q5_0, TranslationModelOption.Catalog[1].ApproximateSizeBytes),
            TranslationModelOption.LargeModelFileName =>
                (GgmlType.LargeV3, QuantizationType.Q5_0, TranslationModelOption.Catalog[2].ApproximateSizeBytes),
            _ => throw new ArgumentOutOfRangeException(
                nameof(modelFileName),
                modelFileName,
                "Unsupported Whisper translation model filename.")
        };
    }

    /// <summary>
    /// Downloads the specified catalog model atomically into <see cref="ModelsDirectory"/> via a temporary file.
    /// </summary>
    public async Task<string> DownloadModelAsync(
        string modelFileName,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        (GgmlType ggmlType, QuantizationType quantization, long expectedBytes) = ResolveCatalogSpec(modelFileName);
        string destinationPath = GetModelPath(modelFileName);

        await DownloadStreamAtomicallyAsync(
            destinationPath,
            expectedBytes,
            token => _modelStreamFactory(ggmlType, quantization, token),
            progress,
            ct).ConfigureAwait(false);

        return destinationPath;
    }

    /// <summary>
    /// Downloads the Silero v6.2.0 VAD model atomically into <see cref="ModelsDirectory"/> via a temporary file.
    /// </summary>
    public async Task<string> DownloadVadModelAsync(
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string destinationPath = GetVadModelPath();

        await DownloadStreamAtomicallyAsync(
            destinationPath,
            EstimatedSileroVadBytes,
            _vadStreamFactory,
            progress,
            ct).ConfigureAwait(false);

        return destinationPath;
    }

    private async Task DownloadStreamAtomicallyAsync(
        string destinationPath,
        long fallbackExpectedBytes,
        Func<CancellationToken, Task<Stream>> openStreamAsync,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(_modelsDirectory);
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);
        bool moved = false;

        try
        {
            progress?.Report(0.0);

            await using (Stream source = await openStreamAsync(ct).ConfigureAwait(false))
            await using (var destination = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DownloadBufferSize,
                useAsync: true))
            {
                long expectedBytes = source.CanSeek && source.Length > 0
                    ? source.Length
                    : fallbackExpectedBytes;
                long totalRead = 0;

                while (true)
                {
                    int bytesRead = await source.ReadAsync(buffer.AsMemory(0, DownloadBufferSize), ct).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (expectedBytes > 0)
                    {
                        double ratio = Math.Clamp((double)totalRead / expectedBytes, 0.0, 0.99);
                        progress?.Report(ratio);
                    }
                }

                await destination.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: true);
            moved = true;
            progress?.Report(1.0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!moved)
            {
                TryDeleteTempFile(tempPath);
            }
        }
    }

    internal static bool IsSafeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        string trimmed = fileName.Trim();
        if (trimmed is "." or "..")
        {
            return false;
        }

        return string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal);
    }

    private static bool IsValidNonEmptyFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length > 0;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of abandoned temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of abandoned temp file.
        }
    }
}
