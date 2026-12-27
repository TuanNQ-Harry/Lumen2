using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using Lumen2.App.Input;
using Lumen2.App.Views;
using Lumen2.Tests.ViewModels;
using IComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Lumen2.Tests.Input;

public sealed class DragDropHandlerTests
{
    [Fact]
    public void ResolveEffect_WithLargeFileDrop_DoesNotNormalizeEveryPath()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var paths = Enumerable.Range(0, 50_000)
                .Select(i => Path.Combine(scope.RootDir, $"clip_{i:D5}.mp4"))
                .ToArray();
            var payload = new DataObject(DataFormats.FileDrop, paths);

            DragDropHandler.ResolveDragEffect(payload).Should().Be(DragDropEffects.Copy);
        });
    }

    [Fact]
    public void DragDropHandler_ResolveEffectAndAttach_HandlesSupportedAndUnsupportedPayloads()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (mainVm, _, _, _, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            var handler = new DragDropHandler(mainVm);

            var border = new Border { AllowDrop = false };
            handler.Attach(border);
            border.AllowDrop.Should().BeTrue();

            var filePath = scope.CreateDummyFile("clip.mp4", 64);
            var fileDropData = new DataObject(DataFormats.FileDrop, new[] { filePath });
            DragDropHandler.ResolveDragEffect(fileDropData).Should().Be(DragDropEffects.Copy);
            DragDropHandler.ResolveDragEffect(fileDropData, DragDropEffects.Link).Should().Be(DragDropEffects.Link);

            var textOnlyData = new DataObject(DataFormats.UnicodeText, "plain text");
            DragDropHandler.ResolveDragEffect(textOnlyData).Should().Be(DragDropEffects.None);
            DragDropHandler.ResolveDragEffect(null).Should().Be(DragDropEffects.None);
        });
    }

    [Fact]
    public async Task DragDropHandler_DropFolderAndSingleFile_ScansAndStartsPlayback()
    {
        using var scope = new TempTestScope();
        var mediaFolder = scope.CreateSubDir("DropMedia");
        var first = scope.CreateDummyFile(Path.Combine("DropMedia", "01_alpha.mp4"), 128);
        var second = scope.CreateDummyFile(Path.Combine("DropMedia", "02_beta.mkv"), 128);

        var (mainVm, engine, _, _, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        var handler = new DragDropHandler(mainVm);

        Task<bool> folderDropTask = null!;
        TestFixtureFactory.RunOnSta(() =>
        {
            var folderPayload = new DataObject(DataFormats.FileDrop, new[] { mediaFolder });
            folderDropTask = handler.HandleFileDropAsync(folderPayload);
        });

        var handledFolder = await folderDropTask;
        handledFolder.Should().BeTrue();
        mainVm.CurrentFolderPath.Should().Be(mediaFolder);
        mainVm.Playlist.Model.Count.Should().Be(2);
        engine.LastLoadedPath.Should().Be(first);

        Task<bool> fileDropTask = null!;
        TestFixtureFactory.RunOnSta(() =>
        {
            var filePayload = new DataObject(DataFormats.FileDrop, new[] { second });
            fileDropTask = handler.HandleFileDropAsync(filePayload);
        });

        var handledFile = await fileDropTask;
        handledFile.Should().BeTrue();
        engine.LastLoadedPath.Should().Be(second);
    }

    [Fact]
    public async Task DragDropHandler_Locate32TextAndFileNameWAndUriFormats_AreAcceptedAndOpenMedia()
    {
        using var scope = new TempTestScope();
        var clip1 = scope.CreateDummyFile("locate one.mp4", 64);
        var clip2 = scope.CreateDummyFile("locate two.mkv", 64);

        var (mainVm, engine, _, _, _) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        var handler = new DragDropHandler(mainVm);

        // 1. Multi-line quoted UnicodeText (Locate32 / indexer text drag)
        Task<bool> textDropTask = null!;
        TestFixtureFactory.RunOnSta(() =>
        {
            var payload = new DataObject();
            payload.SetData(DataFormats.UnicodeText, $"\"{clip1}\"\r\n{clip2}");
            DragDropHandler.ResolveDragEffect(payload).Should().Be(DragDropEffects.Copy);
            textDropTask = handler.HandleFileDropAsync(payload);
        });

        (await textDropTask).Should().BeTrue();
        mainVm.Playlist.Model.Count.Should().Be(2);
        engine.LastLoadedPath.Should().Be(clip1);

        // 2. FileNameW as UTF-16LE null-terminated MemoryStream
        Task<bool> fileNameWTask = null!;
        TestFixtureFactory.RunOnSta(() =>
        {
            var bytes = Encoding.Unicode.GetBytes(clip2 + "\0");
            using var ms = new MemoryStream(bytes);
            var payload = new DataObject();
            payload.SetData("FileNameW", ms);
            DragDropHandler.ResolveDragEffect(payload).Should().Be(DragDropEffects.Copy);
            fileNameWTask = handler.HandleFileDropAsync(payload);
        });

        (await fileNameWTask).Should().BeTrue();
        engine.LastLoadedPath.Should().Be(clip2);

        // 3. file:/// URI list (indexers / Qt drags)
        IReadOnlyList<string> uriPaths = [];
        TestFixtureFactory.RunOnSta(() =>
        {
            var uriLine = new Uri(clip1).AbsoluteUri;
            var payload = new DataObject();
            payload.SetData("text/uri-list", $"# comment\r\n{uriLine}\r\n");
            uriPaths = DragDropHandler.ExtractPaths(payload);
        });

        uriPaths.Should().ContainSingle().Which.Should().Be(clip1);

        // 4. Space-delimited quoted paths & UNC validation
        DragDropHandler.ExtractPaths(new DataObject(DataFormats.UnicodeText, $"\"{clip1}\" \"{clip2}\""))
            .Should().BeEquivalentTo([clip1, clip2]);
        DragDropHandler.LooksLikeFileSystemPath(@"\\fileserver\media\clip.mkv").Should().BeTrue();
        DragDropHandler.LooksLikeFileSystemPath("not a path: hello").Should().BeFalse();
    }

    [Fact]
    public void Win32DropInterop_ShellIdListArray_And_NativeOleDropTarget_WorkOnRealVideoHwnd()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var folder = scope.CreateSubDir("ShellFolder");
            var clip = scope.CreateDummyFile(Path.Combine("ShellFolder", "video_surface_drop.mp4"), 64);

            // Build a genuine Windows CIDA ("Shell IDList Array") payload from real shell PIDLs.
            var parentPidl = ILCreateFromPathW(folder);
            var fullPidl = ILCreateFromPathW(clip);
            try
            {
                parentPidl.Should().NotBe(IntPtr.Zero);
                fullPidl.Should().NotBe(IntPtr.Zero);
                var relPidl = ILFindLastID(fullPidl);
                var parentSize = (int)ILGetSize(parentPidl);
                var relSize = (int)ILGetSize(relPidl);
                var parentBytes = new byte[parentSize];
                var relBytes = new byte[relSize];
                Marshal.Copy(parentPidl, parentBytes, 0, parentSize);
                Marshal.Copy(relPidl, relBytes, 0, relSize);

                using var cidaStream = new MemoryStream();
                using (var bw = new BinaryWriter(cidaStream, Encoding.UTF8, leaveOpen: true))
                {
                    uint headerBytes = 12; // cidl (4) + 2 offsets (8)
                    bw.Write(1u);
                    bw.Write(headerBytes);
                    bw.Write(headerBytes + (uint)parentSize);
                    bw.Write(parentBytes);
                    bw.Write(relBytes);
                }

                cidaStream.Position = 0;
                var cidaData = new DataObject();
                cidaData.SetData("Shell IDList Array", cidaStream);
                DragDropHandler.ExtractPaths(cidaData).Should().ContainSingle().Which.Should().Be(clip);
            }
            finally
            {
                if (fullPidl != IntPtr.Zero) ILFree(fullPidl);
                if (parentPidl != IntPtr.Zero) ILFree(parentPidl);
            }

            string[]? extracted = null;
            var dropTarget = new Win32DropInterop.NativeOleDropTarget(
                static (data, allowed) => DragDropHandler.ResolveDragEffect(data, allowed),
                static data => DragDropHandler.ExtractPaths(data),
                paths => extracted = paths);

            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, clip);
            var comData = (IComDataObject)data;
            uint effect = (uint)(DragDropEffects.Copy | DragDropEffects.Link);
            var pt = new Win32DropInterop.PointL { X = 10, Y = 10 };

            dropTarget.DragEnter(comData, 0, pt, ref effect).Should().Be(0);
            ((DragDropEffects)effect).Should().Be(DragDropEffects.Copy);
            dropTarget.DragOver(0, pt, ref effect).Should().Be(0);
            ((DragDropEffects)effect).Should().Be(DragDropEffects.Copy);
            dropTarget.Drop(comData, 0, pt, ref effect).Should().Be(0);

            extracted.Should().NotBeNull();
            extracted.Should().ContainSingle().Which.Should().Be(clip);

            using var host = new VideoHwndHost();
            host.Width = 100;
            host.Height = 100;
            using var windowContainer = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("TestHost")
            {
                Width = 120,
                Height = 120,
                WindowStyle = 0
            });
            windowContainer.RootVisual = host;
            host.VideoHwnd.Should().NotBe(IntPtr.Zero);
            host.HasRegisteredOleDropTarget.Should().BeTrue();
        });
    }

    [Fact]
    public void Win32DropInterop_ExtractShellIdListPaths_RejectsTruncatedOrUnterminatedPidlsSafely()
    {
        // Truncated PIDL claims cb=100 bytes inside a 14-byte buffer -> must be rejected before native ILCombine.
        byte[] truncatedCida =
        [
            1, 0, 0, 0,   // cidl = 1
            12, 0, 0, 0,  // offset[0] = 12 (parent)
            14, 0, 0, 0,  // offset[1] = 14 (child)
            0, 0,         // valid empty parent terminator
            100, 0, 1, 2  // malformed child cb=100 past end of array
        ];
        Win32DropInterop.HasValidNullTerminatedPidl(truncatedCida, 12).Should().BeTrue();
        Win32DropInterop.HasValidNullTerminatedPidl(truncatedCida, 14).Should().BeFalse();
        Win32DropInterop.ExtractShellIdListPaths(truncatedCida).Should().BeEmpty();

        // Missing null terminator (no 0x0000 after first item)
        byte[] missingTerm = [4, 0, 0xAA, 0xBB];
        Win32DropInterop.HasValidNullTerminatedPidl(missingTerm, 0).Should().BeFalse();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ILGetSize(IntPtr pidl);

    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void ILFree(IntPtr pidl);
}
