using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using FluentAssertions;
using Lumen2.Playback;
using Lumen2.Playback.Interop;

namespace Lumen2.Tests.Playback;

public sealed class MpvPlayerTests
{
    [Fact]
    public void MpvEnums_MatchUpstreamLibMpvValues()
    {
        ((int)MpvFormat.None).Should().Be(0);
        ((int)MpvFormat.String).Should().Be(1);
        ((int)MpvFormat.OsdString).Should().Be(2);
        ((int)MpvFormat.Flag).Should().Be(3);
        ((int)MpvFormat.Int64).Should().Be(4);
        ((int)MpvFormat.Double).Should().Be(5);
        ((int)MpvFormat.Node).Should().Be(6);
        ((int)MpvFormat.NodeArray).Should().Be(7);
        ((int)MpvFormat.NodeMap).Should().Be(8);
        ((int)MpvFormat.ByteArray).Should().Be(9);

        ((int)MpvEventId.None).Should().Be(0);
        ((int)MpvEventId.Shutdown).Should().Be(1);
        ((int)MpvEventId.LogMessage).Should().Be(2);
        ((int)MpvEventId.GetPropertyReply).Should().Be(3);
        ((int)MpvEventId.SetPropertyReply).Should().Be(4);
        ((int)MpvEventId.CommandReply).Should().Be(5);
        ((int)MpvEventId.StartFile).Should().Be(6);
        ((int)MpvEventId.EndFile).Should().Be(7);
        ((int)MpvEventId.FileLoaded).Should().Be(8);
        ((int)MpvEventId.Idle).Should().Be(11);
        ((int)MpvEventId.Seek).Should().Be(20);
        ((int)MpvEventId.PlaybackRestart).Should().Be(21);
        ((int)MpvEventId.PropertyChange).Should().Be(22);

        ((int)MpvEndFileReason.Eof).Should().Be(0);
        ((int)MpvEndFileReason.Stop).Should().Be(2);
        ((int)MpvEndFileReason.Quit).Should().Be(3);
        ((int)MpvEndFileReason.Error).Should().Be(4);
        ((int)MpvEndFileReason.Redirect).Should().Be(5);

        ((int)MpvError.Success).Should().Be(0);
        ((int)MpvError.EventQueueFull).Should().Be(-1);
        ((int)MpvError.NoMemory).Should().Be(-2);
        ((int)MpvError.Uninitialized).Should().Be(-3);
        ((int)MpvError.InvalidParameter).Should().Be(-4);
        ((int)MpvError.OptionNotFound).Should().Be(-5);
        ((int)MpvError.OptionFormat).Should().Be(-6);
        ((int)MpvError.OptionError).Should().Be(-7);
        ((int)MpvError.PropertyNotFound).Should().Be(-8);
        ((int)MpvError.PropertyFormat).Should().Be(-9);
        ((int)MpvError.PropertyUnavailable).Should().Be(-10);
        ((int)MpvError.PropertyError).Should().Be(-11);
        ((int)MpvError.Command).Should().Be(-12);
        ((int)MpvError.LoadingFailed).Should().Be(-13);
        ((int)MpvError.AoInitFailed).Should().Be(-14);
        ((int)MpvError.VoInitFailed).Should().Be(-15);
        ((int)MpvError.NothingToPlay).Should().Be(-16);
        ((int)MpvError.UnknownFormat).Should().Be(-17);
        ((int)MpvError.Unsupported).Should().Be(-18);
        ((int)MpvError.NotImplemented).Should().Be(-19);
        ((int)MpvError.Generic).Should().Be(-20);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void FormattingHelpers_AreCultureInvariantUnderCommaDecimalCultures(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var commaCulture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = commaCulture;
            CultureInfo.CurrentUICulture = commaCulture;

            MpvPlayer.FormatDouble(12.5).Should().Be("12.5");
            MpvPlayer.FormatDouble(-0.75).Should().Be("-0.75");
            MpvPlayer.TryParseDoubleInvariant("12.345", out double parsed).Should().BeTrue();
            parsed.Should().Be(12.345);
            MpvPlayer.TryParseDoubleInvariant("12,345", out _).Should().BeFalse();

            MpvPlayer.BuildSeekArgs(5.25).Should().Equal("seek", "5.25", "relative");
            MpvPlayer.BuildSeekArgs(120.75, absolute: true).Should().Equal("seek", "120.75", "absolute");

            string assText = @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Hello world";
            string[] assArgs = MpvPlayer.BuildOsdOverlayAssArgs(1, assText, 1280, 720);
            assArgs.Should().HaveCount(6);
            assArgs.Should().Equal("osd-overlay", "1", "ass-events", assText, "1280", "720");
            assArgs.Should().NotContain(new[] { "id", "format", "data", "res_x", "res_y" });

            string[] clearArgs = MpvPlayer.BuildClearOsdOverlayArgs(1);
            clearArgs.Should().HaveCount(4);
            clearArgs.Should().Equal("osd-overlay", "1", "none", string.Empty);
            clearArgs.Should().NotContain(new[] { "id", "format", "data" });
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void FormattingAndOverlayBuilders_ValidateArguments()
    {
        Action nanFormat = () => MpvPlayer.FormatDouble(double.NaN);
        nanFormat.Should().Throw<ArgumentOutOfRangeException>();

        Action infSeek = () => MpvPlayer.BuildSeekArgs(double.PositiveInfinity);
        infSeek.Should().Throw<ArgumentOutOfRangeException>();

        Action negId = () => MpvPlayer.BuildOsdOverlayAssArgs(-1, "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Hi");
        negId.Should().Throw<ArgumentOutOfRangeException>();

        Action blankAss = () => MpvPlayer.BuildOsdOverlayAssArgs(1, "   ");
        blankAss.Should().Throw<ArgumentException>();

        Action badResX = () => MpvPlayer.BuildOsdOverlayAssArgs(1, "Dialogue: ...", resX: 0, resY: 720);
        badResX.Should().Throw<ArgumentOutOfRangeException>();

        Action badResY = () => MpvPlayer.BuildOsdOverlayAssArgs(1, "Dialogue: ...", resX: 1280, resY: -10);
        badResY.Should().Throw<ArgumentOutOfRangeException>();

        Action negClear = () => MpvPlayer.BuildClearOsdOverlayArgs(-1);
        negClear.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void TryReadFlag_ReadsFourByteIntSafelyAndAvoidsDoubleCastBug()
    {
        MpvPlayer.TryReadFlag(IntPtr.Zero, out bool zeroResult).Should().BeFalse();
        zeroResult.Should().BeFalse();

        IntPtr buffer = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            // Write 1 in low 32 bits and arbitrary non-zero garbage in upper 32 bits.
            // Reading as double would produce a corrupt subnormal/float value instead of true.
            Marshal.WriteInt32(buffer, 0, 1);
            Marshal.WriteInt32(buffer, 4, unchecked((int)0xDEADBEEF));
            MpvPlayer.TryReadFlag(buffer, out bool trueFlag).Should().BeTrue();
            trueFlag.Should().BeTrue();

            // Write 0 in low 32 bits and 1 in upper 32 bits: must still read false.
            Marshal.WriteInt32(buffer, 0, 0);
            Marshal.WriteInt32(buffer, 4, 1);
            MpvPlayer.TryReadFlag(buffer, out bool falseFlag).Should().BeTrue();
            falseFlag.Should().BeFalse();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void TryReadInt64_ReadsFullSixtyFourBitValues()
    {
        MpvPlayer.TryReadInt64(IntPtr.Zero, out long zeroResult).Should().BeFalse();
        zeroResult.Should().Be(0);

        IntPtr buffer = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            const long largeWidth = 5_000_000_123L;
            Marshal.WriteInt64(buffer, largeWidth);
            MpvPlayer.TryReadInt64(buffer, out long readLarge).Should().BeTrue();
            readLarge.Should().Be(largeWidth);

            Marshal.WriteInt64(buffer, 1920L);
            MpvPlayer.TryReadInt64(buffer, out long read1920).Should().BeTrue();
            read1920.Should().Be(1920L);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void TryReadDouble_ReadsFiniteValuesAndRejectsNonFinite()
    {
        MpvPlayer.TryReadDouble(IntPtr.Zero, out double zeroResult).Should().BeFalse();
        zeroResult.Should().Be(0);

        IntPtr buffer = Marshal.AllocHGlobal(sizeof(double));
        try
        {
            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(42.875));
            MpvPlayer.TryReadDouble(buffer, out double finiteValue).Should().BeTrue();
            finiteValue.Should().Be(42.875);

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(double.NaN));
            MpvPlayer.TryReadDouble(buffer, out _).Should().BeFalse();

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(double.PositiveInfinity));
            MpvPlayer.TryReadDouble(buffer, out _).Should().BeFalse();

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(double.NegativeInfinity));
            MpvPlayer.TryReadDouble(buffer, out _).Should().BeFalse();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void DispatchPropertyChange_RoutesTypedEventsAndIgnoresInvalidFormats()
    {
        using var player = new MpvPlayer();

        bool? paused = null;
        double? timePos = null;
        double? duration = null;
        double? volume = null;
        double? speed = null;
        long? width = null;
        long? height = null;

        player.PauseChanged += v => paused = v;
        player.TimePositionChanged += v => timePos = v;
        player.DurationChanged += v => duration = v;
        player.VolumeChanged += v => volume = v;
        player.SpeedChanged += v => speed = v;
        player.VideoWidthChanged += v => width = v;
        player.VideoHeightChanged += v => height = v;

        IntPtr buffer = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            Marshal.WriteInt32(buffer, 1);
            player.DispatchPropertyChange(1, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_FLAG, Data = buffer });
            paused.Should().BeTrue();

            // Format mismatch must be ignored
            Marshal.WriteInt32(buffer, 0);
            player.DispatchPropertyChange(1, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            paused.Should().BeTrue();

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(12.5));
            player.DispatchPropertyChange(2, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            timePos.Should().Be(12.5);

            // Non-finite double must be ignored
            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(double.NaN));
            player.DispatchPropertyChange(2, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            timePos.Should().Be(12.5);

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(90.0));
            player.DispatchPropertyChange(3, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            duration.Should().Be(90.0);

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(85.5));
            player.DispatchPropertyChange(4, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            volume.Should().Be(85.5);

            Marshal.WriteInt64(buffer, BitConverter.DoubleToInt64Bits(1.25));
            player.DispatchPropertyChange(5, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_DOUBLE, Data = buffer });
            speed.Should().Be(1.25);

            Marshal.WriteInt64(buffer, 1920L);
            player.DispatchPropertyChange(6, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_INT64, Data = buffer });
            width.Should().Be(1920L);

            Marshal.WriteInt64(buffer, 1080L);
            player.DispatchPropertyChange(7, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_INT64, Data = buffer });
            height.Should().Be(1080L);

            // MPV_FORMAT_NONE must be ignored without reading Data
            player.DispatchPropertyChange(6, new MpvNative.MpvEventProperty { Format = MpvNative.MPV_FORMAT_NONE, Data = buffer });
            width.Should().Be(1920L);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void UninitializedAndDisposedGuards_BehaveSafely()
    {
        var player = new MpvPlayer();

        player.IsInitialized.Should().BeFalse();
        player.Handle.Should().Be(IntPtr.Zero);
        player.GetPropertyDouble("time-pos").Should().BeNull();
        player.GetPropertyLong("width").Should().BeNull();
        player.GetPropertyBool("pause").Should().BeNull();
        player.GetPropertyString("vo").Should().BeNull();

        Action stopBeforeInit = () => player.Stop();
        stopBeforeInit.Should().Throw<InvalidOperationException>();

        Action overlayBeforeInit = () => player.SetAssOverlay(1, "Dialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,Hi");
        overlayBeforeInit.Should().Throw<InvalidOperationException>();

        player.Dispose();
        player.Dispose(); // idempotent

        Action initAfterDispose = () => player.Initialize(headless: true);
        initAfterDispose.Should().Throw<ObjectDisposedException>();

        Action stopAfterDispose = () => player.Stop();
        stopAfterDispose.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void LiveLibMpv_HeadlessLifecycleOverlaysLoopAndProperties_WorkCleanly()
    {
        File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll"))
            .Should().BeTrue("libmpv-2.dll must be available in test output directory");

        using var player = new MpvPlayer();
        player.Initialize(headless: true);

        player.IsInitialized.Should().BeTrue();
        player.Handle.Should().NotBe(IntPtr.Zero);
        player.GetPropertyString("vo").Should().Be("null");

        Action doubleInit = () => player.Initialize(headless: true);
        doubleInit.Should().Throw<InvalidOperationException>();

        using var pauseChangedEvent = new ManualResetEventSlim(false);
        using var volumeChangedEvent = new ManualResetEventSlim(false);
        using var speedChangedEvent = new ManualResetEventSlim(false);
        bool? observedPause = null;
        double? observedVolume = null;
        double? observedSpeed = null;

        player.PauseChanged += v =>
        {
            observedPause = v;
            if (v)
            {
                pauseChangedEvent.Set();
            }
        };
        player.VolumeChanged += v =>
        {
            observedVolume = v;
            if (Math.Abs(v - 72.5) < 0.01)
            {
                volumeChangedEvent.Set();
            }
        };
        player.SpeedChanged += v =>
        {
            observedSpeed = v;
            if (Math.Abs(v - 1.5) < 0.01)
            {
                speedChangedEvent.Set();
            }
        };

        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            player.TrySetAssOverlay(
                1,
                @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Translated line",
                out MpvError setError).Should().BeTrue();
            setError.Should().Be(MpvError.Success);

            player.TrySetAssOverlay(1, "   ", out MpvError blankClearError).Should().BeTrue();
            blankClearError.Should().Be(MpvError.Success);

            player.TryClearAssOverlay(1, out MpvError clearError).Should().BeTrue();
            clearError.Should().Be(MpvError.Success);

            player.SetAssOverlay(1, @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Translated line");
            player.SetAssOverlay(1, "   "); // whitespace delegates to ClearAssOverlay
            player.ClearAssOverlay(1);

            player.SetLoopFile(true);
            player.GetPropertyString("loop-file").Should().Be("inf");
            player.SetLoopFile(false);
            player.GetPropertyString("loop-file").Should().Be("no");

            player.Pause();
            pauseChangedEvent.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            observedPause.Should().BeTrue();
            player.GetPropertyBool("pause").Should().BeTrue();

            player.SetVolume(72.5);
            volumeChangedEvent.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            observedVolume.Should().BeApproximately(72.5, 0.01);
            player.GetPropertyDouble("volume").Should().BeApproximately(72.5, 0.01);

            player.SetVolume(-10);
            player.GetPropertyDouble("volume").Should().BeApproximately(0.0, 0.01);
            player.SetVolume(250);
            player.GetPropertyDouble("volume").Should().BeApproximately(150.0, 0.01);

            player.SetSpeed(1.5);
            speedChangedEvent.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
            observedSpeed.Should().BeApproximately(1.5, 0.01);
            player.GetPropertyDouble("speed").Should().BeApproximately(1.5, 0.01);

            player.SetSpeed(0.1);
            player.GetPropertyDouble("speed").Should().BeApproximately(0.25, 0.01);
            player.SetSpeed(8.0);
            player.GetPropertyDouble("speed").Should().BeApproximately(4.0, 0.01);

            player.SetPropertyDouble("sub-delay", 0.375);
            player.GetPropertyDouble("sub-delay").Should().BeApproximately(0.375, 0.001);
            player.ApplySubtitleStyle(fontSize: 32, fontName: "Segoe UI", color: "#FFFFFFFF");
            player.GetPropertyDouble("sub-font-size").Should().BeApproximately(32.0, 0.01);

            player.SetABLoop(1.25, 3.75);
            player.GetPropertyDouble("ab-loop-a").Should().BeApproximately(1.25, 0.01);
            player.GetPropertyDouble("ab-loop-b").Should().BeApproximately(3.75, 0.01);
            player.SetABLoop(null, double.NaN);
            player.GetPropertyString("ab-loop-a").Should().Be("no");
            player.GetPropertyString("ab-loop-b").Should().Be("no");

            player.Play();
            player.GetPropertyBool("pause").Should().BeFalse();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        // Verify idempotent & concurrent Dispose does not throw or deadlock.
        Parallel.For(0, 8, _ => player.Dispose());
        player.Dispose();
        player.IsInitialized.Should().BeFalse();
        player.Handle.Should().Be(IntPtr.Zero);
    }

    [Fact]
    public void LiveLibMpv_AnimatedGifPlayback_EmitsVideoDimensionsAndSupportsLoopAndStats()
    {
        string tempGif = Path.Combine(Path.GetTempPath(), $"lumen2_mpv_{Guid.NewGuid():N}.gif");
        WriteMinimal2x2AnimatedGif(tempGif);

        try
        {
            using var player = new MpvPlayer();
            using var fileLoaded = new ManualResetEventSlim(false);
            using var widthReceived = new ManualResetEventSlim(false);
            using var heightReceived = new ManualResetEventSlim(false);
            long? observedWidth = null;
            long? observedHeight = null;

            player.FileLoaded += () => fileLoaded.Set();
            player.VideoWidthChanged += w =>
            {
                if (w > 0)
                {
                    observedWidth = w;
                    widthReceived.Set();
                }
            };
            player.VideoHeightChanged += h =>
            {
                if (h > 0)
                {
                    observedHeight = h;
                    heightReceived.Set();
                }
            };

            player.Initialize(headless: true);
            player.SetLoopFile(true);
            player.LoadFile(tempGif);

            fileLoaded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            widthReceived.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            heightReceived.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            observedWidth.Should().Be(2L);
            observedHeight.Should().Be(2L);

            player.SetAssOverlay(1, @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Live subtitle");
            var stats = new StatsCollector(player).GetStats();
            stats.Should().ContainKeys("Decoder", "HW Decode", "Video", "FPS", "Dropped Frames", "Audio", "Render API");

            player.ClearAssOverlay(1);
            player.Stop();

            File.Delete(tempGif);
            File.Exists(tempGif).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(tempGif))
            {
                File.Delete(tempGif);
            }
        }
    }

    [Fact]
    public void LiveLibMpv_GifvExtensionWithValidContainer_LoadsLoopsAndUnlocksOnStop()
    {
        string tempGifv = Path.Combine(Path.GetTempPath(), $"lumen2_mpv_{Guid.NewGuid():N}.gifv");
        WriteMinimal2x2AnimatedGif(tempGifv);

        try
        {
            using var player = new MpvPlayer();
            using var fileLoaded = new ManualResetEventSlim(false);
            using var widthReceived = new ManualResetEventSlim(false);
            long? observedWidth = null;

            player.FileLoaded += () => fileLoaded.Set();
            player.VideoWidthChanged += w =>
            {
                if (w > 0)
                {
                    observedWidth = w;
                    widthReceived.Set();
                }
            };

            player.Initialize(headless: true);
            player.SetLoopFile(true);
            player.LoadFile(tempGifv);

            fileLoaded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            widthReceived.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            observedWidth.Should().Be(2L);
            player.GetPropertyString("loop-file").Should().Be("inf");

            player.Stop();
            File.Delete(tempGifv);
            File.Exists(tempGifv).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(tempGifv))
            {
                File.Delete(tempGifv);
            }
        }
    }

    [Fact]
    public void LiveLibMpv_LoadSeekAndStop_UnlocksFileImmediately()
    {
        string tempWav = Path.Combine(Path.GetTempPath(), $"lumen2_mpv_{Guid.NewGuid():N}.wav");
        WriteSilentWavFile(tempWav, sampleRate: 16000, durationSeconds: 2);

        try
        {
            using var player = new MpvPlayer();
            using var fileLoaded = new ManualResetEventSlim(false);
            using var seekOccurred = new ManualResetEventSlim(false);
            using var playbackRestarted = new ManualResetEventSlim(false);
            using var fileEnded = new ManualResetEventSlim(false);
            int? endReason = null;

            player.FileLoaded += () => fileLoaded.Set();
            player.SeekOccurred += () => seekOccurred.Set();
            player.PlaybackRestarted += () => playbackRestarted.Set();
            player.FileEnded += (reason, _) =>
            {
                endReason = reason;
                fileEnded.Set();
            };

            player.Initialize(headless: true);
            player.LoadFile(tempWav);
            fileLoaded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            player.SeekTo(0.5);
            seekOccurred.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            playbackRestarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

            player.Stop();
            fileEnded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            endReason.Should().Be((int)MpvEndFileReason.Stop);

            // Windows handle must be released immediately after Stop().
            File.Delete(tempWav);
            File.Exists(tempWav).Should().BeFalse();
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                File.Delete(tempWav);
            }
        }
    }

    [Fact]
    public async Task LiveLibMpv_ConcurrentInitializeAndDispose_NeverDoubleFreesOrCrashes()
    {
        for (int iteration = 0; iteration < 10; iteration++)
        {
            using var startGate = new ManualResetEventSlim(false);
            var player = new MpvPlayer();

            Task initA = Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    player.Initialize(headless: true);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                }
            });

