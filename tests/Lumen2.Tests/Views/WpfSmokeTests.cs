using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Media;
using FluentAssertions;
using Lumen2.App;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.App.Views;
using SkiaSharp;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;
using Lumen2.Translation;

namespace Lumen2.Tests.Views;

public sealed class WpfSmokeTests
{
    [Fact]
    public void PureWpfViews_InstantiateCleanlyWithDarkThemeResources()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var config = new ConfigService(Path.Combine(scope.RootDir, "config.json"));
            var modelsDir = scope.CreateSubDir("models");
            var modelManager = new WhisperModelManager(modelsDir);
            var gpuService = new GpuService();
            var thumbSvc = new ThumbnailService(50, scope.CreateSubDir("cache"));
            var imageCache = new ImageCacheService(thumbSvc);
            using var probe = new MediaProbeService();
            using var settingsVm = new SettingsViewModel(config, modelManager, gpuService);

            var folderTreeView = new FolderTreeView { DataContext = new FolderTreeViewModel() };
            var thumbGrid = new ThumbnailGridView();
            thumbGrid.SetImageCache(imageCache);
            thumbGrid.SetItems([new PlaylistItem(scope.CreateDummyFile("a.mp4", 64), 64)]);

            var photoViewer = new PhotoViewer();
            photoViewer.RotateClockwise();
            photoViewer.RotationDegrees.Should().Be(90);

            var settingsWindow = new SettingsWindow(settingsVm);
            settingsWindow.Background.Should().BeOfType<SolidColorBrush>()
                .Which.Color.Should().Be(Color.FromRgb(0x1E, 0x1E, 0x24));

            var openUrl = new OpenUrlWindow();
            var mediaInfo = new MediaInfoWindow(new MediaInfoViewModel(
                new PlaylistItem(scope.CreateDummyFile("sample.mkv", 1024), 1024),
                probe));

            folderTreeView.Should().NotBeNull();
            thumbGrid.Should().NotBeNull();
            openUrl.Should().NotBeNull();
            mediaInfo.Should().NotBeNull();

