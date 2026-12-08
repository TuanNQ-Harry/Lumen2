using System.Diagnostics;
using System.IO;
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
    private const string DocumentProgId = "Lumen2.MediaPlayer.Document";
    private const string PlaylistProgId = "Lumen2.MediaPlayer.Playlist";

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
            RegisterProgId(DocumentProgId, "Lumen2 PDF Document", openCommand, iconPath);
            RegisterProgId(PlaylistProgId, "Lumen2 Playlist File", openCommand, iconPath);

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

            foreach (var ext in SupportedExtensions.Document)
            {
                RegisterExtension(ext, DocumentProgId, fileAssocs);
            }

            foreach (var ext in SupportedExtensions.Playlist)
            {
                RegisterExtension(ext, PlaylistProgId, fileAssocs);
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

    /// <summary>Registers SupportedTypes under HKCU\Software\Classes\Applications for the running executable.</summary>
    public static void RegisterApplicationEntry(string? executablePath = null)
    {
        var exePath = string.IsNullOrWhiteSpace(executablePath) ? Environment.ProcessPath : executablePath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return;
        }

        using var classesRoot = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        RegisterApplicationEntryCore(exePath, classesRoot);
    }

    /// <summary>Registers all Lumen2 file associations and opens Windows Default Apps when Windows UserChoice overrides any extension.</summary>
    public static AssociationStatusSummary RegisterAndOpenDefaultApps(bool openSettingsIfOverridden = true)
    {
        var registered = RegisterAll();
        if (registered)
        {
            RegisterApplicationEntry();
        }

        var status = GetAssociationStatus();
        if (openSettingsIfOverridden && status.OverriddenByUserChoiceCount > 0)
        {
            OpenDefaultAppsSettings();
        }

        return status;
    }

    /// <summary>Inspects HKCU Explorer UserChoice and Software\Classes defaults for all supported media extensions.</summary>
    public static AssociationStatusSummary GetAssociationStatus() =>
        GetAssociationStatusCore(Registry.CurrentUser);

    /// <summary>Opens Windows Default Apps settings so the user can apply Lumen2 across UserChoice-protected extensions in one click.</summary>
    public static bool OpenDefaultAppsSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:defaultapps?registeredAppUser=Lumen2",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "ms-settings:defaultapps",
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    internal static AssociationStatusSummary GetAssociationStatusCore(RegistryKey hkcuRoot)
    {
        ArgumentNullException.ThrowIfNull(hkcuRoot);

        var total = 0;
        var defaultCount = 0;
        var overriddenCount = 0;

        foreach (var ext in SupportedExtensions.All)
        {
            total++;
            var expectedProgId = GetProgIdForExtension(ext);
            using var userChoiceKey = hkcuRoot.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}\UserChoice");
            var userChoiceProgId = (userChoiceKey?.GetValue("ProgId") ?? userChoiceKey?.GetValue("ProgID")) as string;

            if (!string.IsNullOrWhiteSpace(userChoiceProgId))
            {
                if (string.Equals(userChoiceProgId, expectedProgId, StringComparison.OrdinalIgnoreCase))
                {
                    defaultCount++;
                }
                else
                {
                    overriddenCount++;
                }

                continue;
            }

            using var classKey = hkcuRoot.OpenSubKey($@"Software\Classes\{ext}");
            var classProgId = classKey?.GetValue(null) as string;
            if (string.Equals(classProgId, expectedProgId, StringComparison.OrdinalIgnoreCase))
            {
                defaultCount++;
            }
        }

        return new AssociationStatusSummary(total, defaultCount, overriddenCount);
    }

    internal static string GetProgIdForExtension(string ext) =>
        SupportedExtensions.Playlist.Contains(ext)
            ? PlaylistProgId
            : SupportedExtensions.GetMediaType(ext) switch
            {
                MediaType.Audio => AudioProgId,
                MediaType.Image => ImageProgId,
                MediaType.Document => DocumentProgId,
                _ => VideoProgId
            };

    internal static void RegisterApplicationEntryCore(string exePath, RegistryKey classesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        ArgumentNullException.ThrowIfNull(classesRoot);

        var exeName = Path.GetFileName(exePath);
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return;
        }

        using var appKey = classesRoot.CreateSubKey($@"Applications\{exeName}");
        appKey.SetValue("FriendlyAppName", AppDisplayName);

        using (var cmdKey = appKey.CreateSubKey(@"shell\open\command"))
        {
            cmdKey.SetValue(null, $"\"{exePath}\" \"%1\"");
        }

        using var supportedTypes = appKey.CreateSubKey("SupportedTypes");
        foreach (var ext in SupportedExtensions.All.Concat(SupportedExtensions.Playlist))
        {
            supportedTypes.SetValue(ext, string.Empty);
        }
    }

    internal static void RegisterExtensionCore(
        string ext,
        string progId,
        RegistryKey classesRoot,
        RegistryKey fileAssocs)
    {
        fileAssocs.SetValue(ext, progId);

        using var extRootKey = classesRoot.CreateSubKey(ext);
        extRootKey.SetValue(null, progId);

        using var openWithKey = extRootKey.CreateSubKey("OpenWithProgids");
        openWithKey.SetValue(progId, Array.Empty<byte>(), RegistryValueKind.None);
    }

    private static void RegisterExtension(string ext, string progId, RegistryKey fileAssocs)
    {
        using var classesRoot = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        RegisterExtensionCore(ext, progId, classesRoot, fileAssocs);
    }
}

/// <summary>Summary of Windows HKCU file association coverage for Lumen2 supported extensions.</summary>
public sealed record AssociationStatusSummary(int TotalCount, int DefaultCount, int OverriddenByUserChoiceCount);
