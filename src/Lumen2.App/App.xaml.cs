using System.Windows;
using System.Windows.Threading;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Playback;
using Lumen2.Services;
using Lumen2.Translation;
using Microsoft.Extensions.DependencyInjection;

namespace Lumen2.App;

/// <summary>Application composition root wiring DI services, single-instance IPC, and startup instrumentation.</summary>
public partial class App : Application
{
    private const string BenchmarkExitFlag = "--benchmark-startup-exit";
    private const string RegisterAssociationsFlag = "--register-associations";

    private ServiceProvider? _serviceProvider;
    private SingleInstanceCoordinator? _singleInstance;

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, RegisterAssociationsFlag, StringComparison.OrdinalIgnoreCase)))
        {
            var registered = FileAssociationHelper.RegisterAll();
            if (registered)
            {
                FileAssociationHelper.RegisterApplicationEntry();
            }

            Shutdown(registered ? 0 : 1);
            return;
        }

        var isBenchmarkExit = e.Args.Any(a => string.Equals(a, BenchmarkExitFlag, StringComparison.OrdinalIgnoreCase));
        var openArgs = e.Args
            .Where(a => !string.Equals(a, BenchmarkExitFlag, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(a, RegisterAssociationsFlag, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (!isBenchmarkExit)
        {
            _singleInstance = new SingleInstanceCoordinator();
            if (!_singleInstance.IsPrimaryInstance)
            {
                SingleInstanceCoordinator.TrySendArgumentsToPrimary(openArgs);
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown(0);
                return;
            }

            _singleInstance.StartListening();
        }

        _serviceProvider = BuildServiceProvider();
        var perfLog = _serviceProvider.GetRequiredService<PerformanceLogService>();
        var mainVm = _serviceProvider.GetRequiredService<MainViewModel>();
        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();

        MainWindow = mainWindow;
        mainWindow.Show();
        perfLog.Mark("startup", "main_window_shown");

        if (_singleInstance is not null)
        {
            _singleInstance.ArgumentsReceived += incomingArgs =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (mainWindow.WindowState == WindowState.Minimized)
                    {
                        mainWindow.WindowState = WindowState.Normal;
                    }

                    mainWindow.Activate();
                    _ = mainVm.OpenPathsAsync(incomingArgs, autoplayFirst: true);
                });
            };
        }

        if (isBenchmarkExit)
        {
            mainWindow.ContentRendered += (_, _) =>
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var managedMb = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / 1_048_576.0, 2);
                    var workingSetMb = Math.Round(Environment.WorkingSet / 1_048_576.0, 2);
                    perfLog.LogEvent(
                        "info",
                        "benchmark",
                        "startup_idle_complete",
                        context: new Dictionary<string, object?>
                        {
                            ["managed_mb"] = managedMb,
                            ["working_set_mb"] = workingSetMb
                        });
                    Shutdown(0);
                });
            };
            return;
        }

        if (openArgs.Length > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                _ = mainVm.OpenPathsAsync(openArgs, autoplayFirst: true));
        }

        if (!isBenchmarkExit)
        {
            var thumbnailService = _serviceProvider.GetRequiredService<Lumen2.Services.ThumbnailService>();
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    thumbnailService.CleanupCache();
                }
                catch
                {
                    // Cache pruning failure is non-fatal.
                }
            });

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (FileAssociationHelper.RegisterAll())
                {
                    FileAssociationHelper.RegisterApplicationEntry();
                }
            });
        }
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        if (_serviceProvider is not null)
        {
            try
            {
                _serviceProvider.GetService<MainViewModel>()?.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _singleInstance?.Dispose();
        _singleInstance = null;

        _serviceProvider?.Dispose();
        _serviceProvider = null;

        base.OnExit(e);
    }

    private static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        services.AddSingleton(_ => new PerformanceLogService());
        services.AddSingleton(_ => new ConfigService());
        services.AddSingleton(_ => new MediaLibraryStore());
        services.AddSingleton<FileOperationService>();
        services.AddSingleton<IPlaylistIoService, PlaylistIoService>();
        services.AddSingleton<MediaScannerService>();
        services.AddSingleton(sp => new MediaProbeService(
            sp.GetRequiredService<MediaLibraryStore>(),
            documentProber: PdfDocumentHelper.TryProbePdfAsync));
        services.AddSingleton<ThumbnailService>();
        services.AddSingleton<FolderWatcherService>();
        services.AddSingleton<GpuService>();
        services.AddSingleton<ImageCacheService>();

        services.AddSingleton(_ => new WhisperModelManager());
        services.AddSingleton<IAudioExtractor>(_ => new FfmpegAudioExtractor());
        services.AddSingleton(_ => new OcrModelManager());
        services.AddSingleton<IVideoSubtitleFrameExtractor>(_ => new FfmpegSubtitleFrameExtractor());

        services.AddSingleton<MpvPlayer>();
        services.AddSingleton<IMediaPlaybackEngine, MpvPlaybackEngine>();
        services.AddSingleton<ISubtitleOverlayTarget, MpvSubtitleOverlayTarget>();
        services.AddSingleton<WhisperLiveTranslationSessionFactory>();
        services.AddSingleton<ILiveTranslationSessionFactory>(sp => sp.GetRequiredService<WhisperLiveTranslationSessionFactory>());

        services.AddSingleton<FolderTreeViewModel>();
        services.AddSingleton<PlaylistViewModel>();
        services.AddSingleton<PlaybackViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }
}