            settingsWindow.Close();
            openUrl.Close();
            mediaInfo.Close();
            imageCache.Dispose();
            thumbSvc.Dispose();
            gpuService.Dispose();
        });
    }

    [Fact]
    public void SettingsAndSubDubStudioWindows_InstantiateAndLayoutCleanlyOnSta()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (mainVm, _, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
            using var settingsVm = new SettingsViewModel(
                mainVm.ConfigService,
                modelManager,
                pipelineStatusProvider: () => mainVm.PipelineStatus,
                openStudioAction: () => { });
            var settingsWindow = new SettingsWindow(settingsVm);
            var studioVm = new SubDubStudioViewModel(mainVm.ConfigService, mainVm, modelManager);
            var studioWindow = new SubDubStudioWindow(studioVm);

            settingsWindow.Measure(new Size(760, 760));
            settingsWindow.Arrange(new Rect(0, 0, 760, 760));
            settingsWindow.UpdateLayout();
            studioWindow.Measure(new Size(1120, 760));
            studioWindow.Arrange(new Rect(0, 0, 1120, 760));
            studioWindow.UpdateLayout();

            settingsWindow.Content.Should().NotBeNull();
            studioWindow.Content.Should().NotBeNull();
            settingsWindow.Close();
            studioWindow.Close();
            mainVm.Dispose();
            store.Dispose();
        });
    }

    [Fact]
    public void MainWindow_InstantiatesCleanlyOnStaThreadWithoutCrashing()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (mainVm, _, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            var thumbSvc = new ThumbnailService(50, scope.CreateSubDir("cache"));
            var imageCache = new ImageCacheService(thumbSvc);
            var modelManager = new WhisperModelManager(scope.CreateSubDir("models"));
            using var gpuService = new GpuService();
            using var probeService = new MediaProbeService(store);

            var window = new MainWindow(mainVm, imageCache, modelManager, gpuService, probeService);
            window.Title.Should().Be("Lumen2");
            window.Background.Should().BeOfType<SolidColorBrush>()
                .Which.Color.Should().Be(Color.FromRgb(0x14, 0x14, 0x18));

            // Fullscreen must enter borderless monitor bounds, collapse drawer columns, and restore prior state.
            var monBounds = Lumen2.App.Input.WindowInteropHandler.GetMonitorBounds(window);
            var workBounds = Lumen2.App.Input.WindowInteropHandler.GetMonitorWorkArea(window);
            monBounds.Width.Should().BeGreaterThanOrEqualTo(workBounds.Width);
            monBounds.Height.Should().BeGreaterThanOrEqualTo(workBounds.Height);

            window.WindowState = System.Windows.WindowState.Maximized;
            mainVm.IsFullscreen = true;
            window.WindowStyle.Should().Be(System.Windows.WindowStyle.None);
            window.ResizeMode.Should().Be(System.Windows.ResizeMode.NoResize);
            window.WindowState.Should().Be(System.Windows.WindowState.Normal);
            window.Width.Should().Be(monBounds.Width);
            window.Height.Should().Be(monBounds.Height);
            window.SidebarColumn.Width.Value.Should().Be(0);
            window.PlaylistColumn.Width.Value.Should().Be(0);

            mainVm.IsFullscreen = false;
            window.WindowStyle.Should().Be(System.Windows.WindowStyle.SingleBorderWindow);
            window.ResizeMode.Should().Be(System.Windows.ResizeMode.CanResize);
            window.WindowState.Should().Be(System.Windows.WindowState.Maximized);
            window.SidebarColumn.Width.Value.Should().BeGreaterThanOrEqualTo(100);
            window.PlaylistColumn.Width.Value.Should().BeGreaterThanOrEqualTo(140);

            window.Close();
            store.Dispose();
            imageCache.Dispose();
            thumbSvc.Dispose();
        });
    }

    [Fact]
    public void PhotoViewer_ZoomAndFitCalculations_RespectBoundsAndAspectRatio()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            var viewer = new PhotoViewer();
            viewer.ZoomIn();
            viewer.CurrentZoom.Should().BeGreaterThan(1.0);
            viewer.ResetZoom();
            viewer.CurrentZoom.Should().Be(1.0);
            viewer.ZoomOut();
            viewer.CurrentZoom.Should().BeLessThan(1.0);

            viewer.RotateClockwise();
            viewer.RotateClockwise();
            viewer.RotateClockwise();
            viewer.RotateClockwise();
            viewer.RotationDegrees.Should().Be(0);
        });

        PhotoViewer.CalculateFitScale(1920, 1080, 960, 540).Should().BeApproximately(0.5, 0.001);
        PhotoViewer.CalculateFitScale(10000, 10000, 300, 300).Should().BeApproximately(0.03, 0.001);
        PhotoViewer.CalculateFitScale(400, 300, 1200, 900).Should().Be(1.0);
        PhotoViewer.ClampZoom(50.0).Should().Be(PhotoViewer.MaxZoom);
        PhotoViewer.ClampZoom(0.001).Should().Be(PhotoViewer.MinZoom);
    }

    [Fact]
    public void PhotoViewer_OversizedPortraitPhoto_DefaultsToCenteredFullPhotoFitAcrossResizesAndFilmstrip()
    {
        using var scope = new TempTestScope();
        var portraitPath = Path.Combine(scope.RootDir, "portrait_large.png");
        var siblingPath = Path.Combine(scope.RootDir, "sibling.png");

        using (var bmp = new SKBitmap(3000, 4000))
        {
            bmp.Erase(SKColors.DarkSlateBlue);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(portraitPath, encoded.ToArray());
        }

        using (var bmp2 = new SKBitmap(200, 200))
        {
            bmp2.Erase(SKColors.SeaGreen);
            using var img = SKImage.FromBitmap(bmp2);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(siblingPath, encoded.ToArray());
        }

        TestFixtureFactory.RunOnSta(() =>
        {
            var viewer = new PhotoViewer();
            viewer.Measure(new Size(1280, 720));
            viewer.Arrange(new Rect(0, 0, 1280, 720));
            viewer.UpdateLayout();

            viewer.SetImageStrip([portraitPath], portraitPath);
            viewer.LoadImage(portraitPath);
            viewer.UpdateLayout();

            var mainImage = viewer.FindName("MainImage") as System.Windows.Controls.Image;
            var viewport = viewer.FindName("ViewerViewport") as FrameworkElement;
            mainImage.Should().NotBeNull();
            viewport.Should().NotBeNull();
            mainImage!.RenderTransformOrigin.Should().Be(new Point(0.5, 0.5));

            static void AssertFitsCentered(System.Windows.Controls.Image img, FrameworkElement stage, double expectedAspect)
            {
                var transformed = img.TransformToAncestor(stage)
                    .TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));

                transformed.Left.Should().BeGreaterThanOrEqualTo(0);
                transformed.Top.Should().BeGreaterThanOrEqualTo(0);
                transformed.Right.Should().BeLessThanOrEqualTo(stage.ActualWidth + 0.5);
                transformed.Bottom.Should().BeLessThanOrEqualTo(stage.ActualHeight + 0.5);

                double actualAspect = transformed.Width / transformed.Height;
                actualAspect.Should().BeApproximately(expectedAspect, 0.02);

                double centerX = (transformed.Left + transformed.Right) * 0.5;
                double centerY = (transformed.Top + transformed.Bottom) * 0.5;
                centerX.Should().BeApproximately(stage.ActualWidth * 0.5, 1.5);
                centerY.Should().BeApproximately(stage.ActualHeight * 0.5, 1.5);
            }

            AssertFitsCentered(mainImage, viewport!, 3000.0 / 4000.0);
            double initialZoom = viewer.CurrentZoom;
            initialZoom.Should().BeLessThan(0.25);

            // Simulate window maximize/resize + multi-photo filmstrip becoming visible: photo re-fits centered cleanly.
            viewer.SetImageStrip([portraitPath, siblingPath], portraitPath);
            viewer.Measure(new Size(1920, 1080));
            viewer.Arrange(new Rect(0, 0, 1920, 1080));
            viewer.UpdateLayout();

            viewer.CurrentZoom.Should().BeGreaterThan(initialZoom);
            AssertFitsCentered(mainImage, viewport!, 3000.0 / 4000.0);
        });
    }

    [Fact]
    public void ImageHelper_LoadBitmap_CapsExceptionallyLargeImagesAtMaxEdgePreservingAspect()
    {
        using var scope = new TempTestScope();
        var hugeWidePath = Path.Combine(scope.RootDir, "huge_wide.png");
        var hugeTallPath = Path.Combine(scope.RootDir, "huge_tall.png");

        using (var bmp = new SKBitmap(9600, 4800))
        {
            bmp.Erase(SKColors.IndianRed);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(hugeWidePath, encoded.ToArray());
        }

        using (var bmp = new SKBitmap(4800, 9600))
        {
            bmp.Erase(SKColors.Teal);
            using var img = SKImage.FromBitmap(bmp);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(hugeTallPath, encoded.ToArray());
        }

        var loadedWide = ImageHelper.LoadBitmap(hugeWidePath, maxEdgePixels: 4096);
        loadedWide.Should().NotBeNull();
        loadedWide!.PixelWidth.Should().Be(4096);
        loadedWide.PixelHeight.Should().Be(2048);
        loadedWide.IsFrozen.Should().BeTrue();

        var loadedTall = ImageHelper.LoadBitmap(hugeTallPath, maxEdgePixels: 4096);
        loadedTall.Should().NotBeNull();
        loadedTall!.PixelWidth.Should().Be(2048);
        loadedTall.PixelHeight.Should().Be(4096);
        loadedTall.IsFrozen.Should().BeTrue();
    }

    [Fact]
    public async Task FolderTreeItem_ComputeStatsAsync_CountsMediaFilesSafely()
    {
        using var scope = new TempTestScope();
        scope.CreateDummyFile("video1.mp4", 32);
        scope.CreateDummyFile(Path.Combine("Sub", "img1.png"), 32);
        scope.CreateDummyFile(Path.Combine("Sub", "readme.txt"), 32);

        var item = new FolderTreeItem(scope.RootDir);
        await item.ComputeStatsAsync();

        item.StatsText.Should().Be("(2)");
    }

    [Fact]
    public async Task FolderTreeItem_ComputeStatsAsync_HandlesInaccessibleSubdirectorySafely()
    {
        using var scope = new TempTestScope();
        scope.CreateDummyFile("top.mp4", 32);
        scope.CreateDummyFile(Path.Combine("ReadableSub", "pic.jpg"), 32);
        var restrictedDir = scope.CreateSubDir("RestrictedSub");
        scope.CreateDummyFile(Path.Combine("RestrictedSub", "secret.mp4"), 32);

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(
            currentUser,
            FileSystemRights.ListDirectory | FileSystemRights.ReadData,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Deny);

        var dirInfo = new DirectoryInfo(restrictedDir);
        var originalSecurity = dirInfo.GetAccessControl();
        originalSecurity.AddAccessRule(denyRule);
        dirInfo.SetAccessControl(originalSecurity);

        try
        {
            var item = new FolderTreeItem(scope.RootDir);
            await item.ComputeStatsAsync();

            // Whether running non-elevated (denied -> 2) or with backup privilege (allowed -> 3), ComputeStatsAsync must never crash.
            item.StatsText.Should().BeOneOf("(2)", "(3)");
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    _ = Directory.EnumerateFiles(restrictedDir).ToList();
                }
                catch (UnauthorizedAccessException)
                {
                    item.StatsText.Should().Be("(2)");
                }
            }
        }
        finally
        {
            var restoredSecurity = dirInfo.GetAccessControl();
            restoredSecurity.RemoveAccessRuleSpecific(denyRule);
            dirInfo.SetAccessControl(restoredSecurity);
        }
    }

    [Fact]
    public void Lumen2AppAssembly_DoesNotReferenceForbiddenUiOrAudioLibraries()
    {
        var refs = typeof(MainWindow).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        var banned = new[]
        {
            string.Concat("System.", "Windows.", "Forms"),
            string.Concat("Wpf.", "Ui"),
            string.Concat("NAu", "dio"),
            string.Concat("Tom", "lyn")
        };

        foreach (var forbidden in banned)
        {
            refs.Should().NotContain(r => r.Equals(forbidden, StringComparison.OrdinalIgnoreCase));
        }
    }
}
