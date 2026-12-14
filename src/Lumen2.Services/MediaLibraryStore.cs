using System.Globalization;
using Lumen2.Core.Models;
using Microsoft.Data.Sqlite;

namespace Lumen2.Services;

/// <summary>
/// Persisted row returned by <see cref="MediaLibraryStore"/>.
/// </summary>
public sealed record MediaEntryRecord(
    string FilePath,
    string FolderPath,
    string FileName,
    long FileSize,
    long LastModifiedUtcTicks,
    MediaType MediaType,
    double? Duration,
    int? PixelWidth,
    int? PixelHeight,
    double LastPosition,
    long LastPlayedUtcTicks);

/// <summary>
/// Metadata payload for upserting entries into <see cref="MediaLibraryStore"/>.
/// </summary>
public sealed record MediaEntryUpsert(
    string FilePath,
    long FileSize,
    long LastModifiedUtcTicks,
    MediaType MediaType,
    double? Duration = null,
    int? PixelWidth = null,
    int? PixelHeight = null)
{
    /// <summary>
    /// Creates an upsert payload from an existing <see cref="PlaylistItem"/>.
    /// </summary>
    public static MediaEntryUpsert FromPlaylistItem(PlaylistItem item, long lastModifiedUtcTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new MediaEntryUpsert(
            item.FilePath,
            item.FileSize,
            lastModifiedUtcTicks,
            item.Type,
            item.Duration,
            item.PixelWidth,
            item.PixelHeight);
    }
}

/// <summary>
/// Unified single-file WAL SQLite persistence store for media metadata and playback resume positions.
/// Replaces v1's split media_index.db, metadata.db, and watch_history.json stores without any startup dump.
/// </summary>
public sealed class MediaLibraryStore : IDisposable, IAsyncDisposable
{
    /// <summary>Default maximum row cap before oldest unplayed entries are pruned.</summary>
    public const int DefaultMaxRows = 50_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SqliteConnection _connection;

    private readonly SqliteCommand _savePositionCmd;
    private readonly SqliteParameter _posFilePathParam;
    private readonly SqliteParameter _posFolderPathParam;
    private readonly SqliteParameter _posFileNameParam;
    private readonly SqliteParameter _posFileSizeParam;
    private readonly SqliteParameter _posLastModifiedParam;
    private readonly SqliteParameter _posMediaTypeParam;
    private readonly SqliteParameter _posLastPositionParam;
    private readonly SqliteParameter _posLastPlayedParam;

    private readonly SqliteCommand _getPositionCmd;
    private readonly SqliteParameter _getPosFilePathParam;

    private readonly SqliteCommand _getEntryCmd;
    private readonly SqliteParameter _getEntryFilePathParam;

    private readonly SqliteCommand _upsertMetadataCmd;
    private readonly SqliteParameter _metaFilePathParam;
    private readonly SqliteParameter _metaFolderPathParam;
    private readonly SqliteParameter _metaFileNameParam;
    private readonly SqliteParameter _metaFileSizeParam;
    private readonly SqliteParameter _metaLastModifiedParam;
    private readonly SqliteParameter _metaMediaTypeParam;
    private readonly SqliteParameter _metaDurationParam;
    private readonly SqliteParameter _metaWidthParam;
    private readonly SqliteParameter _metaHeightParam;

    private readonly SqliteCommand _getByFolderCmd;
    private readonly SqliteParameter _folderParam;
    private readonly SqliteParameter _folderLimitParam;

    private readonly SqliteCommand _getRecentlyPlayedCmd;
    private readonly SqliteParameter _recentLimitParam;

    private readonly SqliteCommand _removePathCmd;
    private readonly SqliteParameter _removeFilePathParam;

    private int _knownRowCount;
    private int _writesSincePruneCheck;
    private volatile bool _disposed;
    private int _disposeStarted;

