using FluentAssertions;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class GifvSourceResolverTests : IDisposable
{
    private readonly string _tempDir;

    public GifvSourceResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_gifv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveLocalFile_BinaryMp4ContainerWithGifvExtension_PassesThroughDirectly()
    {
        string path = Path.Combine(_tempDir, "direct.gifv");
        byte[] ftypHeader =
        [
            0x00, 0x00, 0x00, 0x18,
            (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'i', (byte)'s', (byte)'o', (byte)'m',
            0x00, 0x00, 0x02, 0x00
        ];
        File.WriteAllBytes(path, ftypHeader);

        var result = GifvSourceResolver.ResolveLocalFile(path);
        result.IsHtmlWrapper.Should().BeFalse();
        result.IsResolvedToAlternative.Should().BeFalse();
        result.PlayableSource.Should().Be(path);
    }

    [Fact]
    public void ResolveLocalFile_ImgurStyleHtmlWrapper_ExtractsHttpsMp4Url()
    {
        string path = Path.Combine(_tempDir, "imgur.gifv");
        File.WriteAllText(
            path,
            """
            <!doctype html>
            <html>
            <head>
                <meta property="og:video" content="//i.imgur.com/TestClip123.mp4" />
            </head>
            <body>
                <video loop autoplay>
                    <source src="//i.imgur.com/TestClip123.webm" type="video/webm">
                </video>
            </body>
            </html>
            """);

        var result = GifvSourceResolver.ResolveLocalFile(path);
        result.IsHtmlWrapper.Should().BeTrue();
        result.IsResolvedToAlternative.Should().BeTrue();
        result.PlayableSource.Should().Be("https://i.imgur.com/TestClip123.mp4");
        GifvSourceResolver.IsHtmlGifvWrapper(path).Should().BeTrue();
    }

    [Fact]
    public void ResolveLocalFile_HtmlWrapperWithExistingSiblingFile_ResolvesLocalPath()
    {
        string siblingMp4 = Path.Combine(_tempDir, "sibling.mp4");
        File.WriteAllBytes(siblingMp4, [0x00, 0x00, 0x00, 0x08]);

        string wrapper = Path.Combine(_tempDir, "wrapper.gifv");
        File.WriteAllText(wrapper, "<html><body><video><source src=\"sibling.mp4\"></video></body></html>");

        var result = GifvSourceResolver.ResolveLocalFile(wrapper);
        result.IsHtmlWrapper.Should().BeTrue();
        result.IsResolvedToAlternative.Should().BeTrue();
        result.PlayableSource.Should().Be(siblingMp4);
    }

    [Fact]
    public void ResolveLocalFile_RejectsDangerousSchemesAndDirectoryTraversal()
    {
        string wrapper = Path.Combine(_tempDir, "unsafe.gifv");
        File.WriteAllText(
            wrapper,
            """
            <html>
            <head>
                <meta property="og:video" content="javascript:alert(1)" />
            </head>
            <body>
                <video><source src="../../outside.mp4"></video>
            </body>
            </html>
            """);

        var result = GifvSourceResolver.ResolveLocalFile(wrapper);
        result.IsHtmlWrapper.Should().BeTrue();
        result.IsResolvedToAlternative.Should().BeFalse();
        result.PlayableSource.Should().Be(wrapper);
    }

    [Fact]
    public async Task ThumbnailService_HtmlGifvWrapperWithoutLocalMedia_ReturnsNullWithoutSpawningFfmpeg()
    {
        string cacheDir = Path.Combine(_tempDir, "cache");
        string wrapper = Path.Combine(_tempDir, "remote.gifv");
        File.WriteAllText(wrapper, "<!doctype html><html><meta property=\"og:video\" content=\"https://i.imgur.com/a.mp4\"></html>");

        using var service = new ThumbnailService(50, cacheDir, ffmpegPath: @"C:\nonexistent\ffmpeg.exe");
        string? thumb = await service.GetThumbnailAsync(wrapper, durationSeconds: 1.0);
        thumb.Should().BeNull();
    }
}
