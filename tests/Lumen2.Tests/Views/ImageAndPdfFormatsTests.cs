using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using FluentAssertions;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.App.Views;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;
using SkiaSharp;

namespace Lumen2.Tests.Views;

public sealed class ImageAndPdfFormatsTests
{
    [Fact]
    public void ImageHelper_StaticWebpAndSkiaFallback_DecodeAndReleaseFileHandlesCleanly()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            string webpPath = Path.Combine(scope.RootDir, "still.webp");
            WriteSolidWebpFile(webpPath, 16, 12, SKColors.CornflowerBlue);

            var bitmap = ImageHelper.LoadBitmap(webpPath);
            bitmap.Should().NotBeNull();
            bitmap!.PixelWidth.Should().Be(16);
            bitmap.PixelHeight.Should().Be(12);
            bitmap.IsFrozen.Should().BeTrue();

            var scaled = ImageHelper.LoadBitmap(webpPath, decodePixelWidth: 8);
            scaled.Should().NotBeNull();
            scaled!.PixelWidth.Should().Be(8);

            // Verify encoded buffer loader too (used for PDF renders and thumbnails).
            byte[] bytes = File.ReadAllBytes(webpPath);
            var fromBytes = ImageHelper.LoadBitmapFromBytes(bytes, decodePixelWidth: 10);
            fromBytes.Should().NotBeNull();
            fromBytes!.PixelWidth.Should().Be(10);

