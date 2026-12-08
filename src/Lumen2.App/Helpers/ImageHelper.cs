using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Lumen2.App.Helpers;

/// <summary>WPF image loading helpers producing thread-safe frozen BitmapSources with SkiaSharp fallback.</summary>
public static class ImageHelper
{
    /// <summary>Loads an image from disk as a frozen BitmapSource (EXIF-auto-oriented) without holding a file lock.</summary>
    public static BitmapSource? LoadBitmap(string? path, int decodePixelWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            return LoadBitmapFromStream(stream, decodePixelWidth);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Loads an encoded image buffer (PNG/JPEG/WebP/GIF/etc.) into a frozen BitmapSource.</summary>
    public static BitmapSource? LoadBitmapFromBytes(byte[]? encodedBytes, int decodePixelWidth = 0)
    {
        if (encodedBytes is null || encodedBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            return LoadBitmapFromStream(ms, decodePixelWidth);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static BitmapSource CreateBitmapFromBgraBuffer(
        IntPtr pixelPtr,
        int width,
        int height,
        int rowBytes,
        int exifOrientation = 1)
    {
        var bmp = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Pbgra32,
            palette: null,
            pixelPtr,
            rowBytes * height,
            rowBytes);
        bmp.Freeze();
        return ApplyExifOrientation(bmp, exifOrientation);
    }

    private static BitmapSource? LoadBitmapFromStream(Stream stream, int decodePixelWidth)
    {
        BitmapSource? wicBitmap = TryDecodeWithWic(stream, decodePixelWidth);
        if (wicBitmap is not null)
        {
            return wicBitmap;
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return TryDecodeWithSkiaSharp(stream, decodePixelWidth);
    }

    private static BitmapSource? TryDecodeWithWic(Stream stream, int decodePixelWidth)
    {
        try
        {
            int orientation = ReadExifOrientation(stream);
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodePixelWidth > 0)
            {
                bitmap.DecodePixelWidth = decodePixelWidth;
            }

            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            return ApplyExifOrientation(bitmap, orientation);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapSource? TryDecodeWithSkiaSharp(Stream stream, int decodePixelWidth)
    {
        try
        {
            using var managed = new SKManagedStream(stream, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            {
                return null;
            }

            var srcInfo = new SKImageInfo(
                codec.Info.Width,
                codec.Info.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul);

            using var decoded = new SKBitmap(srcInfo);
            var result = codec.GetPixels(srcInfo, decoded.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return null;
            }

            SKBitmap finalBitmap = decoded;
            SKBitmap? resized = null;
            try
            {
                if (decodePixelWidth > 0 && decodePixelWidth < decoded.Width)
                {
                    int targetH = Math.Max(1, (int)Math.Round(decoded.Height * ((double)decodePixelWidth / decoded.Width)));
                    var scaledInfo = new SKImageInfo(decodePixelWidth, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    resized = decoded.Resize(scaledInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized is not null)
                    {
                        finalBitmap = resized;
                    }
                }

                return CreateBitmapFromBgraBuffer(
                    finalBitmap.GetPixels(),
                    finalBitmap.Width,
                    finalBitmap.Height,
                    finalBitmap.RowBytes,
                    (int)codec.EncodedOrigin);
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int ReadExifOrientation(Stream stream)
    {
        try
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);

            if (decoder.Frames.Count == 0 || decoder.Frames[0].Metadata is not BitmapMetadata metadata)
            {
                return 1;
            }

            foreach (string query in new[]
            {
                "System.Photo.Orientation",
                "/app1/ifd/{ushort=274}",
                "/ifd/{ushort=274}",
            })
            {
                if (!metadata.ContainsQuery(query))
                {
                    continue;
                }

                object? raw = metadata.GetQuery(query);
                if (raw is ushort u16 && u16 is >= 1 and <= 8)
                {
                    return u16;
                }

                if (raw is short i16 && i16 is >= 1 and <= 8)
                {
                    return i16;
                }

                if (raw is int i32 && i32 is >= 1 and <= 8)
                {
                    return i32;
                }
            }
        }
        catch
        {
            // Non-EXIF or unsupported metadata containers default cleanly to orientation 1.
        }

        return 1;
    }

    private static BitmapSource ApplyExifOrientation(BitmapSource source, int orientation)
    {
        System.Windows.Media.Transform? transform = orientation switch
        {
            2 => new System.Windows.Media.ScaleTransform(-1, 1),
            3 => new System.Windows.Media.RotateTransform(180),
            4 => new System.Windows.Media.ScaleTransform(1, -1),
            5 => CreateFlipRotateTransform(270),
            6 => new System.Windows.Media.RotateTransform(90),
            7 => CreateFlipRotateTransform(90),
            8 => new System.Windows.Media.RotateTransform(270),
            _ => null,
        };

        if (transform is null)
        {
            return source;
        }

        transform.Freeze();
        var oriented = new TransformedBitmap(source, transform);
        oriented.Freeze();
        return oriented;
    }

    private static System.Windows.Media.TransformGroup CreateFlipRotateTransform(double rotateDegrees)
    {
        var group = new System.Windows.Media.TransformGroup();
        group.Children.Add(new System.Windows.Media.ScaleTransform(-1, 1));
        group.Children.Add(new System.Windows.Media.RotateTransform(rotateDegrees));
        return group;
    }
}
