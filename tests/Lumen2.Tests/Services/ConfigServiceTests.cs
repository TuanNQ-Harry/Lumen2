using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class ConfigServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public ConfigServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_cfg_{Guid.NewGuid():N}");
        _configPath = Path.Combine(_tempDir, "config.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Constructor_MissingFile_ReturnsDefaultsWithNormalizedFavorites()
    {
        var service = new ConfigService(_configPath);

        var snapshot = service.GetSnapshot();

        snapshot.SeekSeconds.Should().Be(5);
        snapshot.VolumeStep.Should().Be(5);
        snapshot.GpuAdapter.Should().Be("Auto");
        snapshot.LastSortMode.Should().Be(SortMode.NameAsc);
        snapshot.PlaybackProfile.Should().Be(PerformanceProfile.Balanced);
        snapshot.FavoriteFolders.Should().HaveCount(9).And.OnlyContain(f => f == null);
        snapshot.TranslationModel.Should().Be(TranslationModelOption.DefaultModelFileName);
        snapshot.TranslationUseVulkan.Should().BeTrue();
        snapshot.TranslationLookaheadSeconds.Should().Be(20);
        double.IsNaN(snapshot.WindowLeft).Should().BeTrue();
        double.IsNaN(snapshot.WindowTop).Should().BeTrue();
    }

    [Fact]
    public void SaveAndReload_AtomicRoundTripWithNaNAndSpecialChars_PreservesAllFields()
    {
        var service = new ConfigService(_configPath);
        const string specialFont = "quote\" slash\\ tab\t line\n CJK_字体";

        var toSave = new AppConfig
        {
            SeekSeconds = 10,
            VolumeStep = 3,
            GpuAdapter = "AMD Radeon RX 6600",
            LastSortMode = SortMode.ResolutionDesc,
            PlaybackProfile = PerformanceProfile.HighQuality,
            ConfirmBeforeMove = true,
            ThumbnailCacheMaxMB = 1024,
            SubFontSize = 36,
            SubFontName = specialFont,
            SubColor = "#FFFFFF00",
            SubPositionTop = true,
            SubBackgroundBox = true,
            WindowLeft = double.NaN,
            WindowTop = 120.5,
            WindowWidth = 1600,
            WindowHeight = 900,
            FolderTreeWidth = 240,
            PlaylistWidth = 340,
            TranslationModel = TranslationModelOption.FallbackModelFileName,
            TranslationUseVulkan = false,
            TranslationLookaheadSeconds = 25,
            TranslationKeepEnabledAcrossVideos = true,
            TranslationSpeechFilter = false
        };
        toSave.FavoriteFolders[0] = @"D:\Keep";
        toSave.FavoriteFolders[8] = @"D:\Archive";

        service.Save(toSave);

        Directory.GetFiles(_tempDir, "*.tmp").Should().BeEmpty("atomic save must leave no temp files behind");

        var reloadedService = new ConfigService(_configPath);
        var loaded = reloadedService.GetSnapshot();

        loaded.SeekSeconds.Should().Be(10);
        loaded.VolumeStep.Should().Be(3);
        loaded.GpuAdapter.Should().Be("AMD Radeon RX 6600");
        loaded.LastSortMode.Should().Be(SortMode.ResolutionDesc);
        loaded.PlaybackProfile.Should().Be(PerformanceProfile.HighQuality);
        loaded.ConfirmBeforeMove.Should().BeTrue();
        loaded.ThumbnailCacheMaxMB.Should().Be(1024);
        loaded.SubFontSize.Should().Be(36);
        loaded.SubFontName.Should().Be(specialFont);
        loaded.SubColor.Should().Be("#FFFFFF00");
        loaded.SubPositionTop.Should().BeTrue();
        loaded.SubBackgroundBox.Should().BeTrue();
        double.IsNaN(loaded.WindowLeft).Should().BeTrue();
        loaded.WindowTop.Should().Be(120.5);
        loaded.WindowWidth.Should().Be(1600);
        loaded.WindowHeight.Should().Be(900);
        loaded.FolderTreeWidth.Should().Be(240);
        loaded.PlaylistWidth.Should().Be(340);
        loaded.TranslationModel.Should().Be(TranslationModelOption.FallbackModelFileName);
        loaded.TranslationUseVulkan.Should().BeFalse();
        loaded.TranslationLookaheadSeconds.Should().Be(25);
        loaded.TranslationKeepEnabledAcrossVideos.Should().BeTrue();
        loaded.TranslationSpeechFilter.Should().BeFalse();
        loaded.FavoriteFolders.Should().HaveCount(9);
        loaded.FavoriteFolders[0].Should().Be(@"D:\Keep");
        loaded.FavoriteFolders[1].Should().BeNull();
        loaded.FavoriteFolders[8].Should().Be(@"D:\Archive");
    }

    [Fact]
    public void Update_NormalizesFavoritesLengthAndFiresConfigChangedWithIsolatedSnapshot()
    {
        var service = new ConfigService(_configPath);
        AppConfig? eventPayload = null;
        int eventCount = 0;

        service.ConfigChanged += (_, cfg) =>
        {
            eventCount++;
            eventPayload = cfg;
        };

        var updated = service.Update(cfg =>
        {
            cfg.FavoriteFolders = new string?[] { @"D:\One", "   ", @"D:\Three" };
            cfg.TranslationUseVulkan = false;
        });

        eventCount.Should().Be(1);
        eventPayload.Should().NotBeNull();
        eventPayload!.FavoriteFolders.Should().HaveCount(9);
        eventPayload.FavoriteFolders[0].Should().Be(@"D:\One");
        eventPayload.FavoriteFolders[1].Should().BeNull();
        eventPayload.FavoriteFolders[2].Should().Be(@"D:\Three");
        eventPayload.TranslationUseVulkan.Should().BeFalse();

        // Mutating returned snapshots must not mutate authoritative in-memory state.
        updated.FavoriteFolders[0] = @"Z:\Tampered";
        eventPayload.FavoriteFolders[5] = @"Z:\Tampered";
        service.GetSnapshot().FavoriteFolders[0].Should().Be(@"D:\One");
        service.GetSnapshot().FavoriteFolders[5].Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not valid json !!!")]
    [InlineData("{\"FavoriteFolders\": null, \"SeekSeconds\": 15}")]
    public void Load_CorruptedOrPartialJson_FailsClosedWithValidNormalizedFavorites(string rawJson)
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_configPath, rawJson);

        var service = new ConfigService(_configPath);
        var snapshot = service.GetSnapshot();

        snapshot.Should().NotBeNull();
        snapshot.FavoriteFolders.Should().HaveCount(9);
    }

    [Fact]
    public void ConfigService_HasZeroDisallowedAssemblyOrAutoVolumeDependencies()
    {
        var assemblyNames = typeof(ConfigService).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .Cast<string>()
            .ToArray();

        assemblyNames.Should().OnlyContain(name =>
            name == "Lumen2.Core" ||
            name == "Microsoft.Data.Sqlite" ||
            name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal) ||
            name.StartsWith("System.", StringComparison.Ordinal));

        string disallowedAudioLib = string.Concat("N", "Audio");
        string disallowedWinForms = string.Concat("System.", "Windows.", "Forms");

        assemblyNames.Should().NotContain(name =>
            string.Equals(name, "Tomlyn", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, disallowedAudioLib, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, disallowedWinForms, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "PresentationCore", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "WindowsBase", StringComparison.OrdinalIgnoreCase));

        typeof(AppConfig).GetProperties()
            .Select(p => p.Name)
            .Should().NotContain(name => name.Contains("AutoVolume", StringComparison.OrdinalIgnoreCase));
    }
}
