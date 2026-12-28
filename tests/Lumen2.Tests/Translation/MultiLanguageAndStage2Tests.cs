using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using FluentAssertions;
using Lumen2.App.Input;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Tests.ViewModels;
using Lumen2.Translation;

namespace Lumen2.Tests.Translation;

public sealed class MultiLanguageAndStage2Tests
{
    [Fact]
    public void TranslationLanguages_CatalogHelpersAndCodes_NormalizeCleanly()
    {
        TranslationLanguages.SourceCatalog.Select(c => c.Code).Should().Contain(["zh", "ja", "ko", "en", "vi", "auto"]);
        TranslationLanguages.TargetCatalog.Select(c => c.Code).Should().Contain(["en", "vi", "zh-CN", "ja", "ko"]);

        TranslationLanguages.NormalizeSourceLanguage("JA").Should().Be("ja");
        TranslationLanguages.NormalizeSourceLanguage("ko").Should().Be("ko");
        TranslationLanguages.NormalizeSourceLanguage(null).Should().Be("zh");
        TranslationLanguages.NormalizeTargetLanguage("VI").Should().Be("vi");
        TranslationLanguages.NormalizeTargetLanguage("").Should().Be("en");

        TranslationLanguages.IsEnglishTarget("en").Should().BeTrue();
        TranslationLanguages.IsEnglishTarget("vi").Should().BeFalse();
        TranslationLanguages.IsLatinScriptTarget("vi").Should().BeTrue();
        TranslationLanguages.IsLatinScriptTarget("ja").Should().BeFalse();
        TranslationLanguages.GetShortBadge("ja").Should().Be("JA");
        TranslationLanguages.GetShortBadge("vi").Should().Be("VI");
        TranslationLanguages.ToWebTranslateLanguageCode("zh").Should().Be("zh-CN");
        TranslationLanguages.ToWebTranslateLanguageCode("vi").Should().Be("vi");
    }

    [Fact]
    public void SubtitleTextCleaner_HandlesJapaneseKoreanAndVietnameseAccentsAndWrapping()
    {
        // 1. Leaked Japanese Kana and Korean Hangul are rejected when targeting English or Vietnamese
        SubtitleTextCleaner.CleanSegmentText("本当にありがとう", null, allowNativeSourceScript: false, "ja", "en")
            .Should().BeNull();
        SubtitleTextCleaner.CleanSegmentText("정말 고마워요", null, allowNativeSourceScript: false, "ko", "vi")
            .Should().BeNull();

        // 2. Stray leaked Kana inside a predominantly Vietnamese line gets stripped cleanly
        SubtitleTextCleaner.CleanSegmentText("Anh ăn cơm chưa ありがとう", null, allowNativeSourceScript: false, "ja", "vi")
            .Should().Be("Anh ăn cơm chưa");

        // 3. Native Stage-1 ASR preserves Japanese/Korean/Chinese while still stripping YouTube spam & bracketed SFX
        SubtitleTextCleaner.CleanSegmentText("先輩、どこ行くの？", null, allowNativeSourceScript: true, "ja", "ja")
            .Should().Be("先輩、どこ行くの？");
        SubtitleTextCleaner.CleanSegmentText("구독과 좋아요 부탁드립니다", null, allowNativeSourceScript: true, "ko", "ko")
            .Should().BeNull();
        SubtitleTextCleaner.CleanSegmentText("[音楽]", null, allowNativeSourceScript: true, "ja", "ja")
            .Should().BeNull();

        // 4. Vietnamese accented sentence-start capitalization works cleanly
        IReadOnlyList<TranslatedCue> normalizedVi = SubtitleTextCleaner.FilterAndNormalizeCues(
            [new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(2), "được rồi, đi thôi.")],
            sourceLanguage: "ko",
            targetLanguage: "vi",
            allowNativeSourceScript: false);
        normalizedVi.Should().ContainSingle(c => c.EnglishText == "Được rồi, đi thôi.");

