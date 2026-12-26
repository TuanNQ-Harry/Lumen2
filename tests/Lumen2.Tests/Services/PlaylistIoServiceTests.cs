using FluentAssertions;
using Lumen2.Services;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Services;

public sealed class PlaylistIoServiceTests : IDisposable
{
    private readonly string _rootDir;
    private readonly PlaylistIoService _service = new();

    public PlaylistIoServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"lumen2_m3u_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDir);
    }

    [Fact]
    public void SaveM3u_WritesExtinfAndReplacesTargetAtomically()
    {
        var media = Path.Combine(_rootDir, "song.mp3");
        File.WriteAllText(media, "audio");
        var playlist = Path.Combine(_rootDir, "atomic.m3u8");
        _service.SaveM3u(playlist, new[] { new PlaylistItem(media, 5, duration: 61.6) });
        var text = File.ReadAllText(playlist);
        text.Should().Contain("#EXTINF:62,song.mp3");
        text.Should().Contain(media);
        Directory.GetFiles(_rootDir, ".atomic.m3u8.*.tmp").Should().BeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoadM3u_RoundTripsUtf8AndUnicodePathsCleanly()
    {
        string video1 = Path.Combine(_rootDir, "clip_01.mp4");
        string video2 = Path.Combine(_rootDir, "中文视频_02.mkv");
        string playlistPath = Path.Combine(_rootDir, "sub", "favorites.m3u8");

        File.WriteAllText(video1, "");
        File.WriteAllText(video2, "");

        _service.SaveM3u(playlistPath, new[] { video1, video2 });

        var loaded = _service.LoadM3u(playlistPath);
        loaded.Should().Equal(video1, video2);
    }

    [Fact]
    public void LoadM3u_ResolvesRelativeAndFileUriEntriesAndIgnoresCommentsAndMissingFiles()
    {
        string mediaDir = Path.Combine(_rootDir, "Media");
        Directory.CreateDirectory(mediaDir);

        string existing1 = Path.Combine(mediaDir, "first.mp4");
        string existing2 = Path.Combine(mediaDir, "second.gif");
        File.WriteAllText(existing1, "");
        File.WriteAllText(existing2, "");

        string playlistPath = Path.Combine(_rootDir, "list.m3u");
        string uriLine = new Uri(existing2).AbsoluteUri;

        File.WriteAllText(
            playlistPath,
            $"""
            #EXTM3U
            #EXTINF:120,First Clip
            Media\first.mp4

            # Missing entry should be skipped when verifyExists = true
            Media\does_not_exist.mp4
            {uriLine}
            """);

        var loaded = _service.LoadM3u(playlistPath);
        loaded.Should().Equal(existing1, existing2);

        var unfiltered = _service.LoadM3u(playlistPath, verifyExists: false);
        unfiltered.Should().HaveCount(3);
        unfiltered[1].Should().Be(Path.Combine(mediaDir, "does_not_exist.mp4"));

        _service.LoadM3u(Path.Combine(_rootDir, "missing.m3u")).Should().BeEmpty();
    }

    [Fact]
    public void LoadM3u_RelativePlaylistFilePath_ResolvesEntriesFromFullDirectory()
    {
        string mediaFile = Path.Combine(_rootDir, "rel_clip.mp4");
        File.WriteAllText(mediaFile, "");

        string playlistPath = Path.Combine(_rootDir, "relative_test.m3u");
        File.WriteAllText(playlistPath, "rel_clip.mp4\n");

        string previousDir = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _rootDir;
            var loaded = _service.LoadM3u("relative_test.m3u");
            loaded.Should().Equal(mediaFile);
        }
        finally
        {
            Environment.CurrentDirectory = previousDir;
        }
    }

    [Fact]
    public void LoadM3u_PreservesUrls_NormalizesSlashes_SkipsMalformedAndUnsupportedEntries()
    {
        var media = Path.Combine(_rootDir, "Media");
        Directory.CreateDirectory(media);
        var clip = Path.Combine(media, "clip.mp4");
        File.WriteAllText(clip, string.Empty);
        var playlist = Path.Combine(_rootDir, "resilient.m3u");
        File.WriteAllText(playlist, $"https://example.test/live\nMedia/clip.mp4\n{string.Concat('\\', ':')}bad\nnotes.txt\n");

        _service.LoadM3u(playlist, verifyExists: false).Should().Equal(
            "https://example.test/live", clip);
    }
}
