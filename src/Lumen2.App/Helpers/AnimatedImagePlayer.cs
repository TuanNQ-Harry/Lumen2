using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Lumen2.App.Helpers;

/// <summary>
/// Non-locking, single-frame-buffered animated image player backed by <see cref="SKCodec"/>.
/// Supports animated WebP (RIFF ANIM/ANMF) and multi-frame GIF without requiring external Windows codecs
/// or holding open OS file handles.
/// </summary>
public sealed class AnimatedImagePlayer : IDisposable
{
    private readonly SKData _encodedData;
    private readonly SKCodec _codec;
    private readonly SKCodecFrameInfo[] _frames;
    private readonly SKBitmap _canvasBitmap;
    private readonly SKCanvas _canvas;
    private readonly SKBitmap _frameScratch;
    private SKBitmap? _restoreSnapshot;
    private WriteableBitmap? _reusableOutput;
    private int _currentFrameIndex = -1;
    private int _completedLoops;
    private bool _hasRenderedPrevious;
    private SKCodecAnimationDisposalMethod _previousDisposal = SKCodecAnimationDisposalMethod.Keep;
    private SKRect _previousFrameRect;
    private int _disposed;

    private AnimatedImagePlayer(SKData encodedData, SKCodec codec, SKCodecFrameInfo[] frames)
    {
        _encodedData = encodedData;
        _codec = codec;
        _frames = frames;

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _canvasBitmap = new SKBitmap(info);
        _canvasBitmap.Erase(SKColors.Transparent);
        _canvas = new SKCanvas(_canvasBitmap);
        _frameScratch = new SKBitmap(info);

        PixelWidth = codec.Info.Width;
        PixelHeight = codec.Info.Height;
        RepetitionCount = codec.RepetitionCount;
        ExifOrientation = (int)codec.EncodedOrigin;
    }

    /// <summary>Width of each animation frame in pixels (before EXIF orientation).</summary>
    public int PixelWidth { get; }

    /// <summary>Height of each animation frame in pixels (before EXIF orientation).</summary>
    public int PixelHeight { get; }

    /// <summary>Total frame count in the animated sequence.</summary>
    public int FrameCount => _frames.Length;

    /// <summary>Codec repetition count (<c>-1</c> = infinite, <c>0</c> = play once / infinite per format).</summary>
    public int RepetitionCount { get; }

    /// <summary>EXIF orientation (1..8).</summary>
    public int ExifOrientation { get; }

    /// <summary>Current 0-based frame index.</summary>
    public int CurrentFrameIndex => Math.Max(0, _currentFrameIndex);

    /// <summary>
    /// Attempts to open an animated multi-frame sequence (such as animated WebP or animated GIF) from <paramref name="filePath"/>.
    /// Returns <see langword="null"/> for still images, missing files, or single-frame files.
    /// </summary>
    public static AnimatedImagePlayer? TryCreate(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = ReadAllBytesShared(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        return TryCreateFromBytes(bytes);
    }

    /// <summary>
    /// Attempts to open an animated multi-frame sequence from already-loaded encoded bytes.
    /// Returns <see langword="null"/> for single-frame or unsupported inputs.
    /// </summary>
    public static AnimatedImagePlayer? TryCreateFromBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 12)
        {
            return null;
        }

        SKData? data = null;
        SKCodec? codec = null;
        try
        {
            data = SKData.CreateCopy(bytes);
            codec = SKCodec.Create(data);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 || codec.FrameCount <= 1)
            {
                codec?.Dispose();
                data.Dispose();
                return null;
            }

            var frames = new SKCodecFrameInfo[codec.FrameCount];
            for (int i = 0; i < frames.Length; i++)
            {
                codec.GetFrameInfo(i, out frames[i]);
            }