        // 5. Unspaced Japanese target text wraps evenly instead of staying one long line
        string wrappedJa = SubtitleTextCleaner.WrapEnglishBalanced("本当にありがとうございました。また明日会いましょう。", maxCharsPerLine: 18);
        wrappedJa.Should().Contain(@"\N");
    }

    [Fact]
    public void WhisperChineseTranslator_ResolvesCantoneseForNonLargeModelsAndSanitizesUtf8Glossary()
    {
        WhisperChineseTranslator.ResolveEffectiveWhisperLanguage("ggml-medium-q5_0.bin", "yue").Should().Be("zh");
        WhisperChineseTranslator.ResolveEffectiveWhisperLanguage("ggml-large-v3-q5_0.bin", "yue").Should().Be("yue");
        WhisperChineseTranslator.SanitizeUtf8GlossaryPrompt("  秋雨,\r\n ユミ,   민수 \t").Should().Be("秋雨, ユミ, 민수");
    }

    [Fact]
    public async Task WebNeuralTextTranslator_TranslatesBatchAndFallsBackOnMismatchedNewlines()
    {
        int requests = 0;
        var handler = new StubHttpHandler(async req =>
        {
            requests++;
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            string decoded = Uri.UnescapeDataString(body);
            // Force a newline-merged response on batch of 2, succeeding on individual lines.
            string resultJson = decoded.Contains('\n')
                ? "[[[\"Merged single line\",\"a\",null,null,0]]]"
                : decoded.Contains("First")
                    ? "[[[\"Dòng đầu tiên\",\"First\",null,null,0]]]"
                    : "[[[\"Dòng thứ hai\",\"Second\",null,null,0]]]";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resultJson, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        await using var translator = new WebNeuralTextTranslator(http);

        IReadOnlyList<string> translated = await translator.TranslateBatchAsync(
            ["First line", "Second line"],
            "en",
            "vi");

        translated.Should().Equal("Dòng đầu tiên", "Dòng thứ hai");
        requests.Should().Be(3); // 1 batch + 2 fallback single requests
    }

    [Fact]
    public async Task LlmDialogueTextTranslator_NormalizesOllamaUrlAndTranslatesWithContext()
    {
        Uri? observedUri = null;
        string? observedRequestBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            observedUri = req.RequestUri;
            observedRequestBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            string payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = "[0] Anh đến rồi à?\n[1] Ừ, em đợi lâu chưa?"
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        await using var llm = new LlmDialogueTextTranslator("http://localhost:11434", "qwen2.5:3b", apiKey: null, httpClient: http);

        IReadOnlyList<string> translated = await llm.TranslateBatchAsync(
            ["オッパ、来たの？", "うん、待った？"],
            sourceLanguage: "ja",
            targetLanguage: "vi",
            contextLines: ["Tôi đang ở ngoài cổng rồi."],
            glossaryPrompt: "Yumi, Min-su");

        observedUri!.ToString().Should().Be("http://localhost:11434/v1/chat/completions");
        observedRequestBody.Should().Contain("Japanese").And.Contain("Vietnamese").And.Contain("Yumi, Min-su");
        translated.Should().Equal("Anh đến rồi à?", "Ừ, em đợi lâu chưa?");
    }

    [Fact]
    public async Task SmartResilientTextTranslator_CachesLinesAndFallsBackFromFailingLlmToWeb()
    {
        var llmCalls = 0;
        var webCalls = 0;
        var failingLlm = new DelegateTextTranslator("FakeLLM", (_, _, _, _, _) =>
        {
            llmCalls++;
            throw new HttpRequestException("Ollama offline");
        });
        var okWeb = new DelegateTextTranslator("FakeWeb", (lines, _, _, _, _) =>
        {
            webCalls++;
            return Task.FromResult<IReadOnlyList<string>>(lines.Select(l => $"VI:{l}").ToArray());
        });

        await using var resilient = new SmartResilientTextTranslator(
            SecondaryTranslationBackend.Auto,
            failingLlm,
            okWeb);

        IReadOnlyList<string> first = await resilient.TranslateBatchAsync(["안녕", "잘 가"], "ko", "vi");
        first.Should().Equal("VI:안녕", "VI:잘 가");
        llmCalls.Should().Be(1);
        webCalls.Should().Be(1);

        // Degraded Web fallback results remain eligible for a later multi-line LLM refresh.
        IReadOnlyList<string> second = await resilient.TranslateBatchAsync(["안녕", "잘 가"], "ko", "vi");
        second.Should().Equal("VI:안녕", "VI:잘 가");
        llmCalls.Should().Be(1);
        webCalls.Should().Be(2);
    }

    [Fact]
    public async Task SmartResilientTextTranslator_CoolsDownOn429SetsFallbackWarningAndRecoversAfterCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        int llmCalls = 0;
        var failingThenSuccessfulLlm = new DelegateTextTranslator("FakeLLM", (lines, _, _, _, _) =>
        {
            llmCalls++;
            if (llmCalls == 1)
            {
                throw new HttpRequestException("HTTP 429 daily quota exceeded");
            }

            return Task.FromResult<IReadOnlyList<string>>(lines.Select(l => $"LLM:{l}").ToArray());
        });
        var web = new DelegateTextTranslator("FakeWeb", (lines, _, _, _, _) =>
            Task.FromResult<IReadOnlyList<string>>(lines.Select(l => $"WEB:{l}").ToArray()));

        await using var resilient = new SmartResilientTextTranslator(
            SecondaryTranslationBackend.Auto,
            failingThenSuccessfulLlm,
            web,
            () => now);

        (await resilient.TranslateBatchAsync(["first"], "en", "vi")).Should().Equal("WEB:first");
        resilient.FallbackWarning.Should().Contain("429").And.Contain("Web MT");

        now = now.AddSeconds(1);
        (await resilient.TranslateBatchAsync(["second"], "en", "vi")).Should().Equal("WEB:second");
        llmCalls.Should().Be(1);

        now = now.AddSeconds(120);
        (await resilient.TranslateBatchAsync(["third"], "en", "vi")).Should().Equal("LLM:third");
        llmCalls.Should().Be(2);
        resilient.FallbackWarning.Should().BeNull();
    }

    [Fact]
    public async Task LiveTranslationCoordinator_JapaneseKoreanToVietnameseStreamingAndOfflineFallbackWorkCleanly()
    {
        var chunkDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<TranslatedCue>? lastCues = null;
        string? secondaryStatus = null;

        var extractor = new DummyPcmExtractor();
        var translator = new StaticSegmentTranslator(
            [new TranslatedCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "本当にありがとう", "本当にありがとう")],
            () => chunkDone.TrySetResult());

        var stage2Online = true;
        var textTranslator = new DelegateTextTranslator("Stage2Mock", (lines, src, tgt, _, _) =>
        {
            if (!stage2Online)
            {
                throw new HttpRequestException("Network unavailable");
            }

            src.Should().Be("ja");
            tgt.Should().Be("vi");
            return Task.FromResult<IReadOnlyList<string>>(lines.Select(_ => "Thật sự cảm ơn anh nhiều").ToArray());
        });

        var overlay = new RecordingOverlay();
        var options = new LiveTranslationOptions
        {
            ChunkDuration = TimeSpan.FromSeconds(8),
            ChunkOverlap = TimeSpan.FromSeconds(2),
            LookaheadBuffer = TimeSpan.FromSeconds(16),
            SourceLanguage = "ja",
            TargetLanguage = "vi",
            Stage1IsNativeTranscript = true
        };

        await using var coordinator = new LiveTranslationCoordinator(
            extractor, translator, overlay, options, ownsTranslator: false, textTranslator: textTranslator);
        coordinator.CuesUpdated += cues => { if (cues.Count > 0) lastCues = cues; };
        coordinator.SecondaryStatusChanged += msg => secondaryStatus = msg;

        await coordinator.StartAsync("anime_ep1.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(8));
        await chunkDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(80);

        lastCues.Should().NotBeNull();
        lastCues![0].EnglishText.Should().Be("Thật sự cảm ơn anh nhiều");
        lastCues[0].RawChineseText.Should().Be("本当にありがとう");

        coordinator.OnPositionChanged(TimeSpan.FromSeconds(2));
        overlay.AssCalls.Should().Contain(a => a.Contains("Thật sự cảm ơn anh nhiều"));
        secondaryStatus.Should().BeNull();

        // Also test graceful Stage-2 offline fallback (retains native script instead of throwing!)
        stage2Online = false;
        var chunk2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator2 = new StaticSegmentTranslator(
            [new TranslatedCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "괜찮아?", "괜찮아?")],
            () => chunk2Done.TrySetResult());
        await using var coordinatorOffline = new LiveTranslationCoordinator(
            extractor,
            translator2,
            overlay,
            options with { SourceLanguage = "ko" },
            ownsTranslator: false,
            textTranslator: textTranslator);
        string? offlineWarning = null;
        coordinatorOffline.SecondaryStatusChanged += w => offlineWarning = w;
        await coordinatorOffline.StartAsync("kdrama.mp4", TimeSpan.Zero, TimeSpan.FromSeconds(8));
        await chunk2Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(80);

        offlineWarning.Should().Contain("Stage-2 offline");
        coordinatorOffline.GetBufferedCuesSnapshot().Should().ContainSingle(c => c.EnglishText == "괜찮아?");
    }

    [Fact]
    public void MainViewModelAndSettingsAndContextMenu_ExposeMultiLanguagePairSelection()
    {
        TestFixtureFactory.RunOnSta(() =>
        {
            using var scope = new TempTestScope();
            var (mainVm, _, _, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
            using (mainVm)
            using (store)
            {
                mainVm.LiveTranslationShortPair.Should().Be("ZH\u2192EN");
                mainVm.LiveTranslationButtonLabel.Should().Be("Live Translate (ZH\u2192EN)");

                config.Update(c =>
                {
                    c.TranslationSourceLanguage = "ko";
                    c.TranslationTargetLanguage = "vi";
                });

                mainVm.LiveTranslationShortPair.Should().Be("KO\u2192VI");
                mainVm.LiveTranslationButtonLabel.Should().Be("Live Translate (KO\u2192VI)");

                using var settingsVm = new SettingsViewModel(config, new WhisperModelManager(scope.CreateSubDir("models")));
                settingsVm.SourceLanguages.Should().Contain(l => l.Code == "ja");
                settingsVm.TargetLanguages.Should().Contain(l => l.Code == "vi");
                settingsVm.TranslationSourceLanguage = "ja";
                settingsVm.TranslationTargetLanguage = "vi";
                settingsVm.TranslationGlossaryPrompt = "ユミ, 민수";
                config.GetSnapshot().TranslationGlossaryPrompt.Should().Be("ユミ, 민수");

                var menu = new ContextMenuHandler(mainVm).BuildVideoContextMenu();
                var liveSub = menu.Items.OfType<MenuItem>()
                    .First(m => (m.Header?.ToString() ?? "").Contains("Options", StringComparison.OrdinalIgnoreCase));
                liveSub.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? string.Empty)
                    .Should().Contain(h => h.StartsWith("Input Language", StringComparison.Ordinal))
                    .And.Contain(h => h.StartsWith("Output Language", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public async Task MainViewModel_SecondaryStatusWarning_UpdatesBadgeTooltipAndText()
    {
        using var scope = new TempTestScope();
        var (mainVm, _, factory, config, store) = TestFixtureFactory.CreateMainViewModelGraph(scope);
        await using (mainVm)
        await using (store)
        {
            config.Update(c =>
            {
                c.TranslationSourceLanguage = "ko";
                c.TranslationTargetLanguage = "vi";
            });

            var video = new PlaylistItem(scope.CreateDummyFile("ko_drama.mp4", 64), 64);
            mainVm.Playlist.SetItems([video]);
            await mainVm.PlayItemAsync(video);
            await mainVm.ToggleLiveTranslationAsync();

            var session = factory.CreatedSessions.Last();
            session.RaiseSecondaryStatus("Stage-2 offline (Network unavailable)");
            mainVm.LiveTranslationBadgeTooltip.Should().Contain("Stage-2 offline");
            mainVm.LiveTranslationStatusText.Should().Contain("Fallback");
        }
    }

    [Fact]
    public void WhisperChineseTranslator_NormalizeSpeechSegmentIfQuiet_BoostsQuietVoiceWithoutTouchingSilenceOrNormalSpeech()
    {
        // Pure silence / ambient water below speech floor remains completely untouched
        float[] ambient = Enumerable.Repeat(0.001f, 800).ToArray();
        ReadOnlyMemory<float> ambientOut = WhisperChineseTranslator.NormalizeSpeechSegmentIfQuiet(ambient);
        ambientOut.ToArray().Should().AllBeEquivalentTo(0.001f);

        // Normal speech RMS (~0.08) stays untouched
        float[] normal = Enumerable.Repeat(0.08f, 800).ToArray();
        ReadOnlyMemory<float> normalOut = WhisperChineseTranslator.NormalizeSpeechSegmentIfQuiet(normal);
        normalOut.ToArray().Should().AllBeEquivalentTo(0.08f);

        // Quiet detected speech (~0.015 RMS) gets lifted cleanly without exceeding bounds
        float[] quiet = Enumerable.Repeat(0.015f, 800).ToArray();
        ReadOnlyMemory<float> quietOut = WhisperChineseTranslator.NormalizeSpeechSegmentIfQuiet(quiet);
        quietOut.Span[0].Should().BeGreaterThan(0.04f).And.BeLessThanOrEqualTo(0.85f);
    }

    [Fact]
    public async Task SmartResilientAndRouting_UpgradesIsolatedCacheWithFullLlmBatchAndSupportsEnglishLlmRouting()
    {
        // 1. Default ZH -> EN without LLM endpoint remains 100% local offline
        var offlineCfg = new AppConfig();
        var offlineRoute = WhisperLiveTranslationSessionFactory.ResolveTranslationRouting(offlineCfg);
        offlineRoute.NeedStage2.Should().BeFalse();
        offlineRoute.TranslateToEnglish.Should().BeTrue();

        // 2. ZH -> EN WITH configured LLM endpoint + SmartNativeFirst activates Native ASR -> Stage-2 LLM
        var llmEnCfg = new AppConfig
        {
            TranslationSourceLanguage = "zh",
            TranslationTargetLanguage = "en",
            TranslationPivotMode = TranslationPivotMode.SmartNativeFirst,
            TranslationLlmEndpoint = "http://localhost:11434",
            TranslationLlmModel = "qwen2.5:7b"
        };
        var llmEnRoute = WhisperLiveTranslationSessionFactory.ResolveTranslationRouting(llmEnCfg);
        llmEnRoute.NeedStage2.Should().BeTrue();
        llmEnRoute.TranslateToEnglish.Should().BeFalse();

        // 3. Multi-line LLM batch pass upgrades prior isolated 1-line streaming cache entries
        int calls = 0;
        var llm = new DelegateTextTranslator("LLM", (lines, _, _, _, _) =>
        {
            calls++;
            if (lines.Count == 1)
            {
                return Task.FromResult<IReadOnlyList<string>>(["If I were born now"]);
            }

            return Task.FromResult<IReadOnlyList<string>>(
                ["If I make a sound right now", "Mingyue will think I'm a pervert."]);
        });
        await using var resilient = new SmartResilientTextTranslator(
            SecondaryTranslationBackend.LlmEndpoint, primaryLlm: llm, webFallback: null);

        var single = await resilient.TranslateBatchAsync(["要是现在出生"], "zh", "en");
        single.Should().Equal("If I were born now");

        var batch = await resilient.TranslateBatchAsync(
            ["要是现在出生", "明月会觉得我是变态"], "zh", "en");
        batch.Should().Equal("If I make a sound right now", "Mingyue will think I'm a pervert.");

        // Subsequent overlap chunk re-uses the batch-refined entry from cache without calling LLM again
        var overlap = await resilient.TranslateBatchAsync(
            ["要是现在出生", "明月会觉得我是变态"], "zh", "en");
        overlap.Should().Equal("If I make a sound right now", "Mingyue will think I'm a pervert.");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task WebNeuralTextTranslator_FailsOverToClients5OnHttp429_AndOpensCircuitBreaker()
    {
        int gtxCalls = 0;
        int clients5Calls = 0;

        var handler = new StubHttpHandler(async req =>
        {
            string url = req.RequestUri!.ToString();
            string form = req.Content is null
                ? string.Empty
                : await req.Content.ReadAsStringAsync();

            if (url.Contains("translate.googleapis.com/translate_a/single", StringComparison.Ordinal))
            {
                gtxCalls++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            }

            if (url.Contains("clients5.google.com/translate_a/t", StringComparison.Ordinal))
            {
                clients5Calls++;
                string payload = form.Contains("sl=auto", StringComparison.Ordinal)
                    ? """[["Tuyệt vời","zh-CN"]]"""
                    : """["Damn it if I speak out now\nMingyue will think I'm a pervert"]""";

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                };
            }

            throw new InvalidOperationException($"Unexpected URL: {url}");
        });

        using var httpClient = new HttpClient(handler);
        await using var translator = new WebNeuralTextTranslator(httpClient);

        var first = await translator.TranslateBatchAsync(
            ["我靠要是现在出声", "明月会觉得我是变态"],
            "zh",
            "en");

        first.Should().Equal("Damn it if I speak out now", "Mingyue will think I'm a pervert");

        var second = await translator.TranslateBatchAsync(
            ["太好了"],
            "auto",
            "vi");

        second.Should().Equal("Tuyệt vời");
        gtxCalls.Should().Be(1);
        clients5Calls.Should().Be(2);
    }

    [Fact]
    public async Task WebNeuralTextTranslator_TreatsHttpTimeoutAsTransportFailureAndFallsBack()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host.Equals("translate.googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new TaskCanceledException("simulated HttpClient timeout");
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[\"Recovered translation\"]", System.Text.Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        await using var translator = new WebNeuralTextTranslator(httpClient);

        var result = await translator.TranslateBatchAsync(["hello"], "en", "vi");

        result.Should().Equal("Recovered translation");
    }

    [Fact]
    public async Task LlmDialogueTextTranslator_RoutesVertexExpressKeyAndExtractsNonThoughtPartsAndDetailedErrors()
    {
        Uri? observedUri = null;
        string? observedBody = null;
        string? observedKeyHeader = null;
        bool returnNotFound = false;

        var handler = new StubHttpHandler(async req =>
        {
            observedUri = req.RequestUri;
            observedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            observedKeyHeader = req.Headers.TryGetValues("x-goog-api-key", out var vals)
                ? vals.FirstOrDefault()
                : null;

            if (returnNotFound)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        """{"error":{"code":404,"message":"Publisher Model `gemini-3.8-flash` was not found."}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            string payload = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new
                        {
                            parts = new object[]
                            {
                                new { thought = true, text = "internal reasoning skipped" },
                                new { text = "[0] Damn it if I speak out now" }
                            }
                        }
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var llm = new LlmDialogueTextTranslator(
            "generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent",
            "gemini-2.5-flash",
            "AQ.dummy-aistudio-test-key",
            httpClient);

        var translated = await llm.TranslateBatchAsync(["我靠要是现在出声"], "zh", "en");

        translated.Should().Equal("Damn it if I speak out now");
        observedUri!.ToString().Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent");
        observedKeyHeader.Should().Be("AQ.dummy-aistudio-test-key");
        observedBody.Should().Contain("\"role\":\"user\"");
        observedBody.Should().Contain("\"thinkingBudget\":0");

        LlmDialogueTextTranslator.NormalizeEndpointUrl("https://aiplatform.googleapis.com", "gemini-2.5-flash")
            .Should().Be("https://aiplatform.googleapis.com/v1/publishers/google/models/gemini-2.5-flash:generateContent");
        LlmDialogueTextTranslator.NormalizeEndpointUrl("generativelanguage.googleapis.com", "")
            .Should().Be("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent");
        LlmDialogueTextTranslator.NormalizeEndpointUrl("https://api.example.test/v1/chat/completions?api-version=2024-10-21", "model")
            .Should().Be("https://api.example.test/v1/chat/completions?api-version=2024-10-21");

        returnNotFound = true;
        Func<Task> act = () => llm.TranslateBatchAsync(["测试"], "zh", "en");
        await act.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("HTTP 404:*gemini-3.8-flash*");
    }

    [Fact]
    public async Task LlmDialogueTextTranslator_RotatesApiKeysOnHttp429AndSkipsCoolingKeys()
    {
        var usedKeys = new List<string>();
        bool allRateLimited = false;

        var handler = new StubHttpHandler(req =>
        {
            string key = req.Headers.TryGetValues("x-goog-api-key", out var vals)
                ? vals.First()
                : string.Empty;
            usedKeys.Add(key);

            if (allRateLimited || key == "key-alpha")
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        """{"error":{"code":429,"message":"Quota exceeded"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return Task.FromResult(limited);
            }

            string payload = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new { content = new { parts = new[] { new { text = "[0] Vãi thật, nếu bây giờ phát ra tiếng" } } } }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        await using var llm = new LlmDialogueTextTranslator(
            "https://generativelanguage.googleapis.com",
            "gemini-2.5-flash",
            "key-alpha, 'key-bravo'\nkey-alpha; \"key-charlie\"",
            httpClient);

        llm.KeyCount.Should().Be(3);

        // First call: key-alpha hits 429 -> rotates transparently to key-bravo in same batch
        var first = await llm.TranslateBatchAsync(["我靠要是现在出声"], "zh", "vi");
        first.Should().Equal("Vãi thật, nếu bây giờ phát ra tiếng");
        usedKeys.Should().Equal("key-alpha", "key-bravo");
        llm.ActiveKeyIndex.Should().Be(1);

        // Second call: starts directly on active key-bravo without retrying cooled key-alpha
        usedKeys.Clear();
        var second = await llm.TranslateBatchAsync(["快走"], "zh", "vi");
        second.Should().Equal("Vãi thật, nếu bây giờ phát ra tiếng");
        usedKeys.Should().Equal("key-bravo");

        // All remaining ready keys rate-limited -> bubbles HttpRequestException for Web fallback
        allRateLimited = true;
        Func<Task> act = () => llm.TranslateBatchAsync(["测试"], "zh", "vi");
        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("HTTP 429:*");
        usedKeys.Clear();
        Func<Task> cooldownAct = () => llm.TranslateBatchAsync(["再次测试"], "zh", "vi");
        await cooldownAct.Should().ThrowAsync<HttpRequestException>().WithMessage("*cooling down*");
        usedKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task LlmDialogueTextTranslator_SystemPromptEnforcesGenderAndVietnamesePronounRules()
    {
        string? capturedBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            string payload = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new { content = new { parts = new[] { new { text = "[0] Anh đợi em chút" } } } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var llm = new LlmDialogueTextTranslator(
            "https://generativelanguage.googleapis.com",
            "gemini-2.5-flash",
            "key-prompt-test",
            httpClient);

        await llm.TranslateBatchAsync(["等一下"], "zh", "vi", contextLines: ["明月 (she) -> Đợi anh"], glossaryPrompt: "Mingyue (she, em)");

        capturedBody.Should().Contain("he/him/his").And.Contain("she/her/hers");
        capturedBody.Should().Contain("AVOID stiff textbook");
        capturedBody.Should().Contain("anh / em");
        capturedBody.Should().Contain("Mingyue (she, em)");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class DelegateTextTranslator(
        string backendName,
        Func<IReadOnlyList<string>, string, string, IReadOnlyList<string>?, string?, Task<IReadOnlyList<string>>> handler) : ITextTranslator
    {
        public string BackendName => backendName;

        public Task<IReadOnlyList<string>> TranslateBatchAsync(
            IReadOnlyList<string> lines,
            string sourceLanguage,
            string targetLanguage,
            IReadOnlyList<string>? contextLines = null,
            string? glossaryPrompt = null,
            CancellationToken ct = default) =>
            handler(lines, sourceLanguage, targetLanguage, contextLines, glossaryPrompt);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummyPcmExtractor : IAudioExtractor
    {
        public Task<float[]> ExtractPcm16kMonoAsync(string mediaPath, TimeSpan start, TimeSpan duration, CancellationToken ct = default) =>
            Task.FromResult(new float[(int)(duration.TotalSeconds * 16_000)]);
    }

    private sealed class StaticSegmentTranslator(IReadOnlyList<TranslatedCue> cues, Action onComplete) : IStreamingChineseSpeechTranslator
    {
        public WhisperActiveRuntime ActiveRuntime => WhisperActiveRuntime.Vulkan;

        public Task<IReadOnlyList<TranslatedCue>> TranslateChunkAsync(ReadOnlyMemory<float> pcm16kMono, TimeSpan chunkStart, CancellationToken ct = default) =>
            TranslateChunkStreamingAsync(pcm16kMono, chunkStart, null, ct);

        public async Task<IReadOnlyList<TranslatedCue>> TranslateChunkStreamingAsync(
            ReadOnlyMemory<float> pcm16kMono,
            TimeSpan chunkStart,
            Func<IReadOnlyList<TranslatedCue>, Task>? onSegmentTranslated,
            CancellationToken ct = default)
        {
            if (onSegmentTranslated is not null)
            {
                await onSegmentTranslated(cues);
            }

            onComplete();
            return cues;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingOverlay : ISubtitleOverlayTarget
    {
        public ConcurrentQueue<string> AssCalls { get; } = new();
        public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720) => AssCalls.Enqueue(assEventsData);
        public void ClearAssOverlay(int overlayId) { }
    }
}
