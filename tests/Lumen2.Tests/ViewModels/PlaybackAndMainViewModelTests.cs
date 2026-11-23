using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;

namespace Lumen2.Tests.ViewModels;

public sealed class PlaybackAndMainViewModelTests
{
    [Fact]
    public async Task MainViewModel_Startup_PerformsZeroStoreDumpAndPlaylistRemainsEmpty()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            for (var i = 0; i < 25; i++)
            {
                await store.SavePlaybackPositionAsync(
                    Path.Combine(scope.RootDir, $"seeded_{i}.mp4"),
                    10 + i);
            }

            mainVm.Playlist.Model.Count.Should().Be(0);
            mainVm.CurrentMediaItem.Should().BeNull();
            mainVm.IsIdleMode.Should().BeTrue();
            engine.LastLoadedPath.Should().BeNull();
        }
    }

    [Fact]
    public async Task PlaybackViewModel_GifEnablesLoopFile_AndStopClearsLoopAndOverlay()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var gifPath = scope.CreateDummyFile("anim.gif", 64);
            var mp4Path = scope.CreateDummyFile("movie.mp4", 64);

            mainVm.Playback.LoadMedia(gifPath);
            engine.LoopFile.Should().BeTrue();
            mainVm.Playback.IsGifLooping.Should().BeTrue();
            engine.LastLoadedPath.Should().Be(gifPath);

            mainVm.Playback.Stop();
            engine.LoopFile.Should().BeFalse();
            engine.StopCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);
            mainVm.Playback.HasActiveMedia.Should().BeFalse();

            mainVm.Playback.LoadMedia(mp4Path);
            engine.LoopFile.Should().BeFalse();
            mainVm.Playback.IsGifLooping.Should().BeFalse();
        }
    }

    [Fact]
    public async Task ToggleLiveTranslation_StartsCoordinator_ForwardsPositionsAndSeeks_AndTogglesOff()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var videoPath = scope.CreateDummyFile("chinese_talk.mp4", 128);
            var item = new PlaylistItem(videoPath, 128, duration: 120.0);
            mainVm.Playlist.SetItems([item]);

            await mainVm.PlayItemAsync(item);
            await mainVm.ToggleLiveTranslationAsync();

            mainVm.IsLiveTranslationEnabled.Should().BeTrue();
            mainVm.LiveTranslationStatusText.Should().Be("Translating (Vulkan)");
            factory.CreatedSessions.Should().HaveCount(1);

            var session = factory.CreatedSessions[0];
            session.IsRunning.Should().BeTrue();
            session.StartedMediaPath.Should().Be(videoPath);

            engine.EmitPosition(14.5);
            session.ObservedPositions.Should().ContainSingle(p => Math.Abs(p.TotalSeconds - 14.5) < 0.01);

            engine.EmitSeekCompleted(52.0);
            session.SeekedPositions.Should().ContainSingle(p => Math.Abs(p.TotalSeconds - 52.0) < 0.01);

            await mainVm.ToggleLiveTranslationAsync();
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            mainVm.LiveTranslationStatusText.Should().Be("Off");
            session.StopCalls.Should().Be(1);
            session.DisposeCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);
        }
    }

    [Fact]
    public async Task PlayItemSwitch_PhotoSwitch_AndStopPlayback_AllStopActiveTranslationAndClearOverlay()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            factory.RuntimeToReport = WhisperActiveRuntime.Cpu;

            var videoA = new PlaylistItem(scope.CreateDummyFile("videoA.mp4", 128), 128, duration: 90);
            var videoB = new PlaylistItem(scope.CreateDummyFile("videoB.mp4", 128), 128, duration: 90);
            var photo = new PlaylistItem(scope.CreateDummyFile("frame.jpg", 64), 64);
            mainVm.Playlist.SetItems([videoA, videoB, photo]);

            // 1. Start on videoA, enable translation, then switch to videoB
            await mainVm.PlayItemAsync(videoA);
            await mainVm.ToggleLiveTranslationAsync();
            mainVm.LiveTranslationStatusText.Should().Be("Translating (CPU)");
            var session1 = factory.CreatedSessions[0];

            await mainVm.PlayItemAsync(videoB);
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            session1.StopCalls.Should().Be(1);
            session1.DisposeCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);

            // 2. Enable translation on videoB, then switch to photo
            await mainVm.ToggleLiveTranslationAsync();
            var session2 = factory.CreatedSessions[1];

            await mainVm.PlayItemAsync(photo);
            mainVm.IsPhotoMode.Should().BeTrue();
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            session2.StopCalls.Should().Be(1);
            session2.DisposeCalls.Should().Be(1);

            // 3. Switch back to videoA, enable translation, then call StopPlaybackAsync
            await mainVm.PlayItemAsync(videoA);
            await mainVm.ToggleLiveTranslationAsync();
            var session3 = factory.CreatedSessions[2];

            await mainVm.StopPlaybackAsync();
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            mainVm.CurrentMediaItem.Should().BeNull();
            session3.StopCalls.Should().Be(1);
            session3.DisposeCalls.Should().Be(1);
            engine.StopCalls.Should().BeGreaterThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task ToggleLiveTranslation_WhenNoModelInstalled_SetsDisabledAndReasonTooltip()
    {
        using var scope = new TempTestScope();
        var (mainVm, _, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            factory.UnavailableReason = "No Whisper model installed.";
            var video = new PlaylistItem(scope.CreateDummyFile("clip.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);

            await mainVm.ToggleLiveTranslationAsync();

            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            mainVm.LiveTranslationStatusText.Should().Be("No model installed");
            mainVm.LiveTranslationErrorTooltip.Should().Be("No Whisper model installed.");
        }
    }

    [Fact]
    public async Task Dispose_SynchronouslyStopsAndDisposesActiveTranslationBeforeEngineDispose_AndSavesPosition()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (store)
        {
            var videoPath = scope.CreateDummyFile("resume_dispose.mp4", 256);
            var item = new PlaylistItem(videoPath, 256, duration: 120.0);
            mainVm.Playlist.SetItems([item]);

            await mainVm.PlayItemAsync(item);
            await mainVm.ToggleLiveTranslationAsync();
            engine.EmitPosition(37.25);

            var lifecycle = new List<string>();
            var session = factory.CreatedSessions[0];
            session.StopDelay = TimeSpan.FromMilliseconds(35);
            session.LifecycleLog = lifecycle;
            engine.LifecycleLog = lifecycle;

            mainVm.Dispose();

            session.StopCalls.Should().Be(1);
            session.DisposeCalls.Should().Be(1);
            engine.DisposeCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);
            lifecycle.Should().ContainInOrder("session.StopAsync", "session.DisposeAsync", "engine.Dispose");

            var saved = await store.GetEntryAsync(videoPath);
            saved.Should().NotBeNull();
            saved!.LastPosition.Should().BeApproximately(37.25, 0.01);
        }
    }

    [Fact]
    public async Task ToggleLiveTranslation_WhenSessionStartThrows_ClearsSessionAndIgnoresSubsequentEvents()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var videoPath = scope.CreateDummyFile("broken_start.mp4", 128);
            var item = new PlaylistItem(videoPath, 128, duration: 90.0);
            mainVm.Playlist.SetItems([item]);
            await mainVm.PlayItemAsync(item);

            factory.NextStartException = new InvalidOperationException("Vulkan device lost");
            await mainVm.ToggleLiveTranslationAsync();

            var failedSession = factory.CreatedSessions[0];
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            mainVm.LiveTranslationStatusText.Should().Be("Translation Error");
            mainVm.LiveTranslationErrorTooltip.Should().Contain("Vulkan device lost");
            failedSession.StopCalls.Should().Be(1);
            failedSession.DisposeCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);

            engine.EmitPosition(19.4);
            engine.EmitSeekCompleted(42.0);
            config.Update(cfg => cfg.SubFontSize = 54);

            failedSession.ObservedPositions.Should().BeEmpty();
            failedSession.SeekedPositions.Should().BeEmpty();
            failedSession.LastUpdatedOptions.Should().BeNull();
        }
    }

    [Fact]
    public async Task MoveToFavoriteSlotAsync_OnSoleActiveTranslatedVideoAndSolePhoto_AwaitsStopBeforeIoAndResetsUi()
    {
        using var scope = new TempTestScope();
        var favDir = scope.CreateSubDir("FavSolo");
        var (mainVm, engine, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            config.Update(cfg => cfg.FavoriteFolders[0] = favDir);

            // Part A: Sole active video with running translation session awaits stop BEFORE moving file on disk
            var videoPath = scope.CreateDummyFile("sole_video.mp4", 128);
            var videoItem = new PlaylistItem(videoPath, 128, duration: 60.0);
            mainVm.Playlist.SetItems([videoItem]);
            await mainVm.PlayItemAsync(videoItem);
            await mainVm.ToggleLiveTranslationAsync();

            var fileStillPresentDuringStop = false;
            var session = factory.CreatedSessions[0];
            session.OnBeforeStop = async () =>
            {
                await Task.Delay(40);
                fileStillPresentDuringStop = File.Exists(videoPath);
            };

            var movedVideo = await mainVm.Playlist.MoveToFavoriteSlotAsync(1);
            movedVideo.Should().BeTrue();
            fileStillPresentDuringStop.Should().BeTrue("playback and translation teardown must complete before file move");
            session.StopCalls.Should().Be(1);
            session.DisposeCalls.Should().Be(1);
            engine.StopCalls.Should().Be(1);
            File.Exists(videoPath).Should().BeFalse();
            File.Exists(Path.Combine(favDir, "sole_video.mp4")).Should().BeTrue();
            mainVm.Playlist.Model.Count.Should().Be(0);
            mainVm.CurrentMediaItem.Should().BeNull();
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();

            // Part B: Sole active photo clears IsPhotoMode, fires PhotoCleared, and resets stale status
            var photoClearedCount = 0;
            mainVm.PhotoCleared += () => photoClearedCount++;

            var photoPath = scope.CreateDummyFile("sole_photo.jpg", 64);
            var photoItem = new PlaylistItem(photoPath, 64);
            mainVm.Playlist.SetItems([photoItem]);
            await mainVm.PlayItemAsync(photoItem);
            mainVm.IsPhotoMode.Should().BeTrue();
            mainVm.StatusText.Should().Be("sole_photo.jpg");

            var movedPhoto = await mainVm.Playlist.MoveToFavoriteSlotAsync(1);
            movedPhoto.Should().BeTrue();
            mainVm.Playlist.Model.Count.Should().Be(0);
            mainVm.CurrentMediaItem.Should().BeNull();
            mainVm.IsPhotoMode.Should().BeFalse();
            photoClearedCount.Should().Be(1);
            mainVm.StatusText.Should().StartWith("Moved sole_photo.jpg");

            // Part C: RecyclePathsAsync on sole active item awaits stop before removal and resets UI state
            var photo2Path = Path.Combine(scope.RootDir, "already_unlinked_photo.jpg");
            var photo2 = new PlaylistItem(photo2Path, 64);
            mainVm.Playlist.SetItems([photo2]);
            await mainVm.PlayItemAsync(photo2);
            mainVm.IsPhotoMode.Should().BeTrue();
            mainVm.CurrentMediaItem.Should().Be(photo2);

            var recycledCount = await mainVm.Playlist.RecyclePathsAsync([photo2Path]);
            recycledCount.Should().Be(1);
            mainVm.Playlist.Model.Count.Should().Be(0);
            mainVm.CurrentMediaItem.Should().BeNull();
            mainVm.IsPhotoMode.Should().BeFalse();
            photoClearedCount.Should().Be(2);
            mainVm.StatusText.Should().Be("Recycled already_unlinked_photo.jpg");
        }
    }

    [Fact]
    public void MpvSubtitleOverlayTarget_WhenPlayerUninitializedOrDisposed_NoOpsWithoutThrowing()
    {
        var player = new Lumen2.Playback.MpvPlayer();
        var target = new Lumen2.App.Services.MpvSubtitleOverlayTarget(player);

        var act = () =>
        {
            target.SetAssOverlay(1, "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Test");
            target.ClearAssOverlay(1);
            player.Dispose();
            target.ClearAssOverlay(1);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public async Task PlaybackDurationChanged_AndOpenFolderCache_UpdatePlaylistRowDurationAndSize()
    {
        using var scope = new TempTestScope();
        var mediaDir = scope.CreateSubDir("Library");
        var cachedClip = scope.CreateDummyFile(Path.Combine("Library", "01_cached.mp4"), 2048);
        var uncachedClip = scope.CreateDummyFile(Path.Combine("Library", "02_live.mkv"), 4096);

        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var ticks = File.GetLastWriteTimeUtc(cachedClip).Ticks;
            await store.UpsertMetadataAsync(cachedClip, 2048, ticks, MediaType.Video, 92.0, 1280, 720);

            await mainVm.OpenFolderAsync(mediaDir);

            // Allow background folder metadata hydration task to apply cached length
            for (var attempt = 0; attempt < 30 && mainVm.Playlist.Items.FirstOrDefault(r => r.FilePath == cachedClip)?.DurationText != "01:32"; attempt++)
            {
                await Task.Delay(25);
            }

            var cachedRow = mainVm.Playlist.Items.Single(r => r.FilePath == cachedClip);
            cachedRow.DurationText.Should().Be("01:32");
            cachedRow.SizeText.Should().Be("2.0 KB");

            var liveRow = mainVm.Playlist.Items.Single(r => r.FilePath == uncachedClip);
            liveRow.SizeText.Should().Be("4.0 KB");

            await mainVm.PlayItemAsync(liveRow.Item!);
            engine.EmitDuration(215.0);

            liveRow.DurationText.Should().Be("03:35");

            for (var attempt = 0; attempt < 30; attempt++)
            {
                var entry = await store.GetEntryAsync(uncachedClip);
                if (entry?.Duration is > 214.0)
                {
                    break;
                }

                await Task.Delay(25);
            }

            var persisted = await store.GetEntryAsync(uncachedClip);
            persisted.Should().NotBeNull();
            persisted!.Duration.Should().BeApproximately(215.0, 0.1);
        }
    }

    [Fact]
    public async Task TranslationSessionError_PreservesErrorStatusAndTooltipAndStopsSession()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var videoPath = scope.CreateDummyFile("err_video.mp4", 128);
            var item = new PlaylistItem(videoPath, 128, duration: 90.0);
            mainVm.Playlist.SetItems([item]);
            await mainVm.PlayItemAsync(item);
            await mainVm.ToggleLiveTranslationAsync();

            var session = factory.CreatedSessions[0];
            session.RaiseError(new InvalidOperationException("ffmpeg.exe not found"));

            await Task.Delay(50);

            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            mainVm.LiveTranslationStatusText.Should().Be("Translation Error");
            mainVm.LiveTranslationErrorTooltip.Should().Be("ffmpeg.exe not found");
            session.StopCalls.Should().Be(1);
            session.DisposeCalls.Should().Be(1);
            engine.ClearedOverlayIds.Should().Contain(1);
        }
    }

    [Fact]
    public async Task MiniPlayerToggle_RestoresPriorSidebarAndPlaylistVisibility_AndForwardsSubtitleStyles()
    {
        using var scope = new TempTestScope();
        var (mainVm, _, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            mainVm.Playlist.GroupByFolder.Should().BeFalse();
            mainVm.Playlist.Model.GroupByFolder.Should().BeFalse();

            mainVm.IsSidebarVisible = false;
            mainVm.IsPlaylistVisible = true;

            mainVm.IsMiniPlayer = true;
            mainVm.IsSidebarVisible.Should().BeFalse();
            mainVm.IsPlaylistVisible.Should().BeFalse();

            mainVm.IsMiniPlayer = false;
            mainVm.IsSidebarVisible.Should().BeFalse();
            mainVm.IsPlaylistVisible.Should().BeTrue();

            var videoPath = scope.CreateDummyFile("styled.mp4", 128);
            var item = new PlaylistItem(videoPath, 128, duration: 60.0);
            mainVm.Playlist.SetItems([item]);
            await mainVm.PlayItemAsync(item);
            await mainVm.ToggleLiveTranslationAsync();

            config.Update(cfg =>
            {
                cfg.SubFontSize = 46;
                cfg.SubColor = "#FFFFFF00";
                cfg.SubFontName = "Arial";
            });

            var updated = factory.CreatedSessions[0].LastUpdatedOptions;
            updated.Should().NotBeNull();
            updated!.FontSize.Should().Be(46);
            updated.SubColor.Should().Be("#FFFFFF00");
            updated.SubFontName.Should().Be("Arial");
        }
    }

    [Fact]
    public async Task ToggleLiveTranslation_CancelWhileLoadingModel_CleansUpSessionAndResetsOffState()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var loadingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var createdSession = new FakeLiveTranslationSession();

            var delayedFactory = new AsyncDelayTranslationFactory(async ct =>
            {
                loadingEntered.TrySetResult();
                await releaseLoad.Task;
                return (createdSession, null);
            });

            var playback = new Lumen2.App.ViewModels.PlaybackViewModel(engine, mainVm.ConfigService, uiDispatch: a => a());
            await using var delayedVm = new Lumen2.App.ViewModels.MainViewModel(
                mainVm.ConfigService,
                playback,
                new Lumen2.App.ViewModels.PlaylistViewModel(mainVm.ConfigService, new Lumen2.Services.FileOperationService(), new Lumen2.Services.PlaylistIoService(), store, uiDispatch: a => a()),
                new Lumen2.App.ViewModels.FolderTreeViewModel(),
                new Lumen2.Services.MediaScannerService(),
                scope.Track(new Lumen2.Services.MediaProbeService(store)),
                store,
                scope.Track(new Lumen2.Services.FolderWatcherService()),
                scope.Track(new Lumen2.Services.ThumbnailService(50, scope.CreateSubDir("tcache"))),
                scope.Track(new Lumen2.App.Services.ImageCacheService(scope.Track(new Lumen2.Services.ThumbnailService(50, scope.CreateSubDir("tcache2"))))),
                scope.Track(new Lumen2.Services.PerformanceLogService(Path.Combine(scope.RootDir, "p2.log"))),
                delayedFactory,
                overlayTargetOverride: engine,
                uiDispatch: a => a());

            var video = new PlaylistItem(scope.CreateDummyFile("slow_load.mp4", 64), 64, duration: 30);
            delayedVm.Playlist.SetItems([video]);
            await delayedVm.PlayItemAsync(video);

            var toggleTask = delayedVm.ToggleLiveTranslationAsync();
            await loadingEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            delayedVm.LiveTranslationStatusText.Should().Be("Loading model...");
            delayedVm.IsLiveTranslationEnabled.Should().BeTrue();

            // User cancels by toggling T off while model is still loading on background thread
            await delayedVm.ToggleLiveTranslationAsync();
            delayedVm.IsLiveTranslationEnabled.Should().BeFalse();
            delayedVm.LiveTranslationStatusText.Should().Be("Off");

            // Now model finishes loading cleanly -> must dispose stale session without activating subtitles
            releaseLoad.TrySetResult();
            await toggleTask;

            delayedVm.IsLiveTranslationEnabled.Should().BeFalse();
            delayedVm.LiveTranslationStatusText.Should().Be("Off");
            createdSession.DisposeCalls.Should().Be(1);
        }
    }

    [Fact]
    public async Task KeepTranslationAcrossVideos_RestartsSessionOnVideoSwitch_SyncsAudioTrackChange_AndUpdatesTelemetry()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            config.Update(cfg => cfg.TranslationKeepEnabledAcrossVideos = true);

            var ep1 = new PlaylistItem(scope.CreateDummyFile("ep1.mkv", 128), 128, duration: 90);
            var ep2 = new PlaylistItem(scope.CreateDummyFile("ep2.mkv", 128), 128, duration: 90);
            var still = new PlaylistItem(scope.CreateDummyFile("still.jpg", 64), 64);
            mainVm.Playlist.SetItems([ep1, ep2, still]);

            engine.SimulatedAudioStreamIndex = 1;
            await mainVm.PlayItemAsync(ep1);
            await mainVm.ToggleLiveTranslationAsync();

            mainVm.IsLiveTranslationEnabled.Should().BeTrue();
            factory.CreatedSessions.Should().HaveCount(1);
            factory.CreateRequests[0].Should().Be((1, 1.0));

            // Advancing to episode 2 keeps live translation enabled automatically.
            await mainVm.PlayItemAsync(ep2);
            mainVm.IsLiveTranslationEnabled.Should().BeTrue();
            factory.CreatedSessions.Should().HaveCount(2);
            factory.CreatedSessions[1].StartedMediaPath.Should().Be(ep2.FilePath);
            factory.CreatedSessions[0].DisposeCalls.Should().Be(1);

            // Cycling audio track updates stream index and restarts live translation for the new track.
            engine.SimulatedAudioStreamIndex = 2;
            engine.EmitAudioTrackChanged(2);
            for (var attempt = 0; attempt < 30 && factory.CreatedSessions.Count < 3; attempt++)
            {
                await Task.Delay(20);
            }

            factory.CreatedSessions.Should().HaveCount(3);
            factory.CreateRequests[2].AudioStreamIndex.Should().Be(2);

            var activeSession = factory.CreatedSessions[2];
            activeSession.RaiseMetrics(new LiveTranslationMetrics(
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(30),
                LastChunkElapsedMs: 620,
                CachedSegmentCount: 1,
                CacheHitOnLastSeek: false));
            mainVm.LiveTranslationBadgeTooltip.Should().Contain("00:10-00:30").And.Contain("620 ms");

            config.Update(cfg =>
            {
                cfg.SubPositionTop = true;
                cfg.SubBackgroundBox = true;
            });
            mainVm.Playback.SetSpeed(1.5);

            activeSession.LastUpdatedOptions.Should().NotBeNull();
            activeSession.LastUpdatedOptions!.SubPositionTop.Should().BeTrue();
            activeSession.LastUpdatedOptions.SubBackgroundBox.Should().BeTrue();
            activeSession.LastUpdatedOptions.PlaybackSpeed.Should().BeApproximately(1.5, 0.01);
            activeSession.LastUpdatedOptions.OverlayResX.Should().Be(1280);
            activeSession.LastUpdatedOptions.OverlayResY.Should().Be(720);
            activeSession.LastUpdatedOptions.MaxCharsPerLine.Should().Be(42);

            // Portrait 9:16 video dimensions (e.g. 1080x1880) switch ASS canvas to 720x1280 and MaxCharsPerLine to 30.
            engine.EmitVideoSizeChanged(1080, 1880);
            activeSession.LastUpdatedOptions.OverlayResX.Should().Be(720);
            activeSession.LastUpdatedOptions.OverlayResY.Should().Be(1280);
            activeSession.LastUpdatedOptions.MaxCharsPerLine.Should().Be(30);
            activeSession.LastUpdatedOptions.FontSize.Should().Be(38);

            // Ultra-tall 270:583 phone video dimensions (e.g. 1080x2332) further tighten MaxCharsPerLine to 28.
            engine.EmitVideoSizeChanged(1080, 2332);
            activeSession.LastUpdatedOptions.OverlayResX.Should().Be(720);
            activeSession.LastUpdatedOptions.OverlayResY.Should().Be(1280);
            activeSession.LastUpdatedOptions.MaxCharsPerLine.Should().Be(28);

            // Switching to a still photo disables translation cleanly.
            await mainVm.PlayItemAsync(still);
            mainVm.IsLiveTranslationEnabled.Should().BeFalse();
            activeSession.DisposeCalls.Should().Be(1);
        }
    }

    [Fact]
    public async Task PlaybackNearEnd_ResetsSavedResumePositionToZero()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, _, _, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var videoPath = scope.CreateDummyFile("finished_episode.mp4", 128);
            var item = new PlaylistItem(videoPath, 128, duration: 120.0);
            mainVm.Playlist.SetItems([item]);

            await mainVm.PlayItemAsync(item);
            engine.EmitDuration(120.0);
            engine.EmitPosition(118.0); // Within 5 seconds of EOF

            await mainVm.StopPlaybackAsync();

            var saved = await store.GetEntryAsync(videoPath);
            saved.Should().NotBeNull();
            saved!.LastPosition.Should().Be(0d);
        }
    }

    [Fact]
    public async Task PlaybackTransformsTranscriptDrawerRecentAndSavePlaylist_WorkEndToEnd()
    {
        using var scope = new TempTestScope();
        var (mainVm, engine, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            var clip1 = scope.CreateDummyFile("clip1.mp4", 128);
            var item1 = new PlaylistItem(clip1, 128, duration: 90.0);
            mainVm.Playlist.SetItems([item1]);
            await mainVm.PlayItemAsync(item1);

            mainVm.Playback.RotateVideoCommand.Execute(null);
            engine.LastRotateDegrees.Should().Be(90);
            mainVm.Playback.RotateVideoCommand.Execute(null);
            engine.LastRotateDegrees.Should().Be(180);

            mainVm.Playback.ToggleCropFillCommand.Execute(null);
            engine.LastPanscan.Should().Be(1.0);
            mainVm.Playback.ToggleDialogueNormalizeCommand.Execute(null);
            engine.LastDialogueNormalize.Should().BeTrue();
            config.GetSnapshot().DialogueNormalize.Should().BeTrue();

            mainVm.Playback.ResetDelaysCommand.Execute(null);
            engine.ResetDelaysCalls.Should().Be(1);

            await mainVm.ToggleLiveTranslationAsync();
            var session = factory.CreatedSessions[0];
            session.RaiseCuesUpdated([
                new TranslatedCue(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7), "First translated cue"),
                new TranslatedCue(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(15), "Second translated cue")
            ]);

            mainVm.LiveTranscriptCues.Should().HaveCount(2);
            mainVm.BuildTranscriptPlainText().Should().Contain("[00:04] First translated cue");
            mainVm.SeekToTranscriptCue(TimeSpan.FromSeconds(12));
            engine.SimulatedTimePos.Should().BeApproximately(12.0, 0.01);

            mainVm.AdjustLiveTranslationTimingOffset(200);
            config.GetSnapshot().TranslationTimingOffsetMs.Should().Be(200);
            mainVm.AdjustSubtitleVerticalMargin(40);
            config.GetSnapshot().SubMarginVertical.Should().Be(40);

            var m3uPath = Path.Combine(scope.RootDir, "saved.m3u8");
            mainVm.SavePlaylist(m3uPath);
            File.ReadAllText(m3uPath).Should().Contain("clip1.mp4");

            engine.EmitPosition(25.0);
            await mainVm.StopPlaybackAsync();
            var recent = await mainVm.GetRecentlyPlayedAsync(10);
            recent.Should().Contain(r => string.Equals(r.FilePath, clip1, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class AsyncDelayTranslationFactory(
        Func<CancellationToken, Task<(Lumen2.App.Services.ILiveTranslationSession? Session, string? UnavailableReason)>> creator)
        : Lumen2.App.Services.ILiveTranslationSessionFactory
    {
        public (Lumen2.App.Services.ILiveTranslationSession? Session, string? UnavailableReason) Create(
            AppConfig config,
            ISubtitleOverlayTarget overlayTarget) =>
            throw new NotSupportedException("Should call CreateAsync.");

        public Task<(Lumen2.App.Services.ILiveTranslationSession? Session, string? UnavailableReason)> CreateAsync(
            AppConfig config,
            ISubtitleOverlayTarget overlayTarget,
            CancellationToken ct = default) => creator(ct);
    }
}
