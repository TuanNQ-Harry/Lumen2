using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;
using FluentAssertions;
using Lumen2.App.Input;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;
using Lumen2.Translation;
using SkiaSharp;

namespace Lumen2.Tests.Translation;

public sealed class HardsubOcrTests
{
    [Fact]
    public void SubtitleTextCleaner_DropsLatinSourceCjkBlipsButKeepsChineseSourceText()
    {
        var cues = new[]
        {
            new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "大"),
            new TranslatedCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "中"),
            new TranslatedCue(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), "Hello world")
        };

        SubtitleTextCleaner.FilterAndNormalizeCues(cues, "en", "vi").Select(c => c.EnglishText)
            .Should().Equal("Hello world");
        SubtitleTextCleaner.FilterAndNormalizeCues(cues[..1], "zh", "en")
            .Should().ContainSingle().Which.EnglishText.Should().Be("大");
    }

    [Fact]
    public void SortAndJoinFrameBlocks_ClustersRowsBeforeLeftToRightSort()
    {
        string text = HardsubOcrTranslator.AssembleSubtitleWithConfidence(
        [
            new OcrDetectedBlock(0.20f, 0.30f, 0.42f, 0.50f, "were", 0.98f),
            new OcrDetectedBlock(0.18f, 0.28f, 0.08f, 0.18f, "this", 0.98f),
            new OcrDetectedBlock(0.21f, 0.31f, 0.20f, 0.40f, "village", 0.98f),
            new OcrDetectedBlock(0.19f, 0.29f, 0.54f, 0.66f, "cursed.", 0.98f),
            new OcrDetectedBlock(0.58f, 0.68f, 0.45f, 0.53f, "were", 0.98f),
            new OcrDetectedBlock(0.56f, 0.66f, 0.10f, 0.20f, "this", 0.98f),
            new OcrDetectedBlock(0.59f, 0.69f, 0.22f, 0.42f, "village", 0.98f),
            new OcrDetectedBlock(0.57f, 0.67f, 0.57f, 0.69f, "cursed.", 0.98f)
        ]).Text;

        text.Should().Be("this village were cursed. this village were cursed.");
    }

    [Fact]
    public void CoalesceCues_CollapsesScreenshotDuplicatesAndScrambledFrames()
    {
        string[] lines =
        [
            "Over a hundred years ago,",
            "this village were all cursed.",
            "this village the women in were allcursed.",
            "this village in were all Icursed.",
            "this village cursed. were",
            "die the moment virginity. their",
            "They'll die the moment virginity. their",
            "Virgmnitt. die the lose their",
            "die the moment virginity. their",
            "by receiving Only re yang pu inside, essence",
            "esscnicinnsidee Only by pure yang essence"
        ];
        var observations = lines.Select((line, index) =>
            new OcrFrameObservation(TimeSpan.FromSeconds(index * 0.7), line, 0.92f)).ToArray();

        IReadOnlyList<TranslatedCue> cues = HardsubOcrTranslator.CoalesceFrameObservations(
            observations, TimeSpan.FromSeconds(0.5));

        cues.Should().HaveCountLessThanOrEqualTo(4);
        cues.Select(c => c.EnglishText).Should().NotContain(x => x.Contains("Virgmnitt", StringComparison.OrdinalIgnoreCase));
        cues.Select(c => c.EnglishText).Should().NotContain(x => x.Contains("esscnicinnsidee", StringComparison.OrdinalIgnoreCase));
        cues.Should().Contain(c => c.EnglishText.Contains("They'll", StringComparison.Ordinal));
        cues.Should().Contain(c => c.EnglishText.Contains("yang", StringComparison.OrdinalIgnoreCase) &&
            c.EnglishText.Contains("essence", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CoalesceCues_DoesNotMergeUnrelatedSentencesWithShortSubsequenceTokens()
    {
        var observations = new[]
        {
            new OcrFrameObservation(TimeSpan.Zero, "The man waited for another train.", 0.92f),
            new OcrFrameObservation(TimeSpan.FromSeconds(0.7), "Together they stood near the door.", 0.92f)
        };

        HardsubOcrTranslator.CoalesceFrameObservations(observations, TimeSpan.FromSeconds(0.5))
            .Should().HaveCount(2);
    }

    [Fact]
    public void CoalesceCues_CollapsesGenericFuzzyDuplicates()
    {
        var observations = new[]
        {
            new OcrFrameObservation(TimeSpan.Zero, "The captain opened the locked gate.", 0.92f),
            new OcrFrameObservation(TimeSpan.FromSeconds(0.7), "captain locked gate.", 0.92f),
            new OcrFrameObservation(TimeSpan.FromSeconds(1.4), "The captian opend the locked gate.", 0.92f)
        };

        HardsubOcrTranslator.CoalesceFrameObservations(observations, TimeSpan.FromSeconds(0.5))
            .Should().ContainSingle();
    }

    [Fact]
    public void SelectSubtitleCropBand_PicksStrongBandAndFallsBackOnLowConfidence()
    {
        FfmpegSubtitleFrameExtractor.SelectSubtitleCropBand([(0.48, 0.9), (0.78, 0.2)]).TopFraction.Should().BeInRange(0.40, 0.60);
        FfmpegSubtitleFrameExtractor.SelectSubtitleCropBand([(0.48, 0.01)]).Should().Be((0.62, 0.34));
        HardsubOcrTranslator.IsLikelyWatermarkText("TG:@duanjiugou").Should().BeTrue();
        HardsubOcrTranslator.IsPersistentRepeatedText(
        [
            (TimeSpan.Zero, 0.9f, 0.2f, "TG duanjiugou"),
            (TimeSpan.FromSeconds(1), 0.91f, 0.21f, "TG duanjiugou"),
            (TimeSpan.FromSeconds(12), 0.9f, 0.2f, "TG duanjiugou"),
            (TimeSpan.FromSeconds(14), 0.9f, 0.2f, "TG duanjiugou")
        ]).Should().BeTrue();
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    public void FfmpegSubtitleFrameExtractor_BuildArgumentsAndSliceFrames_FormatCleanly(string cultureName)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUi = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            IReadOnlyList<string> hwArgs = FfmpegSubtitleFrameExtractor.BuildArguments(
                @"C:\media\clip.mp4",
                TimeSpan.FromSeconds(12.5),
                TimeSpan.FromSeconds(8.25),
                fps: 2.5,
                useHardwareDecode: true);

            hwArgs.Should().ContainInOrder("-hwaccel", "d3d11va", "-ss", "12.5", "-t", "8.25", "-i", @"C:\media\clip.mp4", "-an");
            hwArgs.Should().Contain(a => a.Contains("fps=2.5,crop=iw:ih*0.34:0:ih*0.62,scale=w=640:h=288:force_original_aspect_ratio=decrease,pad=640:288:(ow-iw)/2:(oh-ih)/2", StringComparison.Ordinal));
            FfmpegSubtitleFrameExtractor.TargetFrameWidth.Should().Be(640);
            FfmpegSubtitleFrameExtractor.TargetFrameHeight.Should().Be(288);
            FfmpegSubtitleFrameExtractor.DefaultSampleFps.Should().Be(1.0);
            hwArgs.Should().ContainInOrder("-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1");

            IReadOnlyList<string> swArgs = FfmpegSubtitleFrameExtractor.BuildArguments(
                @"C:\media\clip.mp4",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(5),
                useHardwareDecode: false);
            swArgs.Should().NotContain("-hwaccel");

            int frameBytes = 4 * 4 * 4;
            byte[] raw = new byte[frameBytes * 2 + 5];
            raw[frameBytes] = 42;
            IReadOnlyList<VideoSubtitleFrame> frames = FfmpegSubtitleFrameExtractor.SliceRawBgraFrames(
                raw,
                TimeSpan.FromSeconds(10),
                fps: 2.0,
                width: 4,
                height: 4);

            frames.Should().HaveCount(2);
            frames[0].Timestamp.Should().Be(TimeSpan.FromSeconds(10.0));
            frames[1].Timestamp.Should().Be(TimeSpan.FromSeconds(10.5));
            frames[1].BgraPixels[0].Should().Be(42);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public async Task HardsubOcrTranslator_SkipsLowDiffFramesExtendsActiveCueAndCoalescesCleanly()
    {
        byte[] MakeSolidFrame(byte luma, byte saltOffset = 0)
        {
            byte[] px = new byte[40 * 20 * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = (byte)Math.Clamp(luma + (i == saltOffset ? 1 : 0), 0, 255);
                px[i + 1] = luma;
                px[i + 2] = luma;
                px[i + 3] = 255;
            }

            return px;
        }

        // Frame 0 (274.0): bright text -> OCR #1
        // Frame 1 (274.5): slight dark change -> skipped by HighLumaDiff, extends Cue #1 end to 275.0!
        // Frame 2 (275.0): bright text -> OCR #2 returns slightly varying punctuation (coalesces!)
        // Frame 3 (275.5): bright subtitle switches to new sentence -> OCR #3 -> new Cue #2!
        var frames = new[]
        {
            new VideoSubtitleFrame(TimeSpan.FromSeconds(274.0), 40, 20, MakeSolidFrame(210, 0)),
            new VideoSubtitleFrame(TimeSpan.FromSeconds(274.5), 40, 20, MakeSolidFrame(210, 0)),
            new VideoSubtitleFrame(TimeSpan.FromSeconds(275.0), 40, 20, MakeSolidFrame(240, 0)),
            new VideoSubtitleFrame(TimeSpan.FromSeconds(275.5), 40, 20, MakeSolidFrame(185, 0))
        };

        int ocrCalls = 0;
        var extractor = new FakeFrameExtractor(frames);
        await using var translator = new HardsubOcrTranslator(extractor, (frame, _) =>
        {
            ocrCalls++;
            if (frame.Timestamp < TimeSpan.FromSeconds(275.0))
            {
                return ("我靠要是现在出声", 0.99f);
            }

            if (frame.Timestamp == TimeSpan.FromSeconds(275.0))
            {
                return ("我靠，要是现在出声！", 1.0f);
            }

            return ("明月一定会觉得我是个变态", 0.98f);
        });

        OcrChunkExtractionResult res = await translator.ExtractCuesFromChunkAsync(
            "drama.mp4",
            TimeSpan.FromSeconds(274),
            TimeSpan.FromSeconds(8),
            isFinalChunk: false);

        res.HitEndOfMedia.Should().BeFalse();
        ocrCalls.Should().Be(3); // Frame 1 skipped via pixel diff while still extending Cue 1!
        res.Cues.Should().HaveCount(2);
        res.Cues[0].Start.Should().Be(TimeSpan.FromSeconds(274.0));
        res.Cues[0].End.Should().Be(TimeSpan.FromSeconds(276.0));
        res.Cues[0].EnglishText.Should().Be("我靠，要是现在出声！");
        res.Cues[0].RawChineseText.Should().Be("我靠，要是现在出声！");
        res.Cues[1].Start.Should().Be(TimeSpan.FromSeconds(275.5));
        res.Cues[1].End.Should().Be(TimeSpan.FromSeconds(276.5));
        res.Cues[1].EnglishText.Should().Be("明月一定会觉得我是个变态");

        HardsubOcrTranslator.AssembleSubtitleTextFromBlocks(
        [
            (200f, "right here.", 0.99f),
            (100f, "Zachary, stop, my husband is", 0.99f),
            (50f, "17", 0.55f) // rejected tiny numeric background noise
        ]).Should().Be("Zachary, stop, my husband is right here.");

        HardsubOcrTranslator.AssembleSubtitleTextFromBlocks(
        [
            (120f, "还是老老实实", 1.0f),
            (160f, "等她上完厕所", 1.0f)
        ]).Should().Be("还是老老实实等她上完厕所");

        // Empty frame chunk marks EOF cleanly
        var eofExtractor = new FakeFrameExtractor([]);
        await using var eofTranslator = new HardsubOcrTranslator(eofExtractor, (_, _) => (string.Empty, 0f));
        OcrChunkExtractionResult eofRes = await eofTranslator.ExtractCuesFromChunkAsync(
            "drama.mp4", TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(8), isFinalChunk: true);
        eofRes.HitEndOfMedia.Should().BeTrue();
        eofRes.Cues.Should().BeEmpty();
    }

    [Fact]
    public async Task OcrModelManager_SelectsPackVerifiesSha256AndRejectsCorruptDownloads()
    {
        OcrModelManager.SelectPackForLanguage("ko").PackId.Should().Be(OcrModelManager.KoreanPackId);
        OcrModelManager.SelectPackForLanguage("zh").PackId.Should().Be(OcrModelManager.DefaultMultilingualPackId);
        OcrModelManager.SelectPackForLanguage("ja").PackId.Should().Be(OcrModelManager.DefaultMultilingualPackId);

        using var scope = new TempTestScope();
        byte[] fakeDet = Encoding.UTF8.GetBytes("det-payload");
        byte[] fakeCls = Encoding.UTF8.GetBytes("cls-payload");
        byte[] fakeRec = Encoding.UTF8.GetBytes("rec-payload");
        byte[] fakeKeys = Encoding.UTF8.GetBytes("a\nb\n");

        // Korean pack checks rec Sha256 ("cd6e2ea5..."); corrupt payload must fail SHA-256 verification and clean .tmp
        using var badHttp = new HttpClient(new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(fakeDet)
        })));
        var badMgr = new OcrModelManager(scope.RootDir, badHttp, allowBundledFallback: false);
        Func<Task> badAct = () => badMgr.DownloadModelPackAsync("ko");
        await badAct.Should().ThrowAsync<InvalidDataException>();
        Directory.GetFiles(scope.RootDir, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();

        // Multilingual v6 pack succeeds when exact SHA-256 hashes match
        string v6Dir = Path.Combine(scope.RootDir, "v6");
        Directory.CreateDirectory(v6Dir);
        string v5Dir = Path.Combine(scope.RootDir, "v5");
        Directory.CreateDirectory(v5Dir);
        await File.WriteAllBytesAsync(Path.Combine(v6Dir, "PP-OCRv6_det_small.onnx"), fakeDet);
        await File.WriteAllBytesAsync(Path.Combine(v5Dir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"), fakeCls);
        await File.WriteAllBytesAsync(Path.Combine(v6Dir, "PP-OCRv6_rec_small.onnx"), fakeRec);
        await File.WriteAllBytesAsync(Path.Combine(v6Dir, "ppocrv6_small_dict.txt"), fakeKeys);

        var okMgr = new OcrModelManager(scope.RootDir, allowBundledFallback: false);
        okMgr.IsModelPackInstalled("zh").Should().BeTrue();
        okMgr.TryResolveModelSet("zh", out var resolved, out bool usesV6).Should().BeTrue();
        usesV6.Should().BeTrue();
        resolved.RecModelPath.Should().EndWith("PP-OCRv6_rec_small.onnx");
    }

    [Fact]
    public async Task LiveTranslationCoordinator_OcrMode_TranslatesCuesPreservesSourceAndMarksUnknownDurationEof()
    {
        var overlay = new RecordingOverlay();
        var chunkDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int chunkCalls = 0;

        var fakeOcr = new DelegateOcrChunkExtractor((mediaPath, start, dur, isFinal, _) =>
        {
            chunkCalls++;
            if (start >= TimeSpan.FromSeconds(8))
            {
                return Task.FromResult(new OcrChunkExtractionResult([], HitEndOfMedia: true));
            }

            IReadOnlyList<TranslatedCue> cues =
            [
                new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "我靠要是现在出声", "我靠要是现在出声")
            ];
            chunkDone.TrySetResult();
            return Task.FromResult(new OcrChunkExtractionResult(cues, HitEndOfMedia: false));
        });

        var stage2 = new DelegateTextTranslator("FakeLLM", (lines, src, tgt, ctx, _, _) =>
        {
            src.Should().Be("zh");
            tgt.Should().Be("en");
            return Task.FromResult<IReadOnlyList<string>>(
                lines.Select(l => l.Contains("出声") ? "Damn, if I make a sound right now!" : l).ToArray());
        });

        IReadOnlyList<TranslatedCue>? publishedCues = null;
        await using var coord = new LiveTranslationCoordinator(
            fakeOcr,
            overlay,
            new LiveTranslationOptions
            {
                SourceLanguage = "zh",
                TargetLanguage = "en",
                Stage1IsNativeTranscript = true,
                LookaheadBuffer = TimeSpan.FromSeconds(10)
            },
            ownsOcrExtractor: true,
            textTranslator: stage2,
            ownsTextTranslator: true);
        coord.CuesUpdated += cues => publishedCues = cues;

        coord.ActiveRuntime.Should().Be(WhisperActiveRuntime.OcrOnnx);
        await coord.StartAsync("hardsub.mp4", TimeSpan.FromSeconds(1));
        await Task.WhenAny(chunkDone.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        await Task.Delay(80);
        coord.OnPositionChanged(TimeSpan.FromSeconds(2));

        publishedCues.Should().ContainSingle();
        publishedCues![0].EnglishText.Should().Be("Damn, if I make a sound right now!");
        publishedCues[0].RawChineseText.Should().Be("我靠要是现在出声");
        overlay.AssCalls.Should().Contain(s => s.Contains("make a sound", StringComparison.Ordinal));
        chunkCalls.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task RoutingContextMenuAndSettings_ExposeAndWireBurnedSubtitleOcrModeCleanly()
    {
        // Routing check: BurnedSubtitleOcr activates Stage-2 for ZH->EN without needing Whisper translation,
        // and skips redundant Stage-2 when source == target.
        var ocrZhToEn = new AppConfig
        {
            TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "en"
        };
        var routeEn = WhisperLiveTranslationSessionFactory.ResolveTranslationRouting(ocrZhToEn);
        routeEn.NeedStage2.Should().BeTrue();
        routeEn.TranslateToEnglish.Should().BeFalse();

        var ocrSame = new AppConfig
        {
            TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr,
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "zh-CN"
        };
        WhisperLiveTranslationSessionFactory.ResolveTranslationRouting(ocrSame).NeedStage2.Should().BeFalse();

        using var scope = new TempTestScope();
        var (mainVm, _, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            TestFixtureFactory.RunOnSta(() =>
            {
                var menu = new ContextMenuHandler(mainVm);
                ContextMenu rootMenu = menu.BuildVideoContextMenu();
                MenuItem liveMenu = rootMenu.Items.OfType<MenuItem>()
                    .Single(m => m.Header?.ToString()?.StartsWith("Live Translation Options", StringComparison.Ordinal) == true);
                MenuItem modeMenu = liveMenu.Items.OfType<MenuItem>()
                    .Single(m => m.Header?.ToString()?.StartsWith("Recognition Source", StringComparison.Ordinal) == true);
                modeMenu.Items.OfType<MenuItem>().Should().HaveCount(2);
            });

            factory.RuntimeToReport = WhisperActiveRuntime.OcrOnnx;
            config.Update(c => c.TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr);
            var video = new PlaylistItem(scope.CreateDummyFile("ocr_drama.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);
            await mainVm.ToggleLiveTranslationAsync();

            mainVm.LiveTranslationStatusText.Should().Be("Translating (OCR)");

            // Also verify SettingsViewModel exposes InputModes & OCR status cleanly
            var fakeOcrMgr = new OcrModelManager(scope.CreateSubDir("ocr"), allowBundledFallback: false);
            using var settingsVm = new SettingsViewModel(config, new WhisperModelManager(scope.CreateSubDir("whisper")), ocrModelManager: fakeOcrMgr);
            settingsVm.InputModes.Should().Contain([TranslationInputMode.SpeechWhisper, TranslationInputMode.BurnedSubtitleOcr]);
            settingsVm.TranslationInputMode.Should().Be(TranslationInputMode.BurnedSubtitleOcr);
            settingsVm.IsOcrInstalled.Should().BeFalse();
            settingsVm.OcrStatusText.Should().Contain("Not downloaded");
        }
    }

    [Fact]
    public async Task RealPPOCRv6Small_LoadsAndRecognizesRenderedChineseSubtitleFrame_IfInstalled()
    {
        var ocrManager = new OcrModelManager();
        if (!ocrManager.IsModelPackInstalled("zh"))
        {
            return;
        }

        const int w = 540;
        const int h = 360;
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(18, 20, 26));
            using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            using var font = new SKFont(typeface, 44);
            using var stroke = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 6, IsAntialias = true };
            using var fill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawText("我靠要是现在出声", 60, 240, font, stroke);
            canvas.DrawText("我靠要是现在出声", 60, 240, font, fill);
        }

        byte[] bytes = new byte[w * h * 4];
        Marshal.Copy(bmp.GetPixels(), bytes, 0, bytes.Length);
        var frame = new VideoSubtitleFrame(TimeSpan.FromSeconds(1), w, h, bytes);

        await using var ocr = HardsubOcrTranslator.FromModelManager(ocrManager, "zh", new FakeFrameExtractor([frame]));
        OcrChunkExtractionResult result = await ocr.ExtractCuesFromChunkAsync(
            "synthetic.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(2), isFinalChunk: true);

        result.HitEndOfMedia.Should().BeFalse();
        result.Cues.Should().ContainSingle();
        result.Cues[0].EnglishText.Should().Contain("出声");
    }

    [Fact]
    public async Task WatermarkLayer1_DropsDomainAndPromoBlocksOnFrame1_IncludingRealOcrDualBandFrame()
    {
        HardsubOcrTranslator.IsLikelyWatermarkText("最新发布地址 CBDJ.TOP").Should().BeTrue();
        HardsubOcrTranslator.IsLikelyWatermarkText("CBDJ.TOP").Should().BeTrue();
        HardsubOcrTranslator.IsLikelyWatermarkText("备用网址: 66dy.com").Should().BeTrue();
        HardsubOcrTranslator.IsLikelyWatermarkText("https://t.me/dramasub99").Should().BeTrue();
        HardsubOcrTranslator.IsLikelyWatermarkText("加微信: sub_vip88").Should().BeTrue();

        HardsubOcrTranslator.IsLikelyWatermarkText("我加你微信吧").Should().BeFalse();
        HardsubOcrTranslator.IsLikelyWatermarkText("我靠要是现在出声").Should().BeFalse();
        HardsubOcrTranslator.IsLikelyWatermarkText("Dr. Smith called at 3.50 pm.").Should().BeFalse();

        byte[] BrightFrame(byte luma)
        {
            byte[] px = new byte[40 * 20 * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = luma;
                px[i + 1] = luma;
                px[i + 2] = luma;
                px[i + 3] = 255;
            }
            return px;
        }

        IReadOnlyList<OcrDetectedBlock> MakeBlocks(string promo, string dialogue) =>
        [
            new(0.05f, 0.14f, 0.05f, 0.55f, promo, 0.99f),
            new(0.72f, 0.84f, 0.25f, 0.75f, dialogue, 0.99f)
        ];

        var fakeExtractor = new FakeFrameExtractor([
            new VideoSubtitleFrame(TimeSpan.FromSeconds(1.0), 40, 20, BrightFrame(180)),
            new VideoSubtitleFrame(TimeSpan.FromSeconds(2.0), 40, 20, BrightFrame(230))
        ]);

        await using var fakeOcr = new HardsubOcrTranslator(fakeExtractor, (frame, _) =>
            frame.Timestamp < TimeSpan.FromSeconds(1.5)
                ? MakeBlocks("最新发布地址 CBDJ.TOP", "我靠要是现在出声")
                : MakeBlocks("CBDJ.TOP", "明月一定会觉得我是个变态"));

        OcrChunkExtractionResult res = await fakeOcr.ExtractCuesFromChunkAsync(
            "promo_drama.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(8), isFinalChunk: false);

        res.Cues.Should().HaveCount(2);
        res.Cues[0].EnglishText.Should().Be("我靠要是现在出声");
        res.Cues[1].EnglishText.Should().Be("明月一定会觉得我是个变态");

        // Verify against real PP-OCRv6 Small ONNX inference when installed locally
        var ocrManager = new OcrModelManager();
        if (ocrManager.IsModelPackInstalled("zh"))
        {
            const int w = 540;
            const int h = 360;
            using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(new SKColor(18, 20, 26));
                using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
                using var watermarkFont = new SKFont(typeface, 28);
                using var subFont = new SKFont(typeface, 42);
                using var stroke = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 5, IsAntialias = true };
                using var fill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawText("最新发布地址 CBDJ.TOP", 30, 46, watermarkFont, stroke);
                canvas.DrawText("最新发布地址 CBDJ.TOP", 30, 46, watermarkFont, fill);
                canvas.DrawText("我靠要是现在出声", 60, 260, subFont, stroke);
                canvas.DrawText("我靠要是现在出声", 60, 260, subFont, fill);
            }

            byte[] bytes = new byte[w * h * 4];
            Marshal.Copy(bmp.GetPixels(), bytes, 0, bytes.Length);
            var realFrame = new VideoSubtitleFrame(TimeSpan.FromSeconds(1), w, h, bytes);

            await using var realOcr = HardsubOcrTranslator.FromModelManager(ocrManager, "zh", new FakeFrameExtractor([realFrame]));
            OcrChunkExtractionResult realResult = await realOcr.ExtractCuesFromChunkAsync(
                "real_watermark.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(2), isFinalChunk: true);

            realResult.Cues.Should().ContainSingle();
            realResult.Cues[0].EnglishText.Should().Contain("出声");
            realResult.Cues[0].EnglishText.Should().NotContain("CBDJ").And.NotContain("发布地址");
        }
    }

    [Fact]
    public async Task WatermarkLayer2And3_SuppressesCornerAndPersistentBannersRetroactively_AndResetsPerMedia()
    {
        byte[] BrightFrame(byte luma)
        {
            byte[] px = new byte[40 * 20 * 4];
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i] = luma;
                px[i + 1] = luma;
                px[i + 2] = luma;
                px[i + 3] = 255;
            }
            return px;
        }

        // Frame timeline: corner watermark "XX影院专享" (no URL!) sits in top-left across 3 dialogue switches + 1 silent gap frame
        var timeline = new (double Sec, byte Luma, OcrDetectedBlock[] Blocks)[]
        {
            (0.5, 175, [new(0.05f, 0.12f, 0.04f, 0.24f, "XX影院专享", 0.99f), new(0.72f, 0.84f, 0.30f, 0.70f, "你好", 0.99f)]),
            (1.5, 205, [new(0.05f, 0.12f, 0.04f, 0.24f, "XX影院专享", 0.99f), new(0.72f, 0.84f, 0.30f, 0.70f, "你是谁", 0.99f)]),
            (2.5, 230, [new(0.05f, 0.12f, 0.04f, 0.24f, "XX影院专享", 0.99f), new(0.72f, 0.84f, 0.30f, 0.70f, "快离开这里", 0.99f)]),
            (3.5, 250, [new(0.05f, 0.12f, 0.04f, 0.24f, "XX影院专享", 0.99f)])
        };

        var dynamicExtractor = new DynamicFrameExtractor();
        var map = timeline.ToDictionary(t => t.Sec, t => t.Blocks);
        await using var translator = new HardsubOcrTranslator(dynamicExtractor, (frame, _) => map[frame.Timestamp.TotalSeconds]);

        dynamicExtractor.Frames = timeline
            .Select(t => new VideoSubtitleFrame(TimeSpan.FromSeconds(t.Sec), 40, 20, BrightFrame(t.Luma)))
            .ToArray();

        OcrChunkExtractionResult chunk1 = await translator.ExtractCuesFromChunkAsync(
            "video_a.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(8), isFinalChunk: false);

        // Retroactive chunk filtering removes "XX影院专享" even from Frame 0 and leaves zero cue for the silent watermark frame
        chunk1.Cues.Select(c => c.EnglishText).Should().Equal("你好", "你是谁", "快离开这里");

        // Verify pure centered long-duration banner suppression (>= 12s & >= 10 sightings), and clean reset on video_b.mp4
        var staticMap = new Dictionary<double, OcrDetectedBlock[]>();
        var staticFrames = new List<VideoSubtitleFrame>();
        for (int i = 0; i <= 13; i++)
        {
            double sec = i * 1.0;
            byte luma = (byte)(170 + (i % 4) * 20);
            staticFrames.Add(new VideoSubtitleFrame(TimeSpan.FromSeconds(sec), 40, 20, BrightFrame(luma)));
            staticMap[sec] = [new OcrDetectedBlock(0.15f, 0.22f, 0.35f, 0.65f, "高清无码独家", 0.99f)];
        }

        var staticExtractor = new DynamicFrameExtractor { Frames = staticFrames };
        await using var staticTranslator = new HardsubOcrTranslator(staticExtractor, (frame, _) => staticMap[frame.Timestamp.TotalSeconds]);

        OcrChunkExtractionResult aRes = await staticTranslator.ExtractCuesFromChunkAsync(
            "movie_a.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(15), isFinalChunk: false);
        aRes.Cues.Should().BeEmpty();

        // Switching to a different video resets learned watermarks cleanly
        staticExtractor.Frames = [new VideoSubtitleFrame(TimeSpan.FromSeconds(1.0), 40, 20, BrightFrame(185))];
        staticMap[1.0] = [new OcrDetectedBlock(0.15f, 0.22f, 0.35f, 0.65f, "高清无码独家", 0.99f)];
        OcrChunkExtractionResult bRes = await staticTranslator.ExtractCuesFromChunkAsync(
            "movie_b.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(4), isFinalChunk: true);
        bRes.Cues.Should().ContainSingle();
        bRes.Cues[0].EnglishText.Should().Be("高清无码独家");
    }

    private sealed class FakeFrameExtractor(IReadOnlyList<VideoSubtitleFrame> frames) : IVideoSubtitleFrameExtractor
    {
        public Task<IReadOnlyList<VideoSubtitleFrame>> ExtractFramesAsync(
            string mediaPath, TimeSpan start, TimeSpan duration, double fps = 2.0, CancellationToken ct = default) =>
            Task.FromResult(frames);
    }

    private sealed class DynamicFrameExtractor : IVideoSubtitleFrameExtractor
    {
        public IReadOnlyList<VideoSubtitleFrame> Frames { get; set; } = [];
        public Task<IReadOnlyList<VideoSubtitleFrame>> ExtractFramesAsync(
            string mediaPath, TimeSpan start, TimeSpan duration, double fps = 2.0, CancellationToken ct = default) =>
            Task.FromResult(Frames);
    }

    private sealed class DelegateOcrChunkExtractor(
        Func<string, TimeSpan, TimeSpan, bool, CancellationToken, Task<OcrChunkExtractionResult>> handler) : IOcrChunkExtractor
    {
        public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.OcrOnnx;
        public Task<OcrChunkExtractionResult> ExtractCuesFromChunkAsync(
            string mediaPath, TimeSpan chunkStart, TimeSpan chunkDuration, bool isFinalChunk, CancellationToken ct = default) =>
            handler(mediaPath, chunkStart, chunkDuration, isFinalChunk, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateTextTranslator(
        string name,
        Func<IReadOnlyList<string>, string, string, IReadOnlyList<string>?, string?, CancellationToken, Task<IReadOnlyList<string>>> handler) : ITextTranslator
    {
        public string BackendName => name;
        public Task<IReadOnlyList<string>> TranslateBatchAsync(
            IReadOnlyList<string> lines, string sourceLanguage, string targetLanguage,
            IReadOnlyList<string>? contextLines = null, string? glossaryPrompt = null, CancellationToken ct = default) =>
            handler(lines, sourceLanguage, targetLanguage, contextLines, glossaryPrompt, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingOverlay : ISubtitleOverlayTarget
    {
        public ConcurrentQueue<string> AssCalls { get; } = new();
        public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720) => AssCalls.Enqueue(assEventsData);
        public void ClearAssOverlay(int overlayId) { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
