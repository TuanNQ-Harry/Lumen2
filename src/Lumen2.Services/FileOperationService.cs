using System.Runtime.InteropServices;

namespace Lumen2.Services;

/// <summary>
/// Captures the source and final destination paths of a move operation for Undo support.
/// </summary>
public sealed record FileMoveResult(string SourcePath, string DestinationPath);

/// <summary>
/// File operations: move to favorite folder with collision-avoidance naming, Undo move back,
/// and silent Windows Recycle Bin deletion.
/// </summary>
public sealed class FileOperationService
{
    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    /// <summary>
    /// Moves <paramref name="sourcePath"/> into <paramref name="targetDirectory"/>, appending
    /// <c> (1)</c>, <c> (2)</c>, etc. if a file with the same name already exists.
    /// Returns both original and final paths for Undo.
    /// </summary>
    public FileMoveResult MoveFileWithRename(string sourcePath, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Source file not found.", sourcePath);
        }

        if (!Directory.Exists(targetDirectory))
        {
            throw new DirectoryNotFoundException($"Target directory not found: {targetDirectory}");
        }

        string fullSourcePath = Path.GetFullPath(sourcePath);
        string fullTargetDir = Path.GetFullPath(targetDirectory);
        string? sourceDir = Path.GetDirectoryName(fullSourcePath);

        if (sourceDir is not null &&
            string.Equals(
                Path.TrimEndingDirectorySeparator(sourceDir),
                Path.TrimEndingDirectorySeparator(fullTargetDir),
                StringComparison.OrdinalIgnoreCase))
        {
            return new FileMoveResult(fullSourcePath, fullSourcePath);
        }

        string destPath = FindUniqueDestinationPath(fullTargetDir, Path.GetFileName(fullSourcePath));
        File.Move(fullSourcePath, destPath);
        return new FileMoveResult(fullSourcePath, destPath);
    }

    /// <summary>
    /// Reverts a previous <see cref="FileMoveResult"/> by moving the file back to its original directory
    /// (with collision-safe naming if a file now occupies the exact original path).
    /// </summary>
    public FileMoveResult UndoMove(FileMoveResult previousMove)
    {
        ArgumentNullException.ThrowIfNull(previousMove);
        return MoveBack(previousMove.DestinationPath, previousMove.SourcePath);
    }

    /// <summary>
    /// Moves a file from <paramref name="currentPath"/> back to <paramref name="originalPath"/>.
    /// </summary>
    public FileMoveResult MoveBack(string currentPath, string originalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);

        if (!File.Exists(currentPath))
        {
            throw new FileNotFoundException("Moved file not found for undo.", currentPath);
        }

        string fullCurrent = Path.GetFullPath(currentPath);
        string fullOriginal = Path.GetFullPath(originalPath);

        if (string.Equals(fullCurrent, fullOriginal, StringComparison.OrdinalIgnoreCase))
        {
            return new FileMoveResult(fullCurrent, fullOriginal);
        }

        string? originalDir = Path.GetDirectoryName(fullOriginal);
        if (string.IsNullOrWhiteSpace(originalDir))
        {
            throw new DirectoryNotFoundException($"Original directory could not be resolved for: {originalPath}");
        }

        Directory.CreateDirectory(originalDir);

        string destPath = File.Exists(fullOriginal)
            ? FindUniqueDestinationPath(originalDir, Path.GetFileName(fullOriginal))
            : fullOriginal;

        File.Move(fullCurrent, destPath);
        return new FileMoveResult(fullCurrent, destPath);
    }

    /// <summary>
    /// Sends <paramref name="filePath"/> to the Windows Recycle Bin silently without shell error UI.
    /// </summary>
    public void RecycleFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("File not found.", fullPath);
        }

        var operation = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = fullPath + "\0\0",
            fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent
        };

        int result = SHFileOperation(ref operation);
        if (result != 0)
        {
            throw new IOException($"Failed to recycle file. Shell error code: {result}", Marshal.GetExceptionForHR(result));
        }

        if (operation.fAnyOperationsAborted)
        {
            throw new OperationCanceledException($"Recycle operation was aborted for: {fullPath}");
        }
    }

    private static string FindUniqueDestinationPath(string targetDirectory, string fileName)
    {
        string directPath = Path.Combine(targetDirectory, fileName);
        if (!File.Exists(directPath))
        {
            return directPath;
        }

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        for (int i = 1; i <= 9999; i++)
        {
            string candidate = Path.Combine(targetDirectory, $"{baseName} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Cannot find unique filename after 9999 attempts for: {fileName}");
    }

    // Verified signature from Lumen\src\Lumen\Lumen.Services\FileOperationService.cs:82-100.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);
}
