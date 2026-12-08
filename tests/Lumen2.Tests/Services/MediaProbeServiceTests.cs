using System.Buffers.Binary;
using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.Tests.Services;

public sealed class MediaProbeServiceTests : IDisposable
{
    private readonly string _tempDir;

    public MediaProbeServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumen2_probe_{Guid.NewGuid():N}");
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
    public void TryReadImageHeaderDimensions_ExtractsExactPngDimensions()
    {
        byte[] real1x1Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using (var s1 = new MemoryStream(real1x1Png))
        {
            var r1 = MediaProbeService.TryReadImageHeaderDimensions(s1);
            r1.PixelWidth.Should().Be(1);
            r1.PixelHeight.Should().Be(1);
        }

        byte[] pngHeader = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(pngHeader, 0);
        pngHeader[12] = (byte)'I';
        pngHeader[13] = (byte)'H';
        pngHeader[14] = (byte)'D';
        pngHeader[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(16, 4), 2560);
        BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(20, 4), 1440);

        using var s2 = new MemoryStream(pngHeader);
        var r2 = MediaProbeService.TryReadImageHeaderDimensions(s2);
        r2.PixelWidth.Should().Be(2560);
        r2.PixelHeight.Should().Be(1440);
        r2.Duration.Should().BeNull();
    }

    [Theory]
    [InlineData("GIF89a", 640, 360)]
    [InlineData("GIF87a", 320, 240)]
    public void TryReadImageHeaderDimensions_ExtractsExactGifDimensions(string signature, ushort expectedW, ushort expectedH)
    {
        byte[] gif = new byte[10];
        System.Text.Encoding.ASCII.GetBytes(signature).CopyTo(gif, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6, 2), expectedW);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(8, 2), expectedH);

        using var stream = new MemoryStream(gif);
        var result = MediaProbeService.TryReadImageHeaderDimensions(stream);

        result.PixelWidth.Should().Be(expectedW);
        result.PixelHeight.Should().Be(expectedH);
    }

    [Fact]
    public void TryReadImageHeaderDimensions_ExtractsExactBmpDimensionsIncludingTopDownAndCore()
    {
        // BITMAPINFOHEADER positive height
        byte[] bmpInfo = new byte[26];
        bmpInfo[0] = (byte)'B';
        bmpInfo[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmpInfo.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmpInfo.AsSpan(18, 4), 800);
        BinaryPrimitives.WriteInt32LittleEndian(bmpInfo.AsSpan(22, 4), 600);

        using (var s1 = new MemoryStream(bmpInfo))
        {
            var r1 = MediaProbeService.TryReadImageHeaderDimensions(s1);
            r1.PixelWidth.Should().Be(800);
            r1.PixelHeight.Should().Be(600);
        }

        // Top-down BITMAPINFOHEADER (negative height)
        byte[] bmpTopDown = (byte[])bmpInfo.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(bmpTopDown.AsSpan(22, 4), -600);
        using (var s2 = new MemoryStream(bmpTopDown))
        {
            var r2 = MediaProbeService.TryReadImageHeaderDimensions(s2);
            r2.PixelWidth.Should().Be(800);
            r2.PixelHeight.Should().Be(600);
        }

        // OS/2 BITMAPCOREHEADER (DIB size 12)
        byte[] bmpCore = new byte[22];
        bmpCore[0] = (byte)'B';
        bmpCore[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmpCore.AsSpan(14, 4), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(bmpCore.AsSpan(18, 2), 1024);
        BinaryPrimitives.WriteUInt16LittleEndian(bmpCore.AsSpan(20, 2), 768);
        using (var s3 = new MemoryStream(bmpCore))
        {
            var r3 = MediaProbeService.TryReadImageHeaderDimensions(s3);
            r3.PixelWidth.Should().Be(1024);
            r3.PixelHeight.Should().Be(768);
        }
    }

    [Theory]
    [InlineData(0xC0, 1920, 1080)]
    [InlineData(0xC2, 4032, 3024)]
    public void TryReadImageHeaderDimensions_ExtractsJpegDimensionsAcrossSegmentsAndNonSeekableStreams(
        byte sofMarker,
        int expectedW,
        int expectedH)
    {
        byte[] jpeg = BuildMinimalJpeg(sofMarker, (ushort)expectedW, (ushort)expectedH);

        using (var seekable = new MemoryStream(jpeg))
        {
            var r1 = MediaProbeService.TryReadImageHeaderDimensions(seekable);
            r1.PixelWidth.Should().Be(expectedW);
            r1.PixelHeight.Should().Be(expectedH);
        }

        using var nonSeekable = new NonSeekableMemoryStream(jpeg);
        var r2 = MediaProbeService.TryReadImageHeaderDimensions(nonSeekable);
        r2.PixelWidth.Should().Be(expectedW);
        r2.PixelHeight.Should().Be(expectedH);
    }

    [Fact]
    public void TryReadImageHeaderDimensions_ExtractsWebPVp8Vp8LAndVp8X()
    {
        // VP8L lossless 1920x1080
        byte[] vp8l = new byte[25];
        "RIFF"u8.CopyTo(vp8l.AsSpan(0, 4));
        "WEBP"u8.CopyTo(vp8l.AsSpan(8, 4));
        "VP8L"u8.CopyTo(vp8l.AsSpan(12, 4));
        vp8l[20] = 0x2F;
        uint packed = (1920u - 1u) | ((1080u - 1u) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(vp8l.AsSpan(21, 4), packed);

        using (var s1 = new MemoryStream(vp8l))
        {
            var r1 = MediaProbeService.TryReadImageHeaderDimensions(s1);
            r1.PixelWidth.Should().Be(1920);
            r1.PixelHeight.Should().Be(1080);
        }

        // VP8 lossy 1280x720
        byte[] vp8 = new byte[30];
        "RIFF"u8.CopyTo(vp8.AsSpan(0, 4));
        "WEBP"u8.CopyTo(vp8.AsSpan(8, 4));
        "VP8 "u8.CopyTo(vp8.AsSpan(12, 4));
        vp8[23] = 0x9D;
        vp8[24] = 0x01;
        vp8[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(26, 2), 1280);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(28, 2), 720);

        using (var s2 = new MemoryStream(vp8))
        {
            var r2 = MediaProbeService.TryReadImageHeaderDimensions(s2);
            r2.PixelWidth.Should().Be(1280);
            r2.PixelHeight.Should().Be(720);
        }

        // VP8X extended 3840x2160
        byte[] vp8x = new byte[30];
        "RIFF"u8.CopyTo(vp8x.AsSpan(0, 4));
        "WEBP"u8.CopyTo(vp8x.AsSpan(8, 4));
        "VP8X"u8.CopyTo(vp8x.AsSpan(12, 4));
        uint wMinus1 = 3840 - 1;
        uint hMinus1 = 2160 - 1;
        vp8x[24] = (byte)(wMinus1 & 0xFF);
        vp8x[25] = (byte)((wMinus1 >> 8) & 0xFF);
        vp8x[26] = (byte)((wMinus1 >> 16) & 0xFF);
        vp8x[27] = (byte)(hMinus1 & 0xFF);
        vp8x[28] = (byte)((hMinus1 >> 8) & 0xFF);
        vp8x[29] = (byte)((hMinus1 >> 16) & 0xFF);

        using (var s3 = new MemoryStream(vp8x))
        {
            var r3 = MediaProbeService.TryReadImageHeaderDimensions(s3);
            r3.PixelWidth.Should().Be(3840);
            r3.PixelHeight.Should().Be(2160);
        }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x07 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xFF, 0x01, 0x02 })]
    [InlineData(new byte[] { 0x42, 0x4D, 0x00, 0x01, 0x02 })]
    [InlineData(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 })]
    public void TryReadImageHeaderDimensions_InvalidOrTruncatedBytes_ReturnsNullsWithoutThrowing(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var result = MediaProbeService.TryReadImageHeaderDimensions(stream);

        result.Should().Be(new MediaProbeResult(null, null, null));
    }

    [Fact]
    public async Task ProbeFileAsync_PngFile_ResolvesWithoutSpawningFfprobeOrWpf()
    {
        string pngPath = Path.Combine(_tempDir, "sample.png");
        await File.WriteAllBytesAsync(
            pngPath,
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));

        // Intentionally bogus ffprobe path proves image probing uses the binary header parser only.
        using var service = new MediaProbeService(store: null, ffprobePath: @"C:\nonexistent\ffprobe_missing.exe");

        var result = await service.ProbeFileAsync(pngPath);

        result.PixelWidth.Should().Be(1);
        result.PixelHeight.Should().Be(1);
        result.Duration.Should().BeNull();
    }

    [Fact]
    public void BuildFfprobeArguments_UsesSafeArgumentTokens()
    {
        const string trickyPath = @"D:\My Movies\clip ""quoted"" [1080p].mkv";
        var args = MediaProbeService.BuildFfprobeArguments(trickyPath);

        args.Should().ContainInOrder("-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height:format=duration", "-of", "json", trickyPath);
    }

    [Fact]
    public void ParseProbeOutput_ValidAndInvalidJson_BehavesDeterministically()
    {
        const string validJson = """
            {
              "streams": [{ "width": 1920, "height": 1080 }],
              "format": { "duration": "42.5" }
            }
            """;

        MediaProbeService.ParseProbeOutput(validJson).Should().Be(new MediaProbeResult(42.5, 1920, 1080));
        MediaProbeService.ParseProbeOutput("{}").Should().Be(new MediaProbeResult(null, null, null));
        MediaProbeService.ParseProbeOutput("bad-json").Should().Be(new MediaProbeResult(null, null, null));
    }

    [Theory]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    public void ParseProbeOutput_NonFiniteDurations_AreRejectedAsNull(string invalidDuration)
    {
        string json = $$"""
            {
              "streams": [{ "width": 1280, "height": 720 }],
              "format": { "duration": "{{invalidDuration}}" }
            }
            """;

        var result = MediaProbeService.ParseProbeOutput(json);

        result.Duration.Should().BeNull();
        result.PixelWidth.Should().Be(1280);
        result.PixelHeight.Should().Be(720);
    }

    [Fact]
    public async Task ProbeBatchAsync_UpdatesUnprobedItemsAndHandlesConcurrentDisposeCleanly()
    {
        string pngPath = Path.Combine(_tempDir, "batch.png");
        string jpgPath = Path.Combine(_tempDir, "batch.jpg");
        string alreadyProbedPath = Path.Combine(_tempDir, "already.png");
        string missingPath = Path.Combine(_tempDir, "missing.png");

        await File.WriteAllBytesAsync(
            pngPath,
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        await File.WriteAllBytesAsync(jpgPath, BuildMinimalJpeg(0xC0, 1920, 1080));

        var pngItem = new PlaylistItem(pngPath, 10);
        var jpgItem = new PlaylistItem(jpgPath, 20);
        var presetItem = new PlaylistItem(alreadyProbedPath, 30, pixelWidth: 640, pixelHeight: 480);
        var missingItem = new PlaylistItem(missingPath, 0);

        using var service = new MediaProbeService(store: null, ffprobePath: @"C:\nonexistent\ffprobe.exe");
        await service.ProbeBatchAsync(new[] { pngItem, jpgItem, presetItem, missingItem });

        pngItem.PixelWidth.Should().Be(1);
        pngItem.PixelHeight.Should().Be(1);
        jpgItem.PixelWidth.Should().Be(1920);
        jpgItem.PixelHeight.Should().Be(1080);
        presetItem.PixelWidth.Should().Be(640);
        presetItem.PixelHeight.Should().Be(480);
        missingItem.PixelWidth.Should().BeNull();

        // Concurrent Dispose safety
        var probeService = new MediaProbeService(store: null, ffprobePath: @"C:\nonexistent\ffprobe.exe");
        var concurrentTasks = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            try
            {
                await probeService.ProbeFileAsync(pngPath);
            }
            catch (ObjectDisposedException)
            {
                // Expected after disposal.
            }
        })).ToArray();

        probeService.Dispose();
        probeService.Dispose();
        await Task.WhenAll(concurrentTasks).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => probeService.ProbeFileAsync(pngPath));
    }

    [Fact]
    public async Task WebPAnimationFlag_AndPdfDimensions_AreProbedWithoutFfprobe()
    {
        // VP8X with animation flag (bit 1 = 0x02)
        byte[] animWebp = new byte[30];
        "RIFF"u8.CopyTo(animWebp.AsSpan(0, 4));
        "WEBP"u8.CopyTo(animWebp.AsSpan(8, 4));
        "VP8X"u8.CopyTo(animWebp.AsSpan(12, 4));
        animWebp[20] = 0x02;
        animWebp[24] = 99;
        animWebp[27] = 49;

        string animPath = Path.Combine(_tempDir, "anim.webp");
        await File.WriteAllBytesAsync(animPath, animWebp);
        MediaProbeService.LooksLikeWebP(animPath).Should().BeTrue();
        MediaProbeService.IsAnimatedWebP(animPath).Should().BeTrue();

        // PDF with MediaBox [0 0 612 792] -> 816 x 1056 logical pixels at 96 DPI
        string pdfPath = Path.Combine(_tempDir, "sample.pdf");
        await File.WriteAllTextAsync(
            pdfPath,
            "%PDF-1.4\n1 0 obj\n<< /Type /Page /MediaBox [0 0 612 792] >>\nendobj\n%%EOF\n");

        using var service = new MediaProbeService(store: null, ffprobePath: @"C:\nonexistent\ffprobe.exe");
        var pdfResult = await service.ProbeFileAsync(pdfPath);
        pdfResult.PixelWidth.Should().Be(816);
        pdfResult.PixelHeight.Should().Be(1056);
        pdfResult.Duration.Should().BeNull();
    }

    private static byte[] BuildMinimalJpeg(byte sofMarker, ushort width, ushort height)
    {
        // SOI + APP0 (length 18) + extra 0xFF padding + SOF (length 11) + EOI
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI

        // APP0 segment with 16 payload bytes (total length = 18 -> 0x0012)
        ms.Write([0xFF, 0xE0, 0x00, 0x12]);
        ms.Write(new byte[16]);

        // Padding 0xFF + SOF marker + length 11 (2 len + 1 prec + 2 h + 2 w + 4 extra)
        ms.Write([0xFF, 0xFF, sofMarker, 0x00, 0x0B, 0x08]);
        Span<byte> dims = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(dims[..2], height);
        BinaryPrimitives.WriteUInt16BigEndian(dims[2..], width);
        ms.Write(dims);
        ms.Write(new byte[4]);

        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    private sealed class NonSeekableMemoryStream(byte[] buffer) : MemoryStream(buffer)
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }
}