            File.Delete(webpPath);
            File.Exists(webpPath).Should().BeFalse();
        });
    }

    [Fact]
    public void AnimatedWebp_AnimatedImagePlayerAndPhotoViewer_PlayLoopAndPauseWithoutFileLock()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            string staticWebp = Path.Combine(scope.RootDir, "static.webp");
            string animWebp = Path.Combine(scope.RootDir, "animated.webp");
            WriteSolidWebpFile(staticWebp, 8, 8, SKColors.Red);
            WriteTwoFrameAnimatedWebp(animWebp, 8, 8);

            AnimatedImagePlayer.TryCreate(staticWebp).Should().BeNull();

            using var player = AnimatedImagePlayer.TryCreate(animWebp);
            player.Should().NotBeNull();
            player!.FrameCount.Should().Be(2);
            player.PixelWidth.Should().Be(8);
            player.PixelHeight.Should().Be(8);

            // Must not lock file on disk while active.
            File.Delete(animWebp);
            File.Exists(animWebp).Should().BeFalse();

            // Re-create for PhotoViewer test.
            WriteTwoFrameAnimatedWebp(animWebp, 8, 8);
            var first = player.ResetToFirstFrame();
            first.Should().NotBeNull();
            first!.Value.Frame.PixelWidth.Should().Be(8);
            first.Value.Delay.TotalMilliseconds.Should().BeGreaterThanOrEqualTo(100);

            var second = player.MoveNextFrame();
            second.Should().NotBeNull();
            player.CurrentFrameIndex.Should().Be(1);

            var viewer = new PhotoViewer();
            viewer.SetImageStrip([animWebp, staticWebp], animWebp);
            viewer.LoadImage(animWebp);
            viewer.HasAnimatedImage.Should().BeTrue();
            viewer.IsAnimationPlaying.Should().BeTrue();

            viewer.ToggleAnimationPlayPause().Should().BeTrue();
            viewer.IsAnimationPlaying.Should().BeFalse();

            viewer.LoadImage(staticWebp);
            viewer.HasAnimatedImage.Should().BeFalse();
            viewer.Clear();
        });
    }

    [Fact]
    public async Task PdfDocumentHelperAndPdfViewer_LoadNavigateZoomAndCacheThumbnailWithoutLock()
    {
        using var scope = new TempTestScope();
        string pdfPath = Path.Combine(scope.RootDir, "manual.pdf");
        WriteMinimalTwoPagePdf(pdfPath);

        var probed = await PdfDocumentHelper.TryProbePdfAsync(pdfPath);
        probed.Should().NotBeNull();
        probed!.PixelWidth.Should().BeGreaterThan(200);
        probed.PixelHeight.Should().BeGreaterThan(300);

        // Concurrent render calls on the same LoadedPdfSession must serialize cleanly without race/disposal failures.
        using (var session = await PdfDocumentHelper.LoadSessionAsync(pdfPath))
        {
            session.Should().NotBeNull();
            var r0Task = session!.RenderPageToPngBytesAsync(0, targetWidth: 200);
            var r1Task = session.RenderPageToPngBytesAsync(1, targetWidth: 160);
            var results = await Task.WhenAll(r0Task, r1Task);
            results[0].Should().NotBeNull().And.NotBeEmpty();
            results[1].Should().NotBeNull().And.NotBeEmpty();
        }

        byte[]? thumbPng = await PdfDocumentHelper.RenderFilePageToPngBytesAsync(pdfPath, pageIndex: 0, targetWidth: 160);
        thumbPng.Should().NotBeNull().And.NotBeEmpty();

        using var thumbSvc = new ThumbnailService(20, scope.CreateSubDir("thumbcache"));
        using var imageCache = new ImageCacheService(thumbSvc);
        var cachedThumb = await imageCache.GetThumbnailBitmapAsync(pdfPath, MediaType.Document, decodeWidth: 160);
        cachedThumb.Should().NotBeNull();
        cachedThumb!.PixelWidth.Should().BeGreaterThan(0);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                var syncCtx = new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher);
                SynchronizationContext.SetSynchronizationContext(syncCtx);

                syncCtx.Post(async _ =>
                {
                    try
                    {
                        var viewer = new PdfViewer();
                        viewer.Measure(new Size(800, 600));
                        viewer.Arrange(new Rect(0, 0, 800, 600));
                        viewer.UpdateLayout();

                        await viewer.LoadPdfAsync(pdfPath).ConfigureAwait(true);
                        viewer.PageCount.Should().Be(2);
                        viewer.CurrentPageIndex.Should().Be(0);

                        // Deleting PDF on disk must succeed while open in PdfViewer.
                        File.Delete(pdfPath);
                        File.Exists(pdfPath).Should().BeFalse();

                        viewer.NextPage().Should().BeTrue();
                        viewer.CurrentPageIndex.Should().Be(1);
                        viewer.NextPage().Should().BeFalse();

                        viewer.PreviousPage().Should().BeTrue();
                        viewer.CurrentPageIndex.Should().Be(0);

                        double initialZoom = viewer.CurrentZoom;
                        viewer.ZoomIn();
                        viewer.CurrentZoom.Should().BeGreaterThan(initialZoom);
                        viewer.RotateClockwise();
                        viewer.RotationDegrees.Should().Be(90);

                        viewer.Clear();
                        viewer.PageCount.Should().Be(0);
                        tcs.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                    }
                }, null);

                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        thread.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
    }

    private static void WriteSolidWebpFile(string path, int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Webp, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static void WriteTwoFrameAnimatedWebp(string path, int width, int height)
    {
        byte[] frame1Chunk = EncodeLosslessWebpPayload(width, height, SKColors.Red, out string tag1);
        byte[] frame2Chunk = EncodeLosslessWebpPayload(width, height, SKColors.Lime, out string tag2);

        using var body = new MemoryStream();
        // VP8X chunk (10 bytes payload, flags = 0x02 animation)
        WriteChunkHeader(body, "VP8X", 10);
        byte[] vp8xPayload = new byte[10];
        vp8xPayload[0] = 0x02;
        uint wM1 = (uint)(width - 1);
        uint hM1 = (uint)(height - 1);
        vp8xPayload[4] = (byte)(wM1 & 0xFF);
        vp8xPayload[5] = (byte)((wM1 >> 8) & 0xFF);
        vp8xPayload[6] = (byte)((wM1 >> 16) & 0xFF);
        vp8xPayload[7] = (byte)(hM1 & 0xFF);
        vp8xPayload[8] = (byte)((hM1 >> 8) & 0xFF);
        vp8xPayload[9] = (byte)((hM1 >> 16) & 0xFF);
        body.Write(vp8xPayload);

        // ANIM chunk (6 bytes: BGRA bg + uint16 loopCount = 0 infinite)
        WriteChunkHeader(body, "ANIM", 6);
        body.Write([0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

        WriteAnmfFrame(body, width, height, durationMs: 120, tag1, frame1Chunk);
        WriteAnmfFrame(body, width, height, durationMs: 150, tag2, frame2Chunk);

        byte[] bodyBytes = body.ToArray();
        using var riff = new FileStream(path, FileMode.Create, FileAccess.Write);
        riff.Write("RIFF"u8);
        Span<byte> sizeBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, (uint)(4 + bodyBytes.Length));
        riff.Write(sizeBuf);
        riff.Write("WEBP"u8);
        riff.Write(bodyBytes);
    }

    private static byte[] EncodeLosslessWebpPayload(int width, int height, SKColor color, out string chunkTag)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Webp, 100);
        byte[] riff = data.ToArray();
        // Skip 12-byte RIFF+WEBP header and 4-byte chunk fourcc + 4-byte length -> locate bitstream chunk
        int pos = 12;
        while (pos + 8 <= riff.Length)
        {
            string tag = Encoding.ASCII.GetString(riff, pos, 4);
            int chunkLen = BinaryPrimitives.ReadInt32LittleEndian(riff.AsSpan(pos + 4, 4));
            if (tag is "VP8 " or "VP8L")
            {
                chunkTag = tag;
                return riff.AsSpan(pos + 8, chunkLen).ToArray();
            }

            pos += 8 + chunkLen + (chunkLen & 1);
        }

        throw new InvalidOperationException("Could not find VP8/VP8L payload in encoded WebP.");
    }

    private static void WriteAnmfFrame(
        Stream target,
        int width,
        int height,
        int durationMs,
        string bitstreamTag,
        byte[] bitstreamPayload)
    {
        int subChunkTotal = 8 + bitstreamPayload.Length + (bitstreamPayload.Length & 1);
        int anmfPayloadSize = 16 + subChunkTotal;
        WriteChunkHeader(target, "ANMF", anmfPayloadSize);

        Span<byte> header = stackalloc byte[16];
        header.Clear();
        // FrameWidth - 1 (3 bytes @ offset 6), FrameHeight - 1 (3 bytes @ offset 9)
        uint wm1 = (uint)(width - 1);
        uint hm1 = (uint)(height - 1);
        header[6] = (byte)(wm1 & 0xFF);
        header[7] = (byte)((wm1 >> 8) & 0xFF);
        header[8] = (byte)((wm1 >> 16) & 0xFF);
        header[9] = (byte)(hm1 & 0xFF);
        header[10] = (byte)((hm1 >> 8) & 0xFF);
        header[11] = (byte)((hm1 >> 16) & 0xFF);
        // Duration (3 bytes @ offset 12)
        header[12] = (byte)(durationMs & 0xFF);
        header[13] = (byte)((durationMs >> 8) & 0xFF);
        header[14] = (byte)((durationMs >> 16) & 0xFF);
        header[15] = 0x02; // Blending: do not blend / replace
        target.Write(header);

        WriteChunkHeader(target, bitstreamTag, bitstreamPayload.Length);
        target.Write(bitstreamPayload);
        if ((bitstreamPayload.Length & 1) != 0)
        {
            target.WriteByte(0);
        }
    }

    private static void WriteChunkHeader(Stream target, string tag, int length)
    {
        target.Write(Encoding.ASCII.GetBytes(tag));
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBytes, (uint)length);
        target.Write(lenBytes);
    }

    private static void WriteMinimalTwoPagePdf(string path)
    {
        var sb = new StringBuilder();
        var offsets = new List<int>();
        void AddObj(string objBody)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(objBody);
        }

        sb.Append("%PDF-1.4\n");
        AddObj("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        AddObj("2 0 obj\n<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>\nendobj\n");
        AddObj("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] >>\nendobj\n");
        AddObj("4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 250 180] >>\nendobj\n");
        int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int off in offsets)
        {
            sb.Append(off.ToString("D10")).Append(" 00000 n \n");
        }

        sb.Append("trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }
}
