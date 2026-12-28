using FluentAssertions;
using Lumen2.Core.Models;
using Lumen2.Translation;
using Moq;

namespace Lumen2.Tests.Translation;

public sealed class VideoDubPreprocessorTests
{
    [Fact]
    public async Task EmptyAcousticResultUsesInlineVoiceAndRetainsItOnResume()
    {
        string root = TempDir();
        string media = Path.Combine(root, "source.bin");
        File.WriteAllBytes(media, [1]);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        var options = new VideoDubPreprocessOptions(media, TimeSpan.FromSeconds(4), "zh", "vi", "EdgeWs",
            EnableSpeakerDiarization: true, EnableVocalSeparation: true);
        var acoustic = new Mock<ISpeakerDiarizer>();
        acoustic.SetupGet(a => a.IsAvailable).Returns(true);
        acoustic.Setup(a => a.DiarizeAsync(media, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<SpeakerTurn>());
        var translator = new Mock<ITextTranslator>();
        translator.Setup(t => t.TranslateBatchAsync(It.IsAny<IReadOnlyList<string>>(), "zh", "vi",
            It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "[spk0|F] Xin chào" });
        var pipeline = new VideoDubPreprocessor();
        var first = await pipeline.PreprocessAsync(options, (_, _, _) => throw new InvalidOperationException(),
            translator.Object, new FakeProvider(), store, diarizer: new SpeakerDiarizationService(acoustic.Object),
            extractChunkCuesWithAudioAsync: (start, length, path, _) =>
            {
                path.Should().BeNull();
                return Task.FromResult<IReadOnlyList<TranslatedCue>>([new(start, length, "Hello there", "Hello there")]);
            });
        acoustic.VerifyAll();
        first.Manifest.Cues.Single().TranslatedText.Should().Be("Xin chào");
        first.Manifest.SpeakerVoiceMap!["spk0"].Should().Be("vi-VN-HoaiMyNeural");
        var resumed = await pipeline.PreprocessAsync(options, (_, _, _) => throw new InvalidOperationException(),
            null, new FakeProvider(), store);
        resumed.Manifest.SpeakerVoiceMap.Should().BeEquivalentTo(first.Manifest.SpeakerVoiceMap);
    }

    [Fact]
    public void StemExtractionUsesStereoPcmAt44100Hz() =>
        VideoDubPreprocessor.BuildStemExtractArguments("input", "source.wav").Should().Equal(
            "-y", "-v", "error", "-i", "input", "-vn", "-ac", "2", "-ar", "44100", "-c:a", "pcm_s16le", "source.wav");

    [Fact]
    public async Task CleanVocalsAreCheckpointedBeforeExtractionAndUsedForSpeakersAndReferences()
    {
        string root = TempDir();
        string media = Path.Combine(root, "silent.wav");
        DubbedAudioExporter.WritePcm16MonoWav(media, new float[6 * 16000], 16000);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        var options = new VideoDubPreprocessOptions(media, TimeSpan.FromSeconds(6), "zh", "vi", "fake",
            EnableVocalSeparation: true, EnableSpeakerDiarization: true, EnablePerSpeakerCloning: true, AutoExtractGlossary: false);
        string pack = store.GetPackDirectory(media, "vi", "fake", null);
        string vocals = Path.Combine(pack, "stems", "vocals.wav");
        string reference = Path.Combine(pack, "refs", "spk0.wav");
        var calls = new List<string>();
        var separator = new Mock<IVocalSeparator>();
        separator.SetupGet(s => s.IsAvailable).Returns(true);
        separator.Setup(s => s.SeparateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string source, string dir, IProgress<string> _, CancellationToken _) =>
            {
                calls.Add("separate");
                string music = Path.Combine(dir, "instrumental.wav");
                File.Copy(source, music);
                DubbedAudioExporter.WritePcm16MonoWav(vocals, Enumerable.Range(0, 6 * 16000)
                    .Select(i => (float)(0.25 * Math.Sin(Math.Tau * 220 * i / 16000))).ToArray(), 16000);
                return Task.FromResult(new VocalSeparationResult(vocals, music, "fake", TimeSpan.Zero));
            });
        var acoustic = new Mock<ISpeakerDiarizer>();
        acoustic.SetupGet(a => a.IsAvailable).Returns(true);
        acoustic.Setup(a => a.DiarizeAsync(vocals, It.IsAny<CancellationToken>()))
            .Returns(() => { calls.Add("diarize"); return Task.FromResult<IReadOnlyList<SpeakerTurn>>([new(0, 6, "spk0")]); });
        var translator = new Mock<IAdvancedLlmTextTranslator>();
        translator.Setup(t => t.TranslateCinemaBatchAsync(It.Is<IReadOnlyList<CinemaCueInput>>(b => b[0].SpeakerId == "spk0" && b[0].GenderHint == "F"),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), "zh", "vi", null, true, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                File.Exists(reference).Should().BeFalse();
                calls.Add("translate");
                return Task.FromResult<IReadOnlyList<string>>(["[spk0|M] Xin chào"]);
            });
        var pipeline = new VideoDubPreprocessor();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pipeline.PreprocessAsync(options,
            (_, _, _) => throw new OperationCanceledException(), null, new FakeProvider(), store, vocalSeparator: separator.Object));
        store.TryLoadManifest(pack, out var checkpoint).Should().BeTrue();
        store.ResolveStemPaths(pack, checkpoint!).VocalsPath.Should().Be(vocals);
        var result = await pipeline.PreprocessAsync(options, (_, _, _) => throw new InvalidOperationException(),
            translator.Object, new FakeProvider(), store, vocalSeparator: separator.Object, diarizer: new SpeakerDiarizationService(acoustic.Object),
            extractChunkCuesWithAudioAsync: (start, length, path, _) =>
            {
                calls.Add("extract");
                path.Should().Be(vocals);
                return Task.FromResult<IReadOnlyList<TranslatedCue>>([new(start, length, "Hello there", "Hello there")]);
            });
        result.Manifest.Cues.Single().SpeakerId.Should().Be("spk0");
        result.Manifest.Cues.Single().TranslatedText.Should().Be("Xin chào");
        result.Manifest.SpeakerVoiceMap!["spk0"].Should().Be("vi-VN-HoaiMyNeural");
        File.Exists(reference).Should().BeTrue();
        // The mixed input was silent. Only the fake vocal stem contains nonzero samples.
        var bytes = File.ReadAllBytes(reference);
        Enumerable.Range(0, 100).Max(i => BitConverter.ToInt16(bytes, 32000 + 2 * i)).Should().BeGreaterThan(1000);
        calls.Should().Equal("separate", "extract", "diarize", "translate");
    }

    [Fact]
    public void DubPackStore_SavesLoadsAndResolvesReadyClipsAtomically()
    {
        string root = TempDir();
        string media = Path.Combine(root, "source.bin"); File.WriteAllBytes(media, [1]);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        string dir = store.GetPackDirectory(media, "fr", "fake", "voice");
        Directory.CreateDirectory(Path.Combine(dir, "clips"));
        File.WriteAllBytes(Path.Combine(dir, "clips", "good.wav"), [1]);
        var manifest = new DubPackManifest(DubPackStore.CurrentSchemaVersion, DubPackStore.ComputeMediaFingerprint(media), "source.bin", 1, 4, "zh", "fr", "fake", "voice", "", false, DateTimeOffset.UtcNow,
            [new(0, 1, "bonjour", "你好", "clips/good.wav", 1), new(1, 2, "vide", "空", "clips/missing.wav", 1), new(2, 3, "empty", "空", "clips/empty.wav", 1)]);
        File.WriteAllBytes(Path.Combine(dir, "clips", "empty.wav"), []);
        store.SaveManifestAtomic(dir, manifest);

        store.TryLoadManifest(dir, out DubPackManifest? loaded).Should().BeTrue();
        File.Exists(Path.Combine(dir, "manifest.json.tmp")).Should().BeFalse();
        var result = store.LoadReadyClips(dir, loaded!);
        result.Cues.Should().HaveCount(3);
        result.ReadyClips.Should().ContainSingle();
        result.ReadyClips.Keys.Single().Should().Be(LiveDubbingCoordinator.ComputeCueKey(result.Cues[0], "fr"));

        store.SaveManifestAtomic(dir, manifest with { SchemaVersion = 1 });
        store.TryLoadManifest(dir, out _).Should().BeFalse();
    }

    [Fact]
    public async Task VideoDubPreprocessor_SkipsTransientSingleCueTtsFailureAndCompletesPack()
    {
        string root = TempDir(); string media = Path.Combine(root, "source.bin"); File.WriteAllBytes(media, [1]);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        var cues = Enumerable.Range(0, 5).Select(i => new TranslatedCue(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + .5), $"raw{i}", $"raw{i}")).ToArray();
        var provider = new TransientFailureProvider(3);
        var options = new VideoDubPreprocessOptions(media, TimeSpan.FromSeconds(5), "zh", "fr", "fake", ChunkDurationSeconds: 10, EnableCinemaRewrite: false);

        VideoDubPreprocessResult result = await new VideoDubPreprocessor().PreprocessAsync(
            options,
            (_, _, _) => Task.FromResult<IReadOnlyList<TranslatedCue>>(cues),
            new FakeTranslator(), provider, store);

        result.Manifest.Completed.Should().BeTrue();
        result.SkippedCount.Should().Be(1);
        result.SynthesizedCount.Should().Be(4);
    }

    [Fact]
    public async Task VideoDubPreprocessor_RunsFourStagesAndResumesWithoutTruncatingOrResynthesizing()
    {
        string root = TempDir(); string media = Path.Combine(root, "source.bin"); File.WriteAllBytes(media, [1]);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        var cues = Enumerable.Range(0, 6).Select(i => new TranslatedCue(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + .5), $"raw{i}", $"raw{i}")).ToArray();
        int extracts = 0, translations = 0; var cancel = new CancellationTokenSource(); var provider = new FakeProvider(cancel);
        var extractor = new Func<TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<TranslatedCue>>>((_, _, _) => { extracts++; return Task.FromResult<IReadOnlyList<TranslatedCue>>(cues.Skip(extracts == 1 ? 0 : 3).Take(3).ToArray()); });
        var translator = new FakeTranslator(() => translations++);
        var options = new VideoDubPreprocessOptions(media, TimeSpan.FromSeconds(6), "zh", "fr", "fake", ChunkDurationSeconds: 3, EnableCinemaRewrite: false);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new VideoDubPreprocessor().PreprocessAsync(options, extractor, translator, provider, store, ct: cancel.Token));
        string dir = store.GetPackDirectory(media, "fr", "fake", null);
        store.TryLoadManifest(dir, out DubPackManifest? partial).Should().BeTrue(); partial!.Cues.Should().HaveCount(6); partial.Cues.Count(x => x.ClipRelativePath is not null).Should().Be(2);
        int extractBefore = extracts, translateBefore = translations;
        var resumed = await new VideoDubPreprocessor().PreprocessAsync(options with { ResumeExisting = true }, extractor, translator, new FakeProvider(), store);
        resumed.Manifest.Completed.Should().BeTrue(); resumed.ReusedCount.Should().Be(2); resumed.SynthesizedCount.Should().Be(4);
        extracts.Should().Be(extractBefore); translations.Should().Be(translateBefore);
    }

    [Fact]
    public async Task VideoDubPreprocessor_MergeShortAdjacentCues_DoesNotRunWhenResumingExistingManifest()
    {
        string root = TempDir(); string media = Path.Combine(root, "source.bin"); File.WriteAllBytes(media, [1]);
        var store = new DubPackStore(Path.Combine(root, "packs"));
        string dir = store.GetPackDirectory(media, "fr", "fake", null);
        var manifest = new DubPackManifest(DubPackStore.CurrentSchemaVersion, DubPackStore.ComputeMediaFingerprint(media), "source.bin", 1, 2, "zh", "fr", "fake", "", "", false, DateTimeOffset.UtcNow,
            [new(0, .5, "one", null, null, 0), new(.6, 1.1, "two", null, null, 0)]);
        store.SaveManifestAtomic(dir, manifest);
        int extracts = 0, translations = 0;
        var extractor = new Func<TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<TranslatedCue>>>((_, _, _) => { extracts++; return Task.FromResult<IReadOnlyList<TranslatedCue>>([]); });
        var translator = new FakeTranslator(() => translations++);
        var options = new VideoDubPreprocessOptions(media, TimeSpan.FromSeconds(2), "zh", "fr", "fake", ResumeExisting: true, EnableCinemaRewrite: true);

        VideoDubPreprocessResult result = await new VideoDubPreprocessor().PreprocessAsync(options, extractor, translator, new FakeProvider(), store);

        result.Manifest.Cues.Should().HaveCount(2);
        result.SynthesizedCount.Should().Be(2);
        extracts.Should().Be(0);
        translations.Should().Be(0);
    }

    [Fact]
    public async Task LiveDubbingCoordinator_HydrateFromPack_MarksCuesReadyImmediately()
    {
        var provider = new FakeProvider(); using var player = new FakePlayer(); var duck = new FakeDuck();
        await using var coordinator = new LiveDubbingCoordinator(provider, new DubbingClipCache(TempDir()), player, duck);
        coordinator.UpdateSettings(new LiveDubbingSettings(TargetLanguage: "fr"));
        string clip = Path.Combine(TempDir(), "clip.wav"); File.WriteAllBytes(clip, [1]);
        var cue = new TranslatedCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "bonjour", "hello");
        bool raised = false; coordinator.ReadinessChanged += _ => raised = true;
        int count = coordinator.HydrateFromPack([cue], new Dictionary<string, (string, TimeSpan)> { [LiveDubbingCoordinator.ComputeCueKey(cue, "fr")] = (clip, TimeSpan.FromSeconds(1)) });
        count.Should().Be(1); coordinator.GetCueReadinessSnapshot().Single().Status.Should().Be(CueDubStatus.Ready); raised.Should().BeTrue();
    }

    [Fact]
    public void VideoDubPreprocessor_BuildDualTrackRemuxArguments_UsesStreamCopyAndBlocksOverwritingSource()
    {
        var args = VideoDubPreprocessor.BuildDualTrackRemuxArguments("source.mkv", "dub.wav", "out.mkv", "fr");
        args.Should().ContainInOrder("-y", "-v", "error"); args.Should().Contain("-c:v").And.Contain("copy"); args.Count(x => x == "-map").Should().Be(3);
        args.Should().ContainInOrder("-disposition:a:0", "default", "-disposition:a:1", "0");
        args.Should().Contain(x => x.Contains("makeup=2.6") && x.Contains("limit=0.84"));
        args.Should().Contain("-ar").And.Contain("48000");
        args.Should().Contain(x => x.Contains("aresample=48000", StringComparison.Ordinal));
        args.Should().Contain(x => x.Contains("sidechaincompress", StringComparison.Ordinal));
        FluentActions.Invoking(() => VideoDubPreprocessor.BuildDualTrackRemuxArguments("source.mkv", "dub.wav", "source.mkv")).Should().Throw<InvalidOperationException>();
    }

    private static string TempDir() { string p = Path.Combine(Path.GetTempPath(), "Lumen2Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(p); return p; }
    private sealed class FakeTranslator(Action? called = null) : ITextTranslator { public string BackendName => "fake"; public int Calls { get; private set; } public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> lines, string sourceLanguage, string targetLanguage, IReadOnlyList<string>? contextLines = null, string? glossaryPrompt = null, CancellationToken ct = default) { called?.Invoke(); Calls++; return Task.FromResult<IReadOnlyList<string>>(lines.Select(x => "translated").ToArray()); } public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private sealed class FakeProvider(CancellationTokenSource? cancel = null) : IDubbingTtsProvider { public string BackendName => "fake"; public bool IsAvailable => true; public int Calls { get; private set; } public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default) { Calls++; if (Calls == 3) { cancel?.Cancel(); ct.ThrowIfCancellationRequested(); } Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!); File.WriteAllBytes(outputPath, [1]); return Task.FromResult(new DubbedClip(outputPath, TimeSpan.FromSeconds(.5), "voice", BackendName, [], false)); } public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private sealed class TransientFailureProvider(int failureCall) : IDubbingTtsProvider { public string BackendName => "fake"; public bool IsAvailable => true; public int Calls { get; private set; } public Task<DubbedClip> SynthesizeAsync(DubbingOptions options, string outputPath, CancellationToken ct = default) { Calls++; if (Calls == failureCall) throw new InvalidOperationException("transient TTS failure"); Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!); File.WriteAllBytes(outputPath, [1]); return Task.FromResult(new DubbedClip(outputPath, TimeSpan.FromSeconds(.5), "voice", BackendName, [], false)); } public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private sealed class FakePlayer : IDubAudioPlayer { public bool IsPlaying => false; public event Action? ClipFinished { add { } remove { } } public void Dispose() { } public void PlayClip(string audioPath, double volumePercent, double speed) { } public void SetPaused(bool paused) { } public void Stop() { } public void SetVolume(double volumePercent) { } public void SetSpeed(double speed) { } }
    private sealed class FakeDuck : IDuckingVolumeTarget { public double DuckFactor => 1; public void SetDuckFactor(double factor) { } public void ResetDuck() { } }
}
