using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentAssertions;
using Lumen2.App.Helpers;
using Lumen2.App.ViewModels;
using Lumen2.App.Views;
using Lumen2.Core.Models;
using Lumen2.Tests.ViewModels;

namespace Lumen2.Tests.Views;

public sealed class ImageAndShortcutsTests
{
    [Fact]
    public void ImageHelperLoadBitmap_AppliesExifOrientation6_Rotating90Clockwise()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var jpgPath = Path.Combine(scope.RootDir, "exif_rotated.jpg");

            var pixels = new byte[40 * 20 * 4];
            var bitmap = BitmapSource.Create(40, 20, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4);
            var metadata = new BitmapMetadata("jpg");
            metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);

            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap, null, metadata, null));
            using (var fs = File.Create(jpgPath))
            {
                encoder.Save(fs);
            }

            var loaded = ImageHelper.LoadBitmap(jpgPath);
            loaded.Should().NotBeNull();
            loaded!.PixelWidth.Should().Be(20);
            loaded.PixelHeight.Should().Be(40);
            loaded.IsFrozen.Should().BeTrue();
        });
    }

    [Fact]
    public void MediaInfoViewModelAndShortcutsWindow_RenderLiveStatsAndCheatSheetCleanly()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            var stats = new Dictionary<string, string>
            {
                ["Decoder"] = "hevc",
                ["HW Decode"] = "d3d11va",
                ["Video"] = "1080x1920 p010",
                ["FPS"] = "60.0",
                ["Dropped Frames"] = "0",
                ["Audio"] = "aac 48000Hz 2ch",
                ["Render API"] = "D3D11"
            };
            var item = new PlaylistItem(@"C:\media\demo.mp4", 1024, 30.0, 1080, 1920);
            var vm = new MediaInfoViewModel(item, probeService: null, livePlaybackStats: stats);

            vm.HasLiveStats.Should().BeTrue();
            vm.LiveDecoderText.Should().Contain("hevc").And.Contain("d3d11va");
            vm.LiveVideoStreamText.Should().Be("1080x1920 p010");
            vm.LiveFpsDropsText.Should().Contain("60.0").And.Contain("0");
            vm.LiveAudioRenderText.Should().Contain("aac 48000Hz 2ch").And.Contain("D3D11");

            var infoWindow = new MediaInfoWindow(vm);
            infoWindow.Measure(new System.Windows.Size(600, 600));
            infoWindow.Close();

            var shortcuts = new ShortcutsWindow();
            shortcuts.Title.Should().Contain("Shortcuts");
            shortcuts.Measure(new System.Windows.Size(800, 700));
            shortcuts.Close();
        });
    }
}