            Task initB = Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    player.Initialize(headless: true);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                }
            });

            Task disposeTask = Task.Run(() =>
            {
                startGate.Wait();
                player.Dispose();
            });

            startGate.Set();
            await Task.WhenAll(initA, initB, disposeTask);
            player.Dispose();

            player.IsInitialized.Should().BeFalse();
            player.Handle.Should().Be(IntPtr.Zero);
        }
    }

    [Fact]
    public async Task LiveLibMpv_ConcurrentDisposeDuringActiveNativeCalls_NeverCrashes()
    {
        for (int iteration = 0; iteration < 5; iteration++)
        {
            var player = new MpvPlayer();
            player.Initialize(headless: true);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            Task[] workers = Enumerable.Range(0, 6).Select(workerId => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        if ((workerId & 1) == 0)
                        {
                            player.TrySetAssOverlay(
                                1,
                                @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Stress line",
                                out _);
                            _ = player.GetPropertyDouble("volume");
                        }
                        else
                        {
                            player.SetAssOverlay(1, @"Dialogue: 0,0:00:00.00,0:00:05.00,Default,,0,0,0,,Stress line");
                            player.ClearAssOverlay(1);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            })).ToArray();

            await Task.Delay(5);
            Task disposeA = Task.Run(player.Dispose);
            Task disposeB = Task.Run(player.Dispose);

            await Task.WhenAll(workers.Concat([disposeA, disposeB]));

            player.IsInitialized.Should().BeFalse();
            player.Handle.Should().Be(IntPtr.Zero);
            player.GetPropertyDouble("volume").Should().BeNull();
            player.TrySetAssOverlay(1, "Dialogue: ...", out MpvError errAfterDispose).Should().BeFalse();
            errAfterDispose.Should().Be(MpvError.Uninitialized);
        }
    }

    [Fact]
    public void LiveLibMpv_DisposeFromEventCallback_CompletesWithoutDeadlock()
    {
        string tempWav = Path.Combine(Path.GetTempPath(), $"lumen2_selfdispose_{Guid.NewGuid():N}.wav");
        WriteSilentWavFile(tempWav, sampleRate: 16000, durationSeconds: 1);

        try
        {
            var player = new MpvPlayer();
            using var callbackCompleted = new ManualResetEventSlim(false);
            bool disposedInsideCallback = false;

            player.FileLoaded += () =>
            {
                player.Dispose();
                disposedInsideCallback = true;
                callbackCompleted.Set();
            };

            player.Initialize(headless: true);
            player.LoadFile(tempWav);

            callbackCompleted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            disposedInsideCallback.Should().BeTrue();
            player.IsInitialized.Should().BeFalse();
            player.Handle.Should().Be(IntPtr.Zero);

            // Second external Dispose remains safe and idempotent.
            player.Dispose();

            // Verify StopCore inside Dispose released the media file handle.
            SpinWait.SpinUntil(() =>
            {
                try
                {
                    if (File.Exists(tempWav))
                    {
                        File.Delete(tempWav);
                    }
                    return !File.Exists(tempWav);
                }
                catch (IOException)
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(2)).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(tempWav))
            {
                File.Delete(tempWav);
            }
        }
    }

    [Fact]
    public void LiveLibMpv_InstrumentalTrackIsSelectedThenRemovedAndOriginalRestored()
    {
        var root = Directory.CreateTempSubdirectory("lumen-bgm-");
        try
        {
            string source = Path.Combine(root.FullName, "original.wav");
            string stem = Path.Combine(root.FullName, "clean instrumental.wav");
            WriteSilentWavFile(source, 16000, 8);
            WriteSilentWavFile(stem, 16000, 8);
            using var loaded = new ManualResetEventSlim();
            using var player = new MpvPlayer();
            player.TryAddAndSelectExternalAudioTrack(stem, out _).Should().BeFalse();
            player.FileLoaded += loaded.Set;
            player.Initialize(headless: true);
            player.LoadFile(source);
            loaded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            long original = player.GetCurrentAudioTrackId();
            original.Should().BePositive();
            player.TryAddAndSelectExternalAudioTrack(stem, out long added).Should().BeTrue();
            added.Should().BePositive().And.NotBe(original);
            player.GetCurrentAudioTrackId().Should().Be(added);
            player.RemoveExternalAudioAndRestore(added, original);
            player.GetCurrentAudioTrackId().Should().Be(original);
            player.GetMediaTracks().Should().NotContain(t => t.Type == "audio" && t.Id == added);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void VideoTransformTrackEnumerationAndAudioFilter_WorkInHeadlessMpv()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lumen2_tracks_{Guid.NewGuid():N}.wav");
        WriteSilentWavFile(path, sampleRate: 16_000, durationSeconds: 2);
        try
        {
            using var player = new MpvPlayer();
            player.Initialize(windowHandle: 0, headless: true);

            player.SetVideoRotate(450); // wraps cleanly to 90
            player.GetPropertyLong("video-rotate").Should().Be(90);

            player.SetVideoPanscan(0.75);
            player.GetPropertyDouble("panscan").Should().BeApproximately(0.75, 0.01);

            player.SetDialogueNormalize(true);
            player.SetDialogueNormalize(false);

            player.AdjustSubtitleDelay(0.4);
            player.AdjustAudioDelay(-0.3);
            player.ResetDelays();
            player.GetSubtitleDelay().Should().BeApproximately(0.0, 0.01);
            player.GetAudioDelay().Should().BeApproximately(0.0, 0.01);

            player.LoadFile(path);
            SpinWait.SpinUntil(() => player.GetMediaTracks().Any(t => string.Equals(t.Type, "audio", StringComparison.OrdinalIgnoreCase) && t.IsSelected), TimeSpan.FromSeconds(5)).Should().BeTrue();
            var tracks = player.GetMediaTracks();
            tracks.Should().Contain(t => string.Equals(t.Type, "audio", StringComparison.OrdinalIgnoreCase) && t.IsSelected);

            player.SelectAudioTrack(0);
            player.SelectSubtitleTrack(0);
            player.Stop();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void LiveLibMpv_EofWithKeepOpen_FiresFileEndedEofAndAutoplaysNextFile()
    {
        string clip1 = Path.Combine(Path.GetTempPath(), $"lumen2_eof1_{Guid.NewGuid():N}.wav");
        string clip2 = Path.Combine(Path.GetTempPath(), $"lumen2_eof2_{Guid.NewGuid():N}.wav");
        WriteSilentWavFile(clip1, sampleRate: 16000, durationSeconds: 1);
        WriteSilentWavFile(clip2, sampleRate: 16000, durationSeconds: 1);

        try
        {
            using var player = new MpvPlayer();
            using var file1Ended = new ManualResetEventSlim(false);
            using var file2Loaded = new ManualResetEventSlim(false);
            using var file2Ended = new ManualResetEventSlim(false);
            int loadCount = 0;
            int eofCount = 0;
            int? lastEofReason = null;

            player.FileLoaded += () =>
            {
                if (Interlocked.Increment(ref loadCount) >= 2)
                {
                    file2Loaded.Set();
                }
            };
            player.FileEnded += (reason, _) =>
            {
                if (reason == (int)MpvEndFileReason.Eof)
                {
                    lastEofReason = reason;
                    var count = Interlocked.Increment(ref eofCount);
                    if (count == 1)
                    {
                        file1Ended.Set();
                    }
                    else if (count >= 2)
                    {
                        file2Ended.Set();
                    }
                }
            };

            player.Initialize(headless: true);
            player.SetVolume(0);
            player.LoadFile(clip1);

            file1Ended.Wait(TimeSpan.FromSeconds(8)).Should().BeTrue();
            lastEofReason.Should().Be((int)MpvEndFileReason.Eof);

            // Transitioning directly after keep-open EOF pause must load and play clip2 to its own EOF.
            player.LoadFile(clip2);
            player.Play();

            file2Loaded.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            file2Ended.Wait(TimeSpan.FromSeconds(8)).Should().BeTrue();
            eofCount.Should().Be(2);

            player.Stop();
        }
        finally
        {
            if (File.Exists(clip1))
            {
                File.Delete(clip1);
            }

            if (File.Exists(clip2))
            {
                File.Delete(clip2);
            }
        }
    }

    private static void WriteSilentWavFile(string path, int sampleRate, int durationSeconds)
    {
        int dataSize = sampleRate * durationSeconds * 2; // 16-bit mono PCM
        byte[] wav = new byte[44 + dataSize];

        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataSize);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataSize);

        File.WriteAllBytes(path, wav);
    }

    private static void WriteMinimal2x2AnimatedGif(string path)
    {
        byte[] gif =
        [
            // Header: GIF89a
            (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a',
            // Logical screen descriptor: 2x2, 2-color GCT
            0x02, 0x00, 0x02, 0x00, 0x80, 0x00, 0x00,
            // Global Color Table: black, white
            0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF,
            // Netscape 2.0 loop extension
            0x21, 0xFF, 0x0B,
            (byte)'N', (byte)'E', (byte)'T', (byte)'S', (byte)'C', (byte)'A', (byte)'P', (byte)'E',
            (byte)'2', (byte)'.', (byte)'0',
            0x03, 0x01, 0x00, 0x00, 0x00,
            // Frame 1 GCE (500 ms delay)
            0x21, 0xF9, 0x04, 0x00, 0x32, 0x00, 0x00, 0x00,
            // Frame 1 image descriptor (2x2) + LZW image data
            0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00,
            0x02, 0x02, 0x84, 0x51, 0x00,
            // Frame 2 GCE (500 ms delay)
            0x21, 0xF9, 0x04, 0x00, 0x32, 0x00, 0x00, 0x00,
            // Frame 2 image descriptor (2x2) + LZW image data
            0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00,
            0x02, 0x02, 0x84, 0x51, 0x00,
            // Trailer
            0x3B,
        ];

        File.WriteAllBytes(path, gif);
    }
}
