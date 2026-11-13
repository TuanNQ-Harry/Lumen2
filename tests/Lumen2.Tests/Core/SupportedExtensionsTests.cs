using FluentAssertions;
using Lumen2.Core.Models;

namespace Lumen2.Tests.Core;

public sealed class SupportedExtensionsTests
{
    [Fact]
    public void Gif_IsCategorizedAsVideoForInfiniteLoopPlayback()
    {
        SupportedExtensions.Video.Contains(".gif").Should().BeTrue();
        SupportedExtensions.Image.Contains(".gif").Should().BeFalse();

        var item = new PlaylistItem(@"C:\Clips\loop.gif", 4096);
        item.Type.Should().Be(MediaType.Video);
        item.IsVideo.Should().BeTrue();
        item.IsImage.Should().BeFalse();
    }

    [Theory]
    [InlineData("video.mp4", true)]
    [InlineData("video.MKV", true)]
    [InlineData("clip.GIF", true)]
    [InlineData("audio.mp3", true)]
    [InlineData("photo.jpg", true)]
    [InlineData("photo.webp", true)]
    [InlineData("document.pdf", false)]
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
        new PlaylistItem("video.mp4", 100).IsVideo.Should().BeTrue();
        new PlaylistItem("track.flac", 100).IsAudio.Should().BeTrue();
        new PlaylistItem("notes.txt", 100).Type.Should().Be(MediaType.Unknown);
    }

    [Fact]
    public void FileDialogFilter_IncludesGifAndStandardExtensions()
    {
        SupportedExtensions.FileDialogFilter.Should().Contain("*.gif");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.mp4");
        SupportedExtensions.FileDialogFilter.Should().Contain("*.jpg");
    }
}
