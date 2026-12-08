using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class SupportedExtensionsTests
{
    [Fact]
    public void Gif_AndGifv_AreCategorizedAsVideoForInfiniteLoopPlayback()
    {
        SupportedExtensions.Video.Contains(".gif").Should().BeTrue();
        SupportedExtensions.Video.Contains(".gifv").Should().BeTrue();
        SupportedExtensions.Image.Contains(".gif").Should().BeFalse();

        var item = new PlaylistItem(@"C:\Clips\loop.gif", 4096);
        item.Type.Should().Be(MediaType.Video);
        item.IsVideo.Should().BeTrue();
        item.IsImage.Should().BeFalse();

        var gifvItem = new PlaylistItem(@"C:\Clips\loop.gifv", 4096);
        gifvItem.Type.Should().Be(MediaType.Video);
        gifvItem.IsVideo.Should().BeTrue();
        SupportedExtensions.IsLoopingAnimation(@"https://i.imgur.com/sample.gifv?w=200").Should().BeTrue();
        SupportedExtensions.IsLoopingAnimation(@"C:\Clips\sample.mp4").Should().BeFalse();
    }

    [Theory]
    [InlineData("video.mp4", true)]
    [InlineData("video.MKV", true)]
    [InlineData("clip.GIF", true)]
    [InlineData("clip.gifv", true)]
    [InlineData("audio.mp3", true)]
    [InlineData("photo.jpg", true)]
    [InlineData("photo.webp", true)]
    [InlineData("document.pdf", true)]
    [InlineData("DOCUMENT.PDF", true)]
    [InlineData("script.py", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsSupported_RecognizesSupportedMediaCaseInsensitively(string? path, bool expected)
    {
        SupportedExtensions.IsSupported(path).Should().Be(expected);
    }

    [Fact]
    public void PlaylistItem_DeterminesMediaTypesAccurately()
    {
        new PlaylistItem("photo.png", 100).IsImage.Should().BeTrue();
        new PlaylistItem("photo.webp", 100).IsImage.Should().BeTrue();
        new PlaylistItem("video.mp4", 100).IsVideo.Should().BeTrue();
        new PlaylistItem("loop.gifv", 100).IsVideo.Should().BeTrue();
        new PlaylistItem("track.flac", 100).IsAudio.Should().BeTrue();
        new PlaylistItem("manual.pdf", 100).IsDocument.Should().BeTrue();
        new PlaylistItem("notes.txt", 100).Type.Should().Be(MediaType.Unknown);
    }

    [Fact]
    public void FileDialogFilter_IncludesGifGifvWebpPdfAndStandardExtensions()
    {
        SupportedExtensions.FileDialogFilter.Should().Contain("*.gif");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.gifv");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.webp");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.pdf");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.mp4");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.jpg");

        SupportedExtensions.Playlist.Should().Contain([".m3u", ".m3u8"]);
        SupportedExtensions.OpenFileDialogFilter.Should().Contain("*.m3u8");
        SupportedExtensions.OpenFileDialogFilter.Should().Contain("*.m3u");
        SupportedExtensions.OpenFileDialogFilter.Should().Contain("*.mp4");
    }
}
