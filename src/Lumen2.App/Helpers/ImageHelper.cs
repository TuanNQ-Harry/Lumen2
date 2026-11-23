using System.IO;
using System.Windows.Media.Imaging;

namespace Lumen2.App.Helpers;

/// <summary>WPF image loading helpers producing thread-safe frozen BitmapSources.</summary>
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
