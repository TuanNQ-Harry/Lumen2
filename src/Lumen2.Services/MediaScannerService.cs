using Lumen2.Core.Models;

namespace Lumen2.Services;

/// <summary>
/// Progress snapshot emitted during recursive media scanning.
/// </summary>
public sealed record MediaScanProgress(int FilesFound, int DirectoriesVisited, string? CurrentDirectory);

/// <summary>
/// Safely enumerates supported media files across folders without failing on inaccessible directories.
/// </summary>
public sealed class MediaScannerService
{
    private static EnumerationOptions CreateSafeOptions(bool recursive) => new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        RecurseSubdirectories = recursive
    };

    /// <summary>
    /// Enumerates supported media files inside <paramref name="folderPath"/>, optionally recursing into subdirectories.
    /// Returns an empty list if the folder does not exist or is inaccessible.
    /// </summary>
    public IReadOnlyList<string> ScanFolder(string folderPath, bool recursive = false)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return Array.Empty<string>();
        }

        var results = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folderPath, "*", CreateSafeOptions(recursive)))
            {
                if (SupportedExtensions.IsSupported(file))
                {
                    results.Add(file);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
        {
            // Return whatever was safely discovered prior to directory removal or access failure.
        }

        return results;
    }

    /// <summary>
    /// Scans files and directories in batches, skipping hidden/system/inaccessible folders cleanly.
    /// </summary>
    public async Task ScanPathsAsync(
        IEnumerable<string> paths,
        int batchSize,
        Func<IReadOnlyList<string>, CancellationToken, Task> onBatch,
        IProgress<MediaScanProgress>? progress = null,
        CancellationToken ct = default,
        bool recursive = true)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(onBatch);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        var batch = new List<string>(batchSize);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var state = new ScanCounters();

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(path))
            {
                if (SupportedExtensions.IsSupported(path) && seen.Add(path))
                {
                    batch.Add(path);
                    state.FilesFound++;
                    await FlushIfNeededAsync(batch, batchSize, onBatch, ct).ConfigureAwait(false);
                }

                continue;
            }

            if (!Directory.Exists(path))
            {
                continue;
            }

            await foreach (var file in EnumerateSupportedFilesAsync(path, recursive, state, progress, ct).ConfigureAwait(false))
            {
                if (seen.Add(file))
                {
                    batch.Add(file);
                    state.FilesFound++;
                    if (state.FilesFound % batchSize == 0)
                    {
                        progress?.Report(new MediaScanProgress(state.FilesFound, state.DirectoriesVisited, Path.GetDirectoryName(file)));
                    }

                    await FlushIfNeededAsync(batch, batchSize, onBatch, ct).ConfigureAwait(false);
                }
            }
        }

        if (batch.Count > 0)
        {
            await onBatch(batch.ToList(), ct).ConfigureAwait(false);
        }

        progress?.Report(new MediaScanProgress(state.FilesFound, state.DirectoriesVisited, null));
    }

    private static async IAsyncEnumerable<string> EnumerateSupportedFilesAsync(
        string root,
        bool recursive,
        ScanCounters state,
        IProgress<MediaScanProgress>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var localOptions = CreateSafeOptions(recursive: false);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = stack.Pop();
            state.DirectoriesVisited++;
            progress?.Report(new MediaScanProgress(state.FilesFound, state.DirectoriesVisited, directory));

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*", localOptions);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (SupportedExtensions.IsSupported(file))
                {
                    yield return file;
                }
            }

            if (!recursive)
            {
                continue;
            }

            IEnumerable<string> directories;
            try
            {
                directories = Directory.EnumerateDirectories(directory, "*", localOptions);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
            {
                continue;
            }

            foreach (var child in directories)
            {
                ct.ThrowIfCancellationRequested();
                stack.Push(child);
            }

            await Task.Yield();
        }
    }

    private static async Task FlushIfNeededAsync(
        List<string> batch,
        int batchSize,
        Func<IReadOnlyList<string>, CancellationToken, Task> onBatch,
        CancellationToken ct)
    {
        if (batch.Count < batchSize)
        {
            return;
        }

        var snapshot = batch.ToList();
        batch.Clear();
        await onBatch(snapshot, ct).ConfigureAwait(false);
    }

    private sealed class ScanCounters
    {
        public int FilesFound;
        public int DirectoriesVisited;
    }
}