    /// <summary>
    /// Opens (or creates) the unified WAL SQLite database at <paramref name="dbPath"/> or the default path,
    /// enforcing <paramref name="maxRows"/> auto-pruning (<c>0</c> disables automatic pruning).
    /// </summary>
    public MediaLibraryStore(string? dbPath = null, int maxRows = DefaultMaxRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);

        MaxRows = maxRows;
        DatabasePath = string.IsNullOrWhiteSpace(dbPath) ? GetDefaultDatabasePath() : dbPath;
        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath
        }.ConnectionString;

        _connection = new SqliteConnection(connectionString);
        _connection.Open();

        InitializeSchema(_connection);
        _knownRowCount = QueryRowCountSync(_connection);

        (_savePositionCmd, _posFilePathParam, _posFolderPathParam, _posFileNameParam,
            _posFileSizeParam, _posLastModifiedParam, _posMediaTypeParam,
            _posLastPositionParam, _posLastPlayedParam) = BuildSavePositionCommand(_connection);

        (_getPositionCmd, _getPosFilePathParam) = BuildSinglePathCommand(
            _connection,
            "SELECT LastPosition FROM MediaEntry WHERE FilePath = @filePath LIMIT 1;");

        (_getEntryCmd, _getEntryFilePathParam) = BuildSinglePathCommand(
            _connection,
            """
            SELECT FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks, MediaType,
                   Duration, PixelWidth, PixelHeight, LastPosition, LastPlayedUtcTicks
            FROM MediaEntry
            WHERE FilePath = @filePath
            LIMIT 1;
            """);

        (_upsertMetadataCmd, _metaFilePathParam, _metaFolderPathParam, _metaFileNameParam,
            _metaFileSizeParam, _metaLastModifiedParam, _metaMediaTypeParam,
            _metaDurationParam, _metaWidthParam, _metaHeightParam) = BuildUpsertMetadataCommand(_connection);

        (_getByFolderCmd, _folderParam, _folderLimitParam) = BuildGetByFolderCommand(_connection);
        (_getRecentlyPlayedCmd, _recentLimitParam) = BuildGetRecentlyPlayedCommand(_connection);
        (_removePathCmd, _removeFilePathParam) = BuildSinglePathCommand(
            _connection,
            "DELETE FROM MediaEntry WHERE FilePath = @filePath;");
    }

    /// <summary>Full path to the SQLite database file.</summary>
    public string DatabasePath { get; }

    /// <summary>Maximum row count enforced by auto-pruning (<c>0</c> indicates disabled).</summary>
    public int MaxRows { get; }

    /// <summary>
    /// Returns the default database path under <c>%LOCALAPPDATA%\Lumen2\lumen2.db</c>.
    /// </summary>
    public static string GetDefaultDatabasePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Lumen2", "lumen2.db");
    }

    /// <summary>
    /// Atomically saves playback resume position and timestamp for <paramref name="filePath"/>,
    /// creating the row if the file was not yet indexed.
    /// </summary>
    public async Task SavePlaybackPositionAsync(string filePath, double positionSeconds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string normalizedFilePath = NormalizeFilePath(filePath);
        double clampedPosition = double.IsFinite(positionSeconds) && positionSeconds > 0 ? positionSeconds : 0d;
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        string folderPath = NormalizeFolderPath(Path.GetDirectoryName(normalizedFilePath));
        string fileName = Path.GetFileName(normalizedFilePath);
        MediaType mediaType = SupportedExtensions.GetMediaType(normalizedFilePath);
        (long fileSize, long lastModifiedUtcTicks) = TryReadFileFingerprint(normalizedFilePath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _posFilePathParam.Value = normalizedFilePath;
            _posFolderPathParam.Value = folderPath;
            _posFileNameParam.Value = fileName;
            _posFileSizeParam.Value = fileSize;
            _posLastModifiedParam.Value = lastModifiedUtcTicks;
            _posMediaTypeParam.Value = (int)mediaType;
            _posLastPositionParam.Value = clampedPosition;
            _posLastPlayedParam.Value = nowTicks;

            await _savePositionCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await MaybeAutoPruneAsync(transaction: null, newlyWrittenCount: 1, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Returns the saved playback position in seconds, or <c>0</c> if the file has no recorded position.
    /// </summary>
    public async Task<double> GetPlaybackPositionAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string normalizedFilePath = NormalizeFilePath(filePath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _getPosFilePathParam.Value = normalizedFilePath;
            var result = await _getPositionCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is null or DBNull ? 0d : Convert.ToDouble(result, CultureInfo.InvariantCulture);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Retrieves a single entry by path (case-insensitively on Windows paths), or <c>null</c> if not stored.
    /// </summary>
    public async Task<MediaEntryRecord?> GetEntryAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string normalizedFilePath = NormalizeFilePath(filePath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _getEntryFilePathParam.Value = normalizedFilePath;
            using var reader = await _getEntryCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? ReadRecord(reader)
                : null;
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Returns the most recently played media entries ordered by <c>LastPlayedUtcTicks DESC</c>.
    /// </summary>
    public async Task<IReadOnlyList<MediaEntryRecord>> GetRecentlyPlayedAsync(int limit = 50, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _recentLimitParam.Value = limit;
            using var reader = await _getRecentlyPlayedCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await ReadAllRecordsAsync(reader, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Upserts metadata for a single file while preserving existing playback resume state.
    /// </summary>
    public Task UpsertMetadataAsync(
        string filePath,
        long fileSize,
        long lastModifiedUtcTicks,
        MediaType mediaType,
        double? duration = null,
        int? pixelWidth = null,
        int? pixelHeight = null,
        CancellationToken ct = default)
    {
        return UpsertMetadataAsync(
            new MediaEntryUpsert(filePath, fileSize, lastModifiedUtcTicks, mediaType, duration, pixelWidth, pixelHeight),
            ct);
    }

    /// <summary>
    /// Upserts metadata for a single <see cref="MediaEntryUpsert"/> entry while preserving playback state.
    /// </summary>
    public async Task UpsertMetadataAsync(MediaEntryUpsert entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.FilePath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            BindUpsertMetadataParameters(entry);
            await _upsertMetadataCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await MaybeAutoPruneAsync(transaction: null, newlyWrittenCount: 1, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Upserts a batch of media entries inside a single SQLite transaction and enforces <see cref="MaxRows"/>.
    /// </summary>
    public async Task UpsertBatchAsync(IEnumerable<MediaEntryUpsert> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var materialized = entries as ICollection<MediaEntryUpsert> ?? entries.ToList();
        if (materialized.Count == 0)
        {
            return;
        }

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            _upsertMetadataCmd.Transaction = transaction;
            try
            {
                int written = 0;
                foreach (var entry in materialized)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(entry.FilePath))
                    {
                        continue;
                    }

                    BindUpsertMetadataParameters(entry);
                    await _upsertMetadataCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    written++;
                }

                await MaybeAutoPruneAsync(transaction, written, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _upsertMetadataCmd.Transaction = null;
            }
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Queries indexed entries belonging directly to <paramref name="folderPath"/> ordered by case-insensitive filename.
    /// </summary>
    public async Task<IReadOnlyList<MediaEntryRecord>> GetByFolderAsync(
        string folderPath,
        int? limit = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        if (limit is <= 0)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit.Value, 0);
        }

        string normalizedFolder = NormalizeFolderPath(folderPath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _folderParam.Value = normalizedFolder;
            _folderLimitParam.Value = limit ?? -1;

            using var reader = await _getByFolderCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await ReadAllRecordsAsync(reader, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Updates stored path, folder, and filename when a media file is moved or renamed.
    /// </summary>
    public async Task RenamePathAsync(string oldPath, string newPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPath);

        string normalizedOld = NormalizeFilePath(oldPath);
        string normalizedNew = NormalizeFilePath(newPath);

        if (string.Equals(normalizedOld, normalizedNew, StringComparison.Ordinal))
        {
            return;
        }

        string newFolder = NormalizeFolderPath(Path.GetDirectoryName(normalizedNew));
        string newName = Path.GetFileName(normalizedNew);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                using (var deleteTargetCmd = _connection.CreateCommand())
                {
                    deleteTargetCmd.Transaction = transaction;
                    deleteTargetCmd.CommandText =
                        "DELETE FROM MediaEntry WHERE FilePath = @newPath AND FilePath <> @oldPath COLLATE BINARY;";
                    deleteTargetCmd.Parameters.AddWithValue("@newPath", normalizedNew);
                    deleteTargetCmd.Parameters.AddWithValue("@oldPath", normalizedOld);
                    int deleted = await deleteTargetCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    _knownRowCount = Math.Max(0, _knownRowCount - deleted);
                }

                using (var updateCmd = _connection.CreateCommand())
                {
                    updateCmd.Transaction = transaction;
                    updateCmd.CommandText = """
                        UPDATE MediaEntry
                        SET FilePath = @newPath,
                            FolderPath = @newFolder,
                            FileName = @newName
                        WHERE FilePath = @oldPath;
                        """;
                    updateCmd.Parameters.AddWithValue("@newPath", normalizedNew);
                    updateCmd.Parameters.AddWithValue("@newFolder", newFolder);
                    updateCmd.Parameters.AddWithValue("@newName", newName);
                    updateCmd.Parameters.AddWithValue("@oldPath", normalizedOld);
                    await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Deletes the database entry for <paramref name="filePath"/> if present.
    /// </summary>
    public async Task RemovePathAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string normalizedFilePath = NormalizeFilePath(filePath);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            _removeFilePathParam.Value = normalizedFilePath;
            int deleted = await _removePathCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _knownRowCount = Math.Max(0, _knownRowCount - deleted);
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <summary>
    /// Prunes oldest/unplayed rows so total rows do not exceed <paramref name="maxRows"/>, returning deleted row count.
    /// </summary>
    public async Task<int> PruneToMaxRowsAsync(int maxRows = DefaultMaxRows, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);

        var gateToken = await AcquireGateAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                int deleted = await ExecutePruneAsync(maxRows, transaction, ct).ConfigureAwait(false);
                _knownRowCount = await QueryRowCountAsync(transaction, ct).ConfigureAwait(false);
                _writesSincePruneCheck = 0;
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return deleted;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            ReleaseGate(gateToken);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }

        _gate.Wait();
        try
        {
            DisposeResources();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
            _disposeCts.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            DisposeResources();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
            _disposeCts.Dispose();
        }
    }

    private async Task<CancellationTokenSource> AcquireGateAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(MediaLibraryStore));
        }

        try
        {
            await _gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            if (_disposed)
            {
                _gate.Release();
                linkedCts.Dispose();
                throw new ObjectDisposedException(nameof(MediaLibraryStore));
            }

            return linkedCts;
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            linkedCts.Dispose();
            throw new ObjectDisposedException(nameof(MediaLibraryStore));
        }
        catch (ObjectDisposedException)
        {
            linkedCts.Dispose();
            throw new ObjectDisposedException(nameof(MediaLibraryStore));
        }
        catch
        {
            linkedCts.Dispose();
            throw;
        }
    }

    private void ReleaseGate(CancellationTokenSource linkedCts)
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposal completed after cancellation woke a concurrent waiter.
        }
        finally
        {
            linkedCts.Dispose();
        }
    }

    private void DisposeResources()
    {
        _savePositionCmd.Dispose();
        _getPositionCmd.Dispose();
        _getEntryCmd.Dispose();
        _upsertMetadataCmd.Dispose();
        _getByFolderCmd.Dispose();
        _getRecentlyPlayedCmd.Dispose();
        _removePathCmd.Dispose();

        _connection.Close();
        SqliteConnection.ClearPool(_connection);
        _connection.Dispose();
    }

    private async Task MaybeAutoPruneAsync(SqliteTransaction? transaction, int newlyWrittenCount, CancellationToken ct)
    {
        if (MaxRows <= 0 || newlyWrittenCount <= 0)
        {
            return;
        }

        _writesSincePruneCheck += newlyWrittenCount;

        // Small caps (including unit tests) prune immediately at MaxRows. Larger production caps
        // batch prune checks and reclaim headroom so crossing MaxRows never thrashes every write.
        int headroom = MaxRows >= 500 ? Math.Min(2000, Math.Max(1, MaxRows / 20)) : 0;
        int checkInterval = MaxRows >= 500 ? Math.Min(500, headroom) : 1;
        int projectedCount = _knownRowCount + _writesSincePruneCheck;

        if (projectedCount <= MaxRows)
        {
            return;
        }

        if (headroom > 0 &&
            _writesSincePruneCheck < checkInterval &&
            projectedCount <= MaxRows + headroom)
        {
            return;
        }

        int currentCount = await QueryRowCountAsync(transaction, ct).ConfigureAwait(false);
        if (currentCount > MaxRows)
        {
            int targetRows = Math.Max(1, MaxRows - headroom);
            int deleted = await ExecutePruneAsync(targetRows, transaction, ct).ConfigureAwait(false);
            _knownRowCount = Math.Max(0, currentCount - deleted);
        }
        else
        {
            _knownRowCount = currentCount;
        }

        _writesSincePruneCheck = 0;
    }

    private async Task<int> ExecutePruneAsync(int maxRows, SqliteTransaction? transaction, CancellationToken ct)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM MediaEntry
            WHERE FilePath NOT IN (
                SELECT FilePath
                FROM MediaEntry
                ORDER BY LastPlayedUtcTicks DESC, LastModifiedUtcTicks DESC
                LIMIT @maxRows
            );
            """;
        cmd.Parameters.AddWithValue("@maxRows", maxRows);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> QueryRowCountAsync(SqliteTransaction? transaction, CancellationToken ct)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*) FROM MediaEntry;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static int QueryRowCountSync(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM MediaEntry;";
        var result = cmd.ExecuteScalar();
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private void BindUpsertMetadataParameters(MediaEntryUpsert entry)
    {
        string normalizedFilePath = NormalizeFilePath(entry.FilePath);
        string folderPath = NormalizeFolderPath(Path.GetDirectoryName(normalizedFilePath));
        string fileName = Path.GetFileName(normalizedFilePath);

        _metaFilePathParam.Value = normalizedFilePath;
        _metaFolderPathParam.Value = folderPath;
        _metaFileNameParam.Value = fileName;
        _metaFileSizeParam.Value = entry.FileSize;
        _metaLastModifiedParam.Value = entry.LastModifiedUtcTicks;
        _metaMediaTypeParam.Value = (int)entry.MediaType;
        _metaDurationParam.Value = (object?)entry.Duration ?? DBNull.Value;
        _metaWidthParam.Value = (object?)entry.PixelWidth ?? DBNull.Value;
        _metaHeightParam.Value = (object?)entry.PixelHeight ?? DBNull.Value;
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var pragmaCmd = connection.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=5000;
            """;
        pragmaCmd.ExecuteNonQuery();

        using var ddlCmd = connection.CreateCommand();
        ddlCmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MediaEntry (
                FilePath TEXT PRIMARY KEY COLLATE NOCASE,
                FolderPath TEXT NOT NULL COLLATE NOCASE,
                FileName TEXT NOT NULL,
                FileSize INTEGER NOT NULL DEFAULT 0,
                LastModifiedUtcTicks INTEGER NOT NULL DEFAULT 0,
                MediaType INTEGER NOT NULL DEFAULT 0,
                Duration REAL NULL,
                PixelWidth INTEGER NULL,
                PixelHeight INTEGER NULL,
                LastPosition REAL NOT NULL DEFAULT 0,
                LastPlayedUtcTicks INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS IX_MediaEntry_Folder_Name
                ON MediaEntry(FolderPath, FileName COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_MediaEntry_LastPlayed
                ON MediaEntry(LastPlayedUtcTicks DESC);
            """;
        ddlCmd.ExecuteNonQuery();
    }

    private static (
        SqliteCommand Cmd,
        SqliteParameter FilePath,
        SqliteParameter FolderPath,
        SqliteParameter FileName,
        SqliteParameter FileSize,
        SqliteParameter LastModified,
        SqliteParameter MediaType,
        SqliteParameter LastPosition,
        SqliteParameter LastPlayed) BuildSavePositionCommand(SqliteConnection connection)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO MediaEntry (
                FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks,
                MediaType, LastPosition, LastPlayedUtcTicks
            )
            VALUES (
                @filePath, @folderPath, @fileName, @fileSize, @lastModifiedUtcTicks,
                @mediaType, @lastPosition, @lastPlayedUtcTicks
            )
            ON CONFLICT(FilePath) DO UPDATE SET
                LastPosition = excluded.LastPosition,
                LastPlayedUtcTicks = excluded.LastPlayedUtcTicks;
            """;

        var pFilePath = cmd.Parameters.Add("@filePath", SqliteType.Text);
        var pFolderPath = cmd.Parameters.Add("@folderPath", SqliteType.Text);
        var pFileName = cmd.Parameters.Add("@fileName", SqliteType.Text);
        var pFileSize = cmd.Parameters.Add("@fileSize", SqliteType.Integer);
        var pLastModified = cmd.Parameters.Add("@lastModifiedUtcTicks", SqliteType.Integer);
        var pMediaType = cmd.Parameters.Add("@mediaType", SqliteType.Integer);
        var pLastPosition = cmd.Parameters.Add("@lastPosition", SqliteType.Real);
        var pLastPlayed = cmd.Parameters.Add("@lastPlayedUtcTicks", SqliteType.Integer);

        return (cmd, pFilePath, pFolderPath, pFileName, pFileSize, pLastModified, pMediaType, pLastPosition, pLastPlayed);
    }

    private static (
        SqliteCommand Cmd,
        SqliteParameter FilePath,
        SqliteParameter FolderPath,
        SqliteParameter FileName,
        SqliteParameter FileSize,
        SqliteParameter LastModified,
        SqliteParameter MediaType,
        SqliteParameter Duration,
        SqliteParameter Width,
        SqliteParameter Height) BuildUpsertMetadataCommand(SqliteConnection connection)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO MediaEntry (
                FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks, MediaType,
                Duration, PixelWidth, PixelHeight, LastPosition, LastPlayedUtcTicks
            )
            VALUES (
                @filePath, @folderPath, @fileName, @fileSize, @lastModifiedUtcTicks, @mediaType,
                @duration, @pixelWidth, @pixelHeight, 0, 0
            )
            ON CONFLICT(FilePath) DO UPDATE SET
                FolderPath = excluded.FolderPath,
                FileName = excluded.FileName,
                FileSize = excluded.FileSize,
                LastModifiedUtcTicks = excluded.LastModifiedUtcTicks,
                MediaType = excluded.MediaType,
                Duration = CASE
                    WHEN MediaEntry.FileSize = excluded.FileSize
                     AND MediaEntry.LastModifiedUtcTicks = excluded.LastModifiedUtcTicks
                    THEN COALESCE(excluded.Duration, MediaEntry.Duration)
                    ELSE excluded.Duration
                END,
                PixelWidth = CASE
                    WHEN MediaEntry.FileSize = excluded.FileSize
                     AND MediaEntry.LastModifiedUtcTicks = excluded.LastModifiedUtcTicks
                    THEN COALESCE(excluded.PixelWidth, MediaEntry.PixelWidth)
                    ELSE excluded.PixelWidth
                END,
                PixelHeight = CASE
                    WHEN MediaEntry.FileSize = excluded.FileSize
                     AND MediaEntry.LastModifiedUtcTicks = excluded.LastModifiedUtcTicks
                    THEN COALESCE(excluded.PixelHeight, MediaEntry.PixelHeight)
                    ELSE excluded.PixelHeight
                END;
            """;

        var pFilePath = cmd.Parameters.Add("@filePath", SqliteType.Text);
        var pFolderPath = cmd.Parameters.Add("@folderPath", SqliteType.Text);
        var pFileName = cmd.Parameters.Add("@fileName", SqliteType.Text);
        var pFileSize = cmd.Parameters.Add("@fileSize", SqliteType.Integer);
        var pLastModified = cmd.Parameters.Add("@lastModifiedUtcTicks", SqliteType.Integer);
        var pMediaType = cmd.Parameters.Add("@mediaType", SqliteType.Integer);
        var pDuration = cmd.Parameters.Add("@duration", SqliteType.Real);
        var pWidth = cmd.Parameters.Add("@pixelWidth", SqliteType.Integer);
        var pHeight = cmd.Parameters.Add("@pixelHeight", SqliteType.Integer);

        return (cmd, pFilePath, pFolderPath, pFileName, pFileSize, pLastModified, pMediaType, pDuration, pWidth, pHeight);
    }

    private static (SqliteCommand Cmd, SqliteParameter FilePath) BuildSinglePathCommand(
        SqliteConnection connection,
        string sql)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var param = cmd.Parameters.Add("@filePath", SqliteType.Text);
        return (cmd, param);
    }

    private static (SqliteCommand Cmd, SqliteParameter FolderPath, SqliteParameter Limit) BuildGetByFolderCommand(
        SqliteConnection connection)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks, MediaType,
                   Duration, PixelWidth, PixelHeight, LastPosition, LastPlayedUtcTicks
            FROM MediaEntry
            WHERE FolderPath = @folderPath
            ORDER BY FileName COLLATE NOCASE ASC
            LIMIT @limit;
            """;
        var pFolder = cmd.Parameters.Add("@folderPath", SqliteType.Text);
        var pLimit = cmd.Parameters.Add("@limit", SqliteType.Integer);
        return (cmd, pFolder, pLimit);
    }

    private static (SqliteCommand Cmd, SqliteParameter Limit) BuildGetRecentlyPlayedCommand(SqliteConnection connection)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, FolderPath, FileName, FileSize, LastModifiedUtcTicks, MediaType,
                   Duration, PixelWidth, PixelHeight, LastPosition, LastPlayedUtcTicks
            FROM MediaEntry
            WHERE LastPlayedUtcTicks > 0
            ORDER BY LastPlayedUtcTicks DESC
            LIMIT @limit;
            """;
        var pLimit = cmd.Parameters.Add("@limit", SqliteType.Integer);
        return (cmd, pLimit);
    }

    private static async Task<IReadOnlyList<MediaEntryRecord>> ReadAllRecordsAsync(
        SqliteDataReader reader,
        CancellationToken ct)
    {
        var list = new List<MediaEntryRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadRecord(reader));
        }

        return list;
    }

    private static MediaEntryRecord ReadRecord(SqliteDataReader reader) =>
        new(
            FilePath: reader.GetString(0),
            FolderPath: reader.GetString(1),
            FileName: reader.GetString(2),
            FileSize: reader.GetInt64(3),
            LastModifiedUtcTicks: reader.GetInt64(4),
            MediaType: (MediaType)reader.GetInt32(5),
            Duration: reader.IsDBNull(6) ? null : reader.GetDouble(6),
            PixelWidth: reader.IsDBNull(7) ? null : reader.GetInt32(7),
            PixelHeight: reader.IsDBNull(8) ? null : reader.GetInt32(8),
            LastPosition: reader.GetDouble(9),
            LastPlayedUtcTicks: reader.GetInt64(10));

    private static string NormalizeFilePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static string NormalizeFolderPath(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return string.Empty;
        }

        return Path.TrimEndingDirectorySeparator(NormalizeFilePath(folderPath));
    }

    private static (long FileSize, long LastModifiedUtcTicks) TryReadFileFingerprint(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
            {
                return (info.Length, info.LastWriteTimeUtc.Ticks);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Synthetic or currently inaccessible paths use zeroed fingerprint until probed.
        }

        return (0L, 0L);
    }
}
