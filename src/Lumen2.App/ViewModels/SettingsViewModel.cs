using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;
using Microsoft.Win32;

namespace Lumen2.App.ViewModels;

/// <summary>Represents one Numpad quick-move favorite folder slot (1 through 9).</summary>
public sealed class FavoriteSlotViewModel : ViewModelBase
{
    private string _folderPath;
    private readonly Action<int, string> _onPathChanged;

    /// <summary>Creates a favorite slot ViewModel for 1-based <paramref name="slotNumber"/>.</summary>
    public FavoriteSlotViewModel(int slotNumber, string? folderPath, Action<int, string> onPathChanged)
    {
        if (slotNumber is < 1 or > AppConfig.FavoriteSlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slotNumber));
        }

        ArgumentNullException.ThrowIfNull(onPathChanged);
        SlotNumber = slotNumber;
        _folderPath = folderPath ?? string.Empty;
        _onPathChanged = onPathChanged;
    }

    /// <summary>1-based hotkey slot number (1..9).</summary>
    public int SlotNumber { get; }

    /// <summary>Display label rendered in Settings ("Numpad 1:" .. "Numpad 9:").</summary>
    public string DisplayLabel => string.Create(CultureInfo.InvariantCulture, $"Numpad {SlotNumber}:");

    /// <summary>Target folder path assigned to this slot.</summary>
    public string FolderPath
    {
        get => _folderPath;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetField(ref _folderPath, normalized))
            {
                _onPathChanged(SlotNumber, normalized);
            }
        }
    }
}

/// <summary>Display item for a Whisper translation model in Settings.</summary>
public sealed class TranslationModelItemViewModel : ViewModelBase
{
    private bool _isInstalled;

    /// <summary>Initializes a model catalog entry.</summary>
    public TranslationModelItemViewModel(TranslationModelStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        FileName = status.Option.FileName;
        DisplayName = status.Option.DisplayName;
        SizeMegabytes = Math.Round(status.Option.ApproximateSizeBytes / 1_048_576.0, 0);
        _isInstalled = status.IsInstalled;
    }

    /// <summary>GGML model file name.</summary>
    public string FileName { get; }

    /// <summary>Human-readable model description.</summary>
    public string DisplayName { get; }

    /// <summary>Approximate download size in megabytes.</summary>
    public double SizeMegabytes { get; }

    /// <summary>True when model binary exists on disk.</summary>
    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (SetField(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(StatusBadge));
            }
        }
    }

    /// <summary>Status badge shown beside model title.</summary>
    public string StatusBadge => IsInstalled
        ? string.Create(CultureInfo.InvariantCulture, $"Installed ({SizeMegabytes:0} MB)")
        : string.Create(CultureInfo.InvariantCulture, $"Not installed (~{SizeMegabytes:0} MB)");
}

