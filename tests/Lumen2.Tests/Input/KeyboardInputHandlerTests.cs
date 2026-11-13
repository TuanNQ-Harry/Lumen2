using System.Windows.Controls;
using System.Windows.Input;
using FluentAssertions;
using Lumen2.App.Input;
using Lumen2.Core.Models;
using Lumen2.Tests.ViewModels;

namespace Lumen2.Tests.Input;

public sealed class KeyboardInputHandlerTests
{
    [Fact]
    public async Task HandleKey_T_TogglesLiveTranslation_UnlessTextBoxFocused()
    {
        using var scope = new TempTestScope();
        var (mainVm, _, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var video = new PlaylistItem(scope.CreateDummyFile("video.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);

            var handler = new KeyboardInputHandler(mainVm);

            // Ignored when a TextBox (e.g. search filter) has focus
            handler.HandleKey(Key.T, ModifierKeys.None, isTextInputFocused: true).Should().BeFalse();
            await Task.Delay(30);
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();

            // Pressing T toggles live translation ON
            handler.HandleKey(Key.T, ModifierKeys.None).Should().BeTrue();
            await Task.Delay(50);
            mainVm.IsLiveTranslationEnabled.Should().BeTrue();
            factory.CreatedSessions.Should().HaveCount(1);
        }
    }

    [Fact]
    public async Task HandleKey_NumPadAndDigitKeys_MoveToFavorite_AndCtrlZUndoesMove()
    {
        using var scope = new TempTestScope();
        var (mainVm, _, _, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var fav3 = scope.CreateSubDir("Fav3");
            var fav7 = scope.CreateSubDir("Fav7");
            config.Update(cfg =>
            {
                cfg.FavoriteFolders[2] = fav3; // slot 3 (index 2)
                cfg.FavoriteFolders[6] = fav7; // slot 7 (index 6)
            });

            var fileA = scope.CreateDummyFile(Path.Combine("Src", "a.mp4"), 64);
            var fileB = scope.CreateDummyFile(Path.Combine("Src", "b.mp4"), 64);
            mainVm.Playlist.SetItems([new PlaylistItem(fileA, 64), new PlaylistItem(fileB, 64)]);
            mainVm.Playlist.PlayAt(0);
            await Task.Delay(40);

            var handler = new KeyboardInputHandler(mainVm);

            // NumPad3 moves fileA to slot 3
            handler.HandleKey(Key.NumPad3, ModifierKeys.None).Should().BeTrue();
            await WaitUntilAsync(() => !File.Exists(fileA));
            File.Exists(Path.Combine(fav3, "a.mp4")).Should().BeTrue();

            // D7 moves current (fileB) to slot 7
            handler.HandleKey(Key.D7, ModifierKeys.None).Should().BeTrue();
            await WaitUntilAsync(() => !File.Exists(fileB));
            File.Exists(Path.Combine(fav7, "b.mp4")).Should().BeTrue();

            // Ctrl+Z restores fileB
            handler.HandleKey(Key.Z, ModifierKeys.Control).Should().BeTrue();
            File.Exists(fileB).Should().BeTrue();
            File.Exists(Path.Combine(fav7, "b.mp4")).Should().BeFalse();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
        }

        predicate().Should().BeTrue("async favorite move operation should finish promptly");
    }

    [Fact]
    public async Task HandleKey_Escape_ExitsFullscreenBeforeStoppingPlayback()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var video = new PlaylistItem(scope.CreateDummyFile("vid.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);

            mainVm.IsFullscreen = true;
            var handler = new KeyboardInputHandler(mainVm);

            // First Escape exits fullscreen without stopping playback
            handler.HandleKey(Key.Escape, ModifierKeys.None).Should().BeTrue();
            mainVm.IsFullscreen.Should().BeFalse();
            engine.StopCalls.Should().Be(0);

            // Second Escape stops playback
            handler.HandleKey(Key.Escape, ModifierKeys.None).Should().BeTrue();
            await Task.Delay(50);
            engine.StopCalls.Should().Be(1);
            mainVm.CurrentMediaItem.Should().BeNull();
        }
    }

    [Fact]
    public async Task WindowInteropHandler_AppCommandMediaStop_RoutesThroughMainViewModelStopCommand()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var video = new PlaylistItem(scope.CreateDummyFile("vid.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);
            await mainVm.ToggleLiveTranslationAsync();

            var session = factory.CreatedSessions[0];
            using var interop = new WindowInteropHandler(mainVm);

            var handled = interop.HandleAppCommand(WindowInteropHandler.AppCommandMediaStop);
            handled.Should().BeTrue();

            await Task.Delay(80);
            engine.StopCalls.Should().Be(1);
            session.StopCalls.Should().Be(1);
            session.DisposeCalls.Should().Be(1);
            mainVm.CurrentMediaItem.Should().BeNull();
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            engine.ClearedOverlayIds.Should().Contain(1);
        }
    }

    [Fact]
    public void ContextMenuHandler_BuildsVideoAndPlaylistMenusWithoutRemovedItems()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (mainVm, _, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            using (mainVm)
            using (store)
            {
                var menuBuilder = new ContextMenuHandler(mainVm);
                var videoMenu = menuBuilder.BuildVideoContextMenu();
                var playlistMenu = menuBuilder.BuildPlaylistContextMenu([scope.CreateDummyFile("a.mp4", 32)]);

                var headers = videoMenu.Items.OfType<MenuItem>()
                    .Concat(playlistMenu.Items.OfType<MenuItem>())
                    .Select(m => m.Header?.ToString() ?? string.Empty)
                    .ToList();

                headers.Should().Contain(h => h.Contains("Live", StringComparison.OrdinalIgnoreCase));
                headers.Should().NotContain(h => h.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));
                headers.Should().NotContain(h => h.Contains("Online", StringComparison.OrdinalIgnoreCase));
            }
        });
    }
}
