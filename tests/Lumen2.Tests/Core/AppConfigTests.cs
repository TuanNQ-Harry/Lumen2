using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class AppConfigTests
{
    [Fact]
    public void Defaults_MatchLumen2Specification()
    {
        var config = new AppConfig();

        config.SeekSeconds.Should().Be(5);
        config.VolumeStep.Should().Be(5);
        config.LastSortMode.Should().Be(SortMode.NameAsc);
        config.GpuAdapter.Should().Be("Auto");
        config.PlaybackProfile.Should().Be(PerformanceProfile.Balanced);
        config.FavoriteFolders.Should().HaveCount(9).And.OnlyContain(f => f == null);
        config.ConfirmBeforeMove.Should().BeFalse();
        config.ThumbnailCacheMaxMB.Should().Be(500);
        config.SubFontSize.Should().Be(0);
        config.SubFontName.Should().BeEmpty();
        config.SubColor.Should().BeEmpty();
        double.IsNaN(config.WindowLeft).Should().BeTrue();
        double.IsNaN(config.WindowTop).Should().BeTrue();
        config.WindowWidth.Should().Be(1280);
        config.WindowHeight.Should().Be(720);
        config.FolderTreeWidth.Should().Be(200);
        config.PlaylistWidth.Should().Be(300);

        config.TranslationModel.Should().Be("ggml-medium-q5_0.bin");
        config.TranslationUseVulkan.Should().BeTrue();
        config.TranslationLookaheadSeconds.Should().Be(20);
    }

    [Fact]
    public void AppConfig_DoesNotContainDroppedAutoVolumeProperties()
    {
        var propertyNames = typeof(AppConfig)
            .GetProperties()
            .Select(p => p.Name)
            .ToArray();

        propertyNames.Should().NotContain(name =>
            name.Contains("AutoVolume", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VolumeTarget", StringComparison.OrdinalIgnoreCase));

        propertyNames.Should().BeEquivalentTo(new[]
        {
            nameof(AppConfig.SeekSeconds),
            nameof(AppConfig.VolumeStep),
            nameof(AppConfig.LastSortMode),
            nameof(AppConfig.GpuAdapter),
            nameof(AppConfig.PlaybackProfile),
            nameof(AppConfig.FavoriteFolders),
            nameof(AppConfig.ConfirmBeforeMove),
            nameof(AppConfig.ThumbnailCacheMaxMB),
            nameof(AppConfig.SubFontSize),
            nameof(AppConfig.SubFontName),
            nameof(AppConfig.SubColor),
            nameof(AppConfig.WindowLeft),
            nameof(AppConfig.WindowTop),
            nameof(AppConfig.WindowWidth),
            nameof(AppConfig.WindowHeight),
            nameof(AppConfig.FolderTreeWidth),
            nameof(AppConfig.PlaylistWidth),
            nameof(AppConfig.TranslationModel),
            nameof(AppConfig.TranslationUseVulkan),
            nameof(AppConfig.TranslationLookaheadSeconds)
        });
    }

    [Fact]
    public void Clone_DeepCopiesAndNormalizesFavoriteSlots()
    {
        var original = new AppConfig
        {
            TranslationModel = TranslationModelOption.FallbackModelFileName,
            TranslationUseVulkan = false,
            TranslationLookaheadSeconds = 25,
            FavoriteFolders = new string?[] { @"D:\Fav1", @"D:\Fav2" }
        };

        var clone = original.Clone();
        clone.FavoriteFolders[0] = @"E:\Modified";

        original.FavoriteFolders[0].Should().Be(@"D:\Fav1");
        clone.FavoriteFolders.Should().HaveCount(9);
        clone.FavoriteFolders[1].Should().Be(@"D:\Fav2");
        clone.TranslationModel.Should().Be("ggml-base.bin");
        clone.TranslationUseVulkan.Should().BeFalse();
        clone.TranslationLookaheadSeconds.Should().Be(25);
    }
}