/// <summary>Settings dialog ViewModel bound directly to the shared <see cref="ConfigService"/> singleton.</summary>
public sealed class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly ConfigService _configService;
    private readonly WhisperModelManager _modelManager;
    private readonly Func<string?, string?> _folderPicker;
    private readonly Action<Action>? _uiDispatch;
    private readonly Func<AssociationStatusSummary> _getAssociationStatus;
    private readonly Func<AssociationStatusSummary> _registerDefaultApps;
    private CancellationTokenSource? _downloadCts;
    private bool _isUpdatingFromConfig;
    private bool _disposed;

    private int _seekSeconds;
    private int _volumeStep;
    private bool _confirmBeforeMove;
    private int _thumbnailCacheMaxMb;
    private string _selectedGpuAdapter = "Auto";
    private PerformanceProfile _selectedProfile = PerformanceProfile.Balanced;
    private string _selectedTranslationModel = "ggml-medium-q5_0.bin";
    private bool _translationUseVulkan = true;
    private int _subFontSize;
    private int _translationLookaheadSeconds = 20;
    private bool _isDownloading;
    private double _downloadProgress;
    private string _downloadStatusText = string.Empty;
    private bool _isVadInstalled;
    private string _defaultAppStatusText = string.Empty;

    /// <summary>Tracks the most recent asynchronous model download operation for deterministic UI testing.</summary>
    internal Task? ActiveDownloadTask { get; private set; }

    /// <summary>Creates a settings ViewModel wired to shared configuration and Whisper model management.</summary>
    public SettingsViewModel(
        ConfigService configService,
        WhisperModelManager modelManager,
        GpuService? gpuService = null,
        Func<string?, string?>? folderPicker = null,
        Action<Action>? uiDispatch = null,
        Func<AssociationStatusSummary>? getAssociationStatus = null,
        Func<AssociationStatusSummary>? registerDefaultApps = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(modelManager);

        _configService = configService;
        _modelManager = modelManager;
        _folderPicker = folderPicker ?? DefaultPickFolder;
        _uiDispatch = uiDispatch;
        _getAssociationStatus = getAssociationStatus ?? FileAssociationHelper.GetAssociationStatus;
        _registerDefaultApps = registerDefaultApps ?? (() => FileAssociationHelper.RegisterAndOpenDefaultApps());

        GpuAdapters.Add("Auto");
        if (gpuService is not null)
        {
            foreach (var adapter in gpuService.EnumerateAdapters())
            {
                if (!string.IsNullOrWhiteSpace(adapter.Name) &&
                    !GpuAdapters.Contains(adapter.Name, StringComparer.OrdinalIgnoreCase))
                {
                    GpuAdapters.Add(adapter.Name);
                }
            }
        }

        var snapshot = _configService.GetSnapshot();
        for (var i = 0; i < AppConfig.FavoriteSlotCount; i++)
        {
            var initial = snapshot.FavoriteFolders is not null && i < snapshot.FavoriteFolders.Length
                ? snapshot.FavoriteFolders[i]
                : string.Empty;
            FavoriteSlots.Add(new FavoriteSlotViewModel(i + 1, initial, OnFavoriteSlotPathChanged));
        }

        BrowseFavoriteFolderCommand = new RelayCommand(ExecuteBrowseFavoriteFolder);
        ClearFavoriteFolderCommand = new RelayCommand(ExecuteClearFavoriteFolder);
        DownloadModelCommand = new RelayCommand(ExecuteDownloadModel, () => !IsDownloading);
        CancelDownloadCommand = new RelayCommand(ExecuteCancelDownload, () => IsDownloading);
        SetDefaultMediaAppCommand = new RelayCommand(ExecuteSetDefaultMediaApp);
        SaveCommand = new RelayCommand(() =>
        {
            PersistAll();
            CloseRequested?.Invoke();
        });

        _configService.ConfigChanged += OnExternalConfigChanged;
        ApplySnapshot(snapshot);
        RefreshModelStatuses();
        RefreshDefaultAppStatus();
    }

    /// <summary>Raised when the Settings window should close cleanly.</summary>
    public event Action? CloseRequested;

    /// <summary>Nine Numpad quick-move favorite slots ("Numpad 1:" .. "Numpad 9:").</summary>
    public ObservableCollection<FavoriteSlotViewModel> FavoriteSlots { get; } = [];

    /// <summary>Available GPU adapter names ("Auto" plus detected adapters).</summary>
    public ObservableCollection<string> GpuAdapters { get; } = [];

    /// <summary>Available performance profiles.</summary>
    public IReadOnlyList<PerformanceProfile> PerformanceProfiles { get; } = Enum.GetValues<PerformanceProfile>();

    /// <summary>Whisper translation model catalog with installed status.</summary>
    public ObservableCollection<TranslationModelItemViewModel> TranslationModels { get; } = [];

    /// <summary>Opens a folder picker for the specified 1-based favorite slot (boxed int or string).</summary>
    public ICommand BrowseFavoriteFolderCommand { get; }

    /// <summary>Clears the specified 1-based favorite slot (boxed int or string).</summary>
    public ICommand ClearFavoriteFolderCommand { get; }

    /// <summary>Downloads the selected Whisper model and Silero VAD weights if absent.</summary>
    public ICommand DownloadModelCommand { get; }

    /// <summary>Cancels an in-flight model download.</summary>
    public ICommand CancelDownloadCommand { get; }

    /// <summary>Registers Lumen2 file associations and opens Windows Default Apps settings when needed.</summary>
    public ICommand SetDefaultMediaAppCommand { get; }

    /// <summary>Saves settings and requests dialog closure.</summary>
    public ICommand SaveCommand { get; }

    /// <summary>Human-readable summary of HKCU file association coverage.</summary>
    public string DefaultAppStatusText
    {
        get => _defaultAppStatusText;
        private set => SetField(ref _defaultAppStatusText, value);
    }

    /// <summary>Seek interval in seconds.</summary>
    public int SeekSeconds
    {
        get => _seekSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 120);
            if (SetField(ref _seekSeconds, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SeekSeconds = clamped);
            }
        }
    }

    /// <summary>Volume increment percentage step.</summary>
    public int VolumeStep
    {
        get => _volumeStep;
        set
        {
            var clamped = Math.Clamp(value, 1, 25);
            if (SetField(ref _volumeStep, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.VolumeStep = clamped);
            }
        }
    }

    /// <summary>Confirm before moving files via Numpad favorites.</summary>
    public bool ConfirmBeforeMove
    {
        get => _confirmBeforeMove;
        set
        {
            if (SetField(ref _confirmBeforeMove, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.ConfirmBeforeMove = value);
            }
        }
    }

    /// <summary>Disk thumbnail cache budget in MB.</summary>
    public int ThumbnailCacheMaxMb
    {
        get => _thumbnailCacheMaxMb;
        set
        {
            var clamped = Math.Clamp(value, 50, 10240);
            if (SetField(ref _thumbnailCacheMaxMb, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.ThumbnailCacheMaxMB = clamped);
            }
        }
    }

    /// <summary>Selected GPU adapter or "Auto".</summary>
    public string SelectedGpuAdapter
    {
        get => _selectedGpuAdapter;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "Auto" : value;
            if (SetField(ref _selectedGpuAdapter, normalized) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.GpuAdapter = normalized);
            }
        }
    }

    /// <summary>Selected playback performance profile.</summary>
    public PerformanceProfile SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetField(ref _selectedProfile, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.PlaybackProfile = value);
            }
        }
    }

    /// <summary>Selected Whisper GGML model filename for ZH-to-EN translation.</summary>
    public string SelectedTranslationModel
    {
        get => _selectedTranslationModel;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (SetField(ref _selectedTranslationModel, value))
            {
                OnPropertyChanged(nameof(SelectedModelOption));
                if (!_isUpdatingFromConfig)
                {
                    _configService.Update(cfg => cfg.TranslationModel = value);
                }
            }
        }
    }

    /// <summary>Currently selected model option matching <see cref="SelectedTranslationModel"/>.</summary>
    public TranslationModelItemViewModel? SelectedModelOption
    {
        get => TranslationModels.FirstOrDefault(m =>
                   string.Equals(m.FileName, _selectedTranslationModel, StringComparison.OrdinalIgnoreCase))
               ?? TranslationModels.FirstOrDefault();
        set
        {
            if (value is not null)
            {
                SelectedTranslationModel = value.FileName;
            }
        }
    }

    /// <summary>Enables Vulkan GPU acceleration for Whisper translation inference.</summary>
    public bool TranslationUseVulkan
    {
        get => _translationUseVulkan;
        set
        {
            if (SetField(ref _translationUseVulkan, value) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationUseVulkan = value);
            }
        }
    }

    /// <summary>Subtitle / live-translation font size (0 uses default scaled size).</summary>
    public int SubFontSize
    {
        get => _subFontSize;
        set
        {
            var clamped = Math.Clamp(value, 0, 96);
            if (SetField(ref _subFontSize, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.SubFontSize = clamped);
            }
        }
    }

    /// <summary>Lookahead audio buffer horizon (seconds) for live translation.</summary>
    public int TranslationLookaheadSeconds
    {
        get => _translationLookaheadSeconds;
        set
        {
            var clamped = Math.Clamp(value, 5, 60);
            if (SetField(ref _translationLookaheadSeconds, clamped) && !_isUpdatingFromConfig)
            {
                _configService.Update(cfg => cfg.TranslationLookaheadSeconds = clamped);
            }
        }
    }

    /// <summary>True while downloading a Whisper or Silero VAD model.</summary>
    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (SetField(ref _isDownloading, value))
            {
                (DownloadModelCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (CancelDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Download completion percentage (0..100).</summary>
    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetField(ref _downloadProgress, value);
    }

    /// <summary>Human-readable status for active or finished downloads.</summary>
    public string DownloadStatusText
    {
        get => _downloadStatusText;
        private set => SetField(ref _downloadStatusText, value);
    }

    /// <summary>True when Silero VAD weights are present in the model directory.</summary>
    public bool IsVadInstalled
    {
        get => _isVadInstalled;
        private set
        {
            if (SetField(ref _isVadInstalled, value))
            {
                OnPropertyChanged(nameof(VadStatusText));
            }
        }
    }

    /// <summary>Silero VAD availability label.</summary>
    public string VadStatusText => IsVadInstalled ? "Silero VAD: Installed" : "Silero VAD: Missing (auto-downloaded)";

    /// <summary>Refreshes installed/missing badges from <see cref="WhisperModelManager"/>.</summary>
    public void RefreshModelStatuses()
    {
        var statuses = _modelManager.GetModelStatuses();
        TranslationModels.Clear();
        foreach (var status in statuses)
        {
            TranslationModels.Add(new TranslationModelItemViewModel(status));
        }

        IsVadInstalled = _modelManager.IsVadModelInstalled();
        OnPropertyChanged(nameof(SelectedModelOption));
    }

    internal static int ParseSlotNumber(object? parameter)
    {
        if (parameter is null)
        {
            return -1;
        }

        try
        {
            var slot = Convert.ToInt32(parameter, CultureInfo.InvariantCulture);
            return slot is >= 1 and <= AppConfig.FavoriteSlotCount ? slot : -1;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return -1;
        }
    }

    private void ExecuteBrowseFavoriteFolder(object? parameter)
    {
        var slotNumber = ParseSlotNumber(parameter);
        if (slotNumber < 1)
        {
            return;
        }

        var slot = FavoriteSlots[slotNumber - 1];
        var chosen = _folderPicker(string.IsNullOrWhiteSpace(slot.FolderPath) ? null : slot.FolderPath);
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            slot.FolderPath = chosen;
        }
    }

    private void ExecuteClearFavoriteFolder(object? parameter)
    {
        var slotNumber = ParseSlotNumber(parameter);
        if (slotNumber >= 1)
        {
            FavoriteSlots[slotNumber - 1].FolderPath = string.Empty;
        }
    }

    private void OnFavoriteSlotPathChanged(int slotNumber, string path)
    {
        if (_isUpdatingFromConfig)
        {
            return;
        }

        _configService.Update(cfg =>
        {
            cfg.FavoriteFolders ??= new string?[AppConfig.FavoriteSlotCount];
            if (slotNumber >= 1 && slotNumber <= cfg.FavoriteFolders.Length)
            {
                cfg.FavoriteFolders[slotNumber - 1] = string.IsNullOrWhiteSpace(path) ? null : path;
            }
        });
    }

    private void ExecuteDownloadModel() => ActiveDownloadTask = DownloadSelectedModelAsync();

    internal async Task DownloadSelectedModelAsync()
    {
        if (IsDownloading)
        {
            return;
        }

        var targetModel = SelectedTranslationModel;
        if (string.IsNullOrWhiteSpace(targetModel))
        {
            return;
        }

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        IsDownloading = true;
        DownloadProgress = 0;
        DownloadStatusText = $"Downloading {targetModel}...";

        try
        {
            var progress = new InlineProgress(pct =>
                UiDispatcher.Post(_uiDispatch, () => DownloadProgress = Math.Clamp(pct * 100.0, 0, 100)));
            await _modelManager.DownloadModelAsync(targetModel, progress, ct).ConfigureAwait(true);

            if (!_modelManager.IsVadModelInstalled())
            {
                DownloadStatusText = "Downloading Silero VAD v6.2.0...";
                DownloadProgress = 0;
                await _modelManager.DownloadVadModelAsync(progress, ct).ConfigureAwait(true);
            }

            DownloadProgress = 100;
            DownloadStatusText = $"Ready: {targetModel}";
            RefreshModelStatuses();
        }
        catch (OperationCanceledException)
        {
            DownloadStatusText = "Download cancelled.";
        }
        catch (Exception ex)
        {
            DownloadStatusText = $"Download failed: {ex.Message}";
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private sealed class InlineProgress(Action<double> handler) : IProgress<double>
    {
        public void Report(double value) => handler(value);
    }

    private void ExecuteSetDefaultMediaApp()
    {
        try
        {
            var status = _registerDefaultApps();
            ApplyDefaultAppStatus(status);
        }
        catch (Exception ex)
        {
            DefaultAppStatusText = $"Could not update file associations: {ex.Message}";
        }
    }

    private void RefreshDefaultAppStatus()
    {
        try
        {
            ApplyDefaultAppStatus(_getAssociationStatus());
        }
        catch (Exception)
        {
            DefaultAppStatusText = "Windows default association status unavailable.";
        }
    }

    private void ApplyDefaultAppStatus(AssociationStatusSummary status)
    {
        DefaultAppStatusText = status.OverriddenByUserChoiceCount > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{status.DefaultCount}/{status.TotalCount} extensions active in Lumen2 ({status.OverriddenByUserChoiceCount} managed by Windows UserChoice — click \"Set default\" for Lumen2 Media Player in Windows Settings).")
            : status.DefaultCount >= status.TotalCount
                ? string.Create(CultureInfo.InvariantCulture, $"Lumen2 is registered as default for all {status.TotalCount} supported media formats.")
                : string.Create(CultureInfo.InvariantCulture, $"{status.DefaultCount}/{status.TotalCount} supported media formats defaulted to Lumen2.");
    }

    private void ExecuteCancelDownload() => _downloadCts?.Cancel();

    private void PersistAll()
    {
        _configService.Update(cfg =>
        {
            cfg.SeekSeconds = SeekSeconds;
            cfg.VolumeStep = VolumeStep;
            cfg.ConfirmBeforeMove = ConfirmBeforeMove;
            cfg.ThumbnailCacheMaxMB = ThumbnailCacheMaxMb;
            cfg.GpuAdapter = SelectedGpuAdapter;
            cfg.PlaybackProfile = SelectedProfile;
            cfg.TranslationModel = SelectedTranslationModel;
            cfg.TranslationUseVulkan = TranslationUseVulkan;
            cfg.SubFontSize = SubFontSize;
            cfg.TranslationLookaheadSeconds = TranslationLookaheadSeconds;
            cfg.FavoriteFolders ??= new string?[AppConfig.FavoriteSlotCount];
            for (var i = 0; i < AppConfig.FavoriteSlotCount && i < FavoriteSlots.Count; i++)
            {
                var path = FavoriteSlots[i].FolderPath;
                cfg.FavoriteFolders[i] = string.IsNullOrWhiteSpace(path) ? null : path;
            }
        });
    }

    private void OnExternalConfigChanged(object? sender, AppConfig snapshot) => ApplySnapshot(snapshot);

    private void ApplySnapshot(AppConfig snapshot)
    {
        _isUpdatingFromConfig = true;
        try
        {
            SeekSeconds = snapshot.SeekSeconds;
            VolumeStep = snapshot.VolumeStep;
            ConfirmBeforeMove = snapshot.ConfirmBeforeMove;
            ThumbnailCacheMaxMb = snapshot.ThumbnailCacheMaxMB;
            SelectedGpuAdapter = string.IsNullOrWhiteSpace(snapshot.GpuAdapter) ? "Auto" : snapshot.GpuAdapter;
            SelectedProfile = snapshot.PlaybackProfile;
            SelectedTranslationModel = string.IsNullOrWhiteSpace(snapshot.TranslationModel)
                ? "ggml-medium-q5_0.bin"
                : snapshot.TranslationModel;
            TranslationUseVulkan = snapshot.TranslationUseVulkan;
            SubFontSize = snapshot.SubFontSize;
            TranslationLookaheadSeconds = snapshot.TranslationLookaheadSeconds;

            for (var i = 0; i < AppConfig.FavoriteSlotCount && i < FavoriteSlots.Count; i++)
            {
                var path = snapshot.FavoriteFolders is not null && i < snapshot.FavoriteFolders.Length
                    ? snapshot.FavoriteFolders[i] ?? string.Empty
                    : string.Empty;
                FavoriteSlots[i].FolderPath = path;
            }
        }
        finally
        {
            _isUpdatingFromConfig = false;
        }
    }

    private static string? DefaultPickFolder(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Favorite Target Folder",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _configService.ConfigChanged -= OnExternalConfigChanged;
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
    }
}