            var player = new AnimatedImagePlayer(data, codec, frames);
            data = null;
            codec = null;
            return player;
        }
        catch (Exception)
        {
            codec?.Dispose();
            data?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Decodes the next frame in sequence and returns the updated display <see cref="BitmapSource"/>
    /// along with its normalized delay duration, or <see langword="null"/> if finite repetitions finished.
    /// </summary>
    public (BitmapSource Frame, TimeSpan Delay)? MoveNextFrame()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        int nextIndex = _currentFrameIndex + 1;
        if (nextIndex >= _frames.Length)
        {
            if (RepetitionCount > 0 && _completedLoops >= RepetitionCount)
            {
                return null;
            }

            _completedLoops++;
            nextIndex = 0;
        }

        return DecodeAndPresentFrame(nextIndex);
    }

    /// <summary>Rewinds animation state back to frame 0 cleanly.</summary>
    public (BitmapSource Frame, TimeSpan Delay)? ResetToFirstFrame()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        _completedLoops = 0;
        _hasRenderedPrevious = false;
        return DecodeAndPresentFrame(0);
    }

    private (BitmapSource Frame, TimeSpan Delay)? DecodeAndPresentFrame(int index)
    {
        var frameInfo = _frames[index];

        if (!_hasRenderedPrevious || index == 0 || frameInfo.RequiredFrame < 0)
        {
            _canvasBitmap.Erase(SKColors.Transparent);
        }
        else if (_previousDisposal == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
        {
            using var clearPaint = new SKPaint
            {
                BlendMode = SKBlendMode.Src,
                Color = SKColors.Transparent
            };
            _canvas.DrawRect(_previousFrameRect, clearPaint);
        }
        else if (_previousDisposal == SKCodecAnimationDisposalMethod.RestorePrevious && _restoreSnapshot is not null)
        {
            using var replacePaint = new SKPaint { BlendMode = SKBlendMode.Src };
            _canvas.DrawBitmap(_restoreSnapshot, 0, 0, replacePaint);
        }

        if (frameInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
        {
            _restoreSnapshot ??= new SKBitmap(_canvasBitmap.Info);
            using var snapshotCanvas = new SKCanvas(_restoreSnapshot);
            using var copyPaint = new SKPaint { BlendMode = SKBlendMode.Src };
            snapshotCanvas.DrawBitmap(_canvasBitmap, 0, 0, copyPaint);
        }

        _frameScratch.Erase(SKColors.Transparent);
        var opts = new SKCodecOptions(index);
        var result = _codec.GetPixels(_frameScratch.Info, _frameScratch.GetPixels(), opts);
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return null;
        }

        var rect = frameInfo.FrameRect;
        var skRect = rect.Width > 0 && rect.Height > 0
            ? new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom)
            : new SKRect(0, 0, PixelWidth, PixelHeight);

        using var blendPaint = new SKPaint
        {
            BlendMode = frameInfo.AlphaType == SKAlphaType.Opaque ||
                        _frames[index].RequiredFrame < 0
                ? SKBlendMode.Src
                : SKBlendMode.SrcOver
        };
        _canvas.DrawBitmap(_frameScratch, skRect, skRect, blendPaint);
        _canvas.Flush();

        _currentFrameIndex = index;
        _hasRenderedPrevious = true;
        _previousDisposal = frameInfo.DisposalMethod;
        _previousFrameRect = skRect;

        BitmapSource rendered = UpdateReusableOutputBitmap();
        int delayMs = frameInfo.Duration > 0 ? frameInfo.Duration : 100;
        return (rendered, TimeSpan.FromMilliseconds(Math.Max(20, delayMs)));
    }

    private BitmapSource UpdateReusableOutputBitmap()
    {
        if (ExifOrientation is >= 2 and <= 8)
        {
            var frozen = ImageHelper.CreateBitmapFromBgraBuffer(
                _canvasBitmap.GetPixels(),
                PixelWidth,
                PixelHeight,
                _canvasBitmap.RowBytes,
                ExifOrientation);
            return frozen;
        }

        _reusableOutput ??= new WriteableBitmap(PixelWidth, PixelHeight, 96, 96, PixelFormats.Pbgra32, null);
        _reusableOutput.WritePixels(
            new Int32Rect(0, 0, PixelWidth, PixelHeight),
            _canvasBitmap.GetPixels(),
            _canvasBitmap.RowBytes * PixelHeight,
            _canvasBitmap.RowBytes);
        return _reusableOutput;
    }

    private static byte[] ReadAllBytesShared(string filePath)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);

        using var ms = new MemoryStream(fs.Length > 0 && fs.Length <= int.MaxValue ? (int)fs.Length : 4096);
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _restoreSnapshot?.Dispose();
        _frameScratch.Dispose();
        _canvas.Dispose();
        _canvasBitmap.Dispose();
        _codec.Dispose();
        _encodedData.Dispose();
    }
}
