using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Lumen2.App.Helpers;

/// <summary>WPF image loading helpers producing thread-safe frozen BitmapSources with SkiaSharp fallback.</summary>
public static class ImageHelper
{
    /// <summary>Loads an image from disk as a frozen BitmapSource (EXIF-auto-oriented) without holding a file lock.</summary>
    public static BitmapSource? LoadBitmap(string? path, int decodePixelWidth = 0, int maxEdgePixels = 0)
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

            return LoadBitmapFromStream(stream, decodePixelWidth, maxEdgePixels);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Loads an encoded image buffer (PNG/JPEG/WebP/GIF/etc.) into a frozen BitmapSource.</summary>
    public static BitmapSource? LoadBitmapFromBytes(byte[]? encodedBytes, int decodePixelWidth = 0, int maxEdgePixels = 0)
    {
        if (encodedBytes is null || encodedBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            return LoadBitmapFromStream(ms, decodePixelWidth, maxEdgePixels);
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

    private static BitmapSource? LoadBitmapFromStream(Stream stream, int decodePixelWidth, int maxEdgePixels)
    {
        BitmapSource? wicBitmap = TryDecodeWithWic(stream, decodePixelWidth, maxEdgePixels);
        if (wicBitmap is not null)
        {
            return wicBitmap;
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return TryDecodeWithSkiaSharp(stream, decodePixelWidth, maxEdgePixels);
    }

    private static BitmapSource? TryDecodeWithWic(Stream stream, int decodePixelWidth, int maxEdgePixels)
    {
        try
        {
            bool checkExif = MayCarryExifOrientation(stream);
            bool needHeaderDimensions = decodePixelWidth <= 0 && maxEdgePixels > 0;

            int orientation = 1;
            int origWidth = 0;
            int origHeight = 0;
            if (checkExif || needHeaderDimensions)
            {
                (orientation, origWidth, origHeight) = InspectWicHeader(stream, checkExif);
            }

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
            else if (maxEdgePixels > 0 && Math.Max(origWidth, origHeight) > maxEdgePixels)
            {
                if (origWidth >= origHeight)
                {
                    bitmap.DecodePixelWidth = maxEdgePixels;
                }
                else
                {
                    bitmap.DecodePixelHeight = maxEdgePixels;
                }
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

    private static bool MayCarryExifOrientation(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return true;
        }

        long start = stream.Position;
        Span<byte> header = stackalloc byte[12];
        int read = stream.Read(header);
        stream.Position = start;

        if (read >= 4)
        {
            // PNG (89 50 4E 47) and ICO (00 00 01 00) do not use APP1 EXIF orientation in WIC.
            if ((header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47) ||
                (header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00))
            {
                return false;
            }
        }

        if (read >= 3 && header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46)
        {
            // GIF
            return false;
        }

        if (read >= 2 && header[0] == 0x42 && header[1] == 0x4D)
        {
            // BMP
            return false;
        }

        if (read >= 12 &&
            header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
            header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
        {
            // WebP RIFF....WEBP
            return false;
        }

        return true;
    }

    private static BitmapSource? TryDecodeWithSkiaSharp(Stream stream, int decodePixelWidth, int maxEdgePixels)
    {
        try
        {
            using var managed = new SKManagedStream(stream, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            {
                return null;
            }

            int desiredWidth = 0;
            int desiredHeight = 0;
            if (decodePixelWidth > 0 && decodePixelWidth < codec.Info.Width)
            {
                desiredWidth = decodePixelWidth;
                desiredHeight = Math.Max(1, (int)Math.Round(codec.Info.Height * ((double)decodePixelWidth / codec.Info.Width)));
            }
            else if (decodePixelWidth <= 0 && maxEdgePixels > 0 && Math.Max(codec.Info.Width, codec.Info.Height) > maxEdgePixels)
            {
                double scale = (double)maxEdgePixels / Math.Max(codec.Info.Width, codec.Info.Height);
                desiredWidth = Math.Clamp((int)Math.Round(codec.Info.Width * scale), 1, maxEdgePixels);
                desiredHeight = Math.Clamp((int)Math.Round(codec.Info.Height * scale), 1, maxEdgePixels);
            }

            var targetInfo = new SKImageInfo(
                codec.Info.Width,
                codec.Info.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul);

            if (desiredWidth > 0 && desiredWidth < codec.Info.Width)
            {
                var scaledSize = codec.GetScaledDimensions((float)desiredWidth / codec.Info.Width);
                if (scaledSize.Width > 0 && scaledSize.Height > 0 && scaledSize.Width < codec.Info.Width)
                {
                    targetInfo = new SKImageInfo(
                        scaledSize.Width,
                        scaledSize.Height,
                        SKColorType.Bgra8888,
                        SKAlphaType.Premul);
                }
            }

            var decoded = new SKBitmap(targetInfo);
            try
            {
                var result = codec.GetPixels(targetInfo, decoded.GetPixels());
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput) &&
                    targetInfo.Width != codec.Info.Width)
                {
                    decoded.Dispose();
                    targetInfo = new SKImageInfo(
                        codec.Info.Width,
                        codec.Info.Height,
                        SKColorType.Bgra8888,
                        SKAlphaType.Premul);
                    decoded = new SKBitmap(targetInfo);
                    result = codec.GetPixels(targetInfo, decoded.GetPixels());
                }

                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    return null;
                }

                SKBitmap finalBitmap = decoded;
                SKBitmap? resized = null;
                try
                {
                    if (desiredWidth > 0 && (desiredWidth < decoded.Width || desiredHeight < decoded.Height))
                    {
                        var scaledInfo = new SKImageInfo(desiredWidth, desiredHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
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
            finally
            {
                decoded.Dispose();
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static (int Orientation, int Width, int Height) InspectWicHeader(Stream stream, bool readExif)
    {
        try
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
            {
                return (1, 0, 0);
            }

            var frame = decoder.Frames[0];
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            int orientation = 1;

            if (readExif && frame.Metadata is BitmapMetadata metadata)
            {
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
                        orientation = u16;
                        break;
                    }

                    if (raw is short i16 && i16 is >= 1 and <= 8)
                    {
                        orientation = i16;
                        break;
                    }

                    if (raw is int i32 && i32 is >= 1 and <= 8)
                    {
                        orientation = i32;
                        break;
                    }
                }
            }

            return (orientation, width, height);
        }
        catch
        {
            // Non-EXIF or unsupported metadata containers default cleanly to orientation 1.
            return (1, 0, 0);
        }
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
