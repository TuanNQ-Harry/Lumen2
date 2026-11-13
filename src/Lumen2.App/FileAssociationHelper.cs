using System.Runtime.InteropServices;
using Lumen2.Core.Models;
using Microsoft.Win32;

namespace Lumen2.App;

/// <summary>Registers Lumen2 media file associations under HKCU\Software\Classes.</summary>
public static class FileAssociationHelper
{
    private const string AppDisplayName = "Lumen2 Media Player";
    private const string CapabilitiesKeyPath = @"Software\Lumen2\Capabilities";
    private const string RegisteredAppsPath = @"Software\RegisteredApplications";
    private const string VideoProgId = "Lumen2.MediaPlayer.Video";
    private const string AudioProgId = "Lumen2.MediaPlayer.Audio";
    private const string ImageProgId = "Lumen2.MediaPlayer.Image";

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    /// <summary>Registers ProgIds, OpenWithProgids, and RegisteredApplications entries for the current user.</summary>
    public static bool RegisterAll()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            var openCommand = $"\"{exePath}\" \"%1\"";
            var iconPath = $"\"{exePath}\",0";

            RegisterProgId(VideoProgId, "Lumen2 Video File", openCommand, iconPath);
            RegisterProgId(AudioProgId, "Lumen2 Audio File", openCommand, iconPath);
            RegisterProgId(ImageProgId, "Lumen2 Image File", openCommand, iconPath);

            using var appCap = Registry.CurrentUser.CreateSubKey(CapabilitiesKeyPath);
            appCap.SetValue("ApplicationName", AppDisplayName);
            appCap.SetValue("ApplicationDescription", "Fast GPU-accelerated media player with offline ZH-to-EN live translation.");

            using var fileAssocs = appCap.CreateSubKey("FileAssociations");
            foreach (var ext in SupportedExtensions.Video)
            {
                RegisterExtension(ext, VideoProgId, fileAssocs);
            }

            foreach (var ext in SupportedExtensions.Audio)
            {
                RegisterExtension(ext, AudioProgId, fileAssocs);
            }

            foreach (var ext in SupportedExtensions.Image)
            {
                RegisterExtension(ext, ImageProgId, fileAssocs);
            }

            using var regApps = Registry.CurrentUser.CreateSubKey(RegisteredAppsPath);
            regApps.SetValue("Lumen2", CapabilitiesKeyPath);

            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RegisterProgId(string progId, string friendlyName, string openCommand, string iconPath)
    {
        using var progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}");
        progKey.SetValue(null, friendlyName);

        using var defaultIcon = progKey.CreateSubKey("DefaultIcon");
        defaultIcon.SetValue(null, iconPath);

        using var commandKey = progKey.CreateSubKey(@"shell\open\command");
        commandKey.SetValue(null, openCommand);
    }

    private static void RegisterExtension(string ext, string progId, RegistryKey fileAssocs)
    {
        fileAssocs.SetValue(ext, progId);

        using var extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids");
        extKey.SetValue(progId, Array.Empty<byte>(), RegistryValueKind.None);
    }
}
