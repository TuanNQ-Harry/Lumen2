using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using Lumen2.App.Input;
using Lumen2.Tests.ViewModels;

namespace Lumen2.Tests.Input;

public sealed class DragDropHandlerTests
{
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

            var fileDropData = new DataObject(DataFormats.FileDrop, new[] { scope.CreateDummyFile("clip.mp4", 64) });
            DragDropHandler.ResolveDragEffect(fileDropData).Should().Be(DragDropEffects.Copy);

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
}
