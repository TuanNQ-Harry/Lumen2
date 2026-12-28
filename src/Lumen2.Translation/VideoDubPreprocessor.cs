using System.Diagnostics;
using System.Globalization;
using System.Text;
using Lumen2.Core.Models;

namespace Lumen2.Translation;

public sealed record VideoDubPreprocessOptions(
    string MediaPath,
    TimeSpan Duration,
    string SourceLanguage,
    string TargetLanguage,
    string BackendName,
    string? VoiceId = null,
    string? ReferenceAudioPath = null,
    string? GlossaryPrompt = null,
    double ChunkDurationSeconds = 20.0,
    double MaxDubSpeed = 1.35,
    double BaseRate = 1.0,
    bool ResumeExisting = true,
    bool EnableCinemaRewrite = true,
    bool AutoExtractGlossary = true,
    bool EnableVocalSeparation = false,
    bool EnableSpeakerDiarization = false,
    bool EnablePerSpeakerCloning = false);

public sealed record VideoDubPreprocessProgress(
    int StageIndex,
    int StageCount,
    string StageName,
    double PercentComplete,
    int CuesDone,
    int CuesTotal,
    string StatusText);

public sealed record VideoDubPreprocessResult(
    string PackDirectory,
    DubPackManifest Manifest,
    int SynthesizedCount,
    int ReusedCount,
    int SkippedCount);

public sealed class VideoDubPreprocessor
{
    public static async Task<TimeSpan> ProbeDurationAsync(string mediaPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return TimeSpan.Zero;
        try
        {
            string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
            string? ffprobe = ffmpeg is not null
                ? Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty, "ffprobe.exe")
                : null;
            if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe)) return TimeSpan.Zero;
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffprobe, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                }
            };
            foreach (string arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", mediaPath })
                process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) return TimeSpan.Zero;
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return process.ExitCode == 0 && double.TryParse(stdout.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0
                ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return TimeSpan.Zero; }
    }

    public static IReadOnlyList<TranslatedCue> StitchCrossChunkCues(
        IEnumerable<TranslatedCue> rawCues, string? sourceLanguage, string? targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(rawCues);
        IReadOnlyList<TranslatedCue> cleaned = SubtitleTextCleaner.FilterAndNormalizeCues(
            rawCues.OrderBy(c => c.Start).ToArray(), sourceLanguage, targetLanguage, allowNativeSourceScript: true);
        var merged = new List<TranslatedCue>();
        foreach (TranslatedCue cue in cleaned)
        {
            if (merged.Count == 0) { merged.Add(cue); continue; }
            TranslatedCue previous = merged[^1];
            if (previous.SpeakerId is not null && cue.SpeakerId is not null && !string.Equals(previous.SpeakerId, cue.SpeakerId, StringComparison.Ordinal)) { merged.Add(cue); continue; }
            bool near = cue.Start <= previous.End + TimeSpan.FromMilliseconds(250);
            bool duplicate = SemanticEqual(previous.EnglishText, cue.EnglishText) ||
                             (!string.IsNullOrWhiteSpace(previous.SourceText) && SemanticEqual(previous.SourceText!, cue.SourceText));
            if (near && duplicate)
            {
                merged[^1] = previous with { End = cue.End > previous.End ? cue.End : previous.End };
            }
            else merged.Add(cue);
        }
        return merged;
    }

    public static IReadOnlyList<TranslatedCue> MergeShortAdjacentCues(IReadOnlyList<TranslatedCue> cues, double minCueDurationSeconds = 1.2, double maxGapSeconds = 0.35, int maxMergedChars = 110)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var merged = new List<TranslatedCue>(cues.Count);
        foreach (TranslatedCue cue in cues)
        {
            if (merged.Count == 0) { merged.Add(cue); continue; }
            TranslatedCue previous = merged[^1];
            if (previous.SpeakerId is not null && cue.SpeakerId is not null && !string.Equals(previous.SpeakerId, cue.SpeakerId, StringComparison.Ordinal)) { merged.Add(cue); continue; }
            bool sentenceBreak = previous.EnglishText.TrimEnd().LastOrDefault() is '.' or '!' or '?' or '。' or '！' or '？';
            bool canMerge = previous.Duration.TotalSeconds < minCueDurationSeconds &&
                            cue.Start >= previous.End && (cue.Start - previous.End).TotalSeconds <= maxGapSeconds &&
                            !sentenceBreak && previous.EnglishText.Length + cue.EnglishText.Length + 1 <= maxMergedChars;
            if (canMerge)
            {
                string text = string.Join(' ', new[] { previous.EnglishText.Trim(), cue.EnglishText.Trim() }.Where(static s => s.Length > 0));
                string? source = string.Join(' ', new[] { previous.SourceText?.Trim(), cue.SourceText?.Trim() }.Where(static s => !string.IsNullOrWhiteSpace(s)));
                merged[^1] = previous with { End = cue.End > previous.End ? cue.End : previous.End, EnglishText = text, RawChineseText = source.Length == 0 ? null : source };
            }
            else merged.Add(cue);
        }
        return merged;
    }

    internal static IReadOnlyList<string> BuildStemExtractArguments(string mediaPath, string outputWav) =>
        ["-y", "-v", "error", "-i", mediaPath, "-vn", "-ac", "2", "-ar", "44100", "-c:a", "pcm_s16le", outputWav];

    private static async Task SeparateStemsAsync(string mediaPath, string packDir, IVocalSeparator separator,
        IProgress<string> progress, CancellationToken ct)
    {
        string? ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable();
        string sourceWav = Path.Combine(packDir, "source.wav");
        string stemsDir = Path.Combine(packDir, "stems");
        try
        {
            if (ffmpeg is null) throw new InvalidOperationException("ffmpeg.exe is required for vocal separation.");
            Directory.CreateDirectory(stemsDir);
            using var extract = new Process { StartInfo = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (string arg in BuildStemExtractArguments(mediaPath, sourceWav)) extract.StartInfo.ArgumentList.Add(arg);
            if (!extract.Start()) throw new InvalidOperationException("Failed to start ffmpeg.exe.");
            using var cancellation = ct.Register(() => FfmpegAudioExtractor.TryKillProcessTree(extract));
            Task<string> extractOut = extract.StandardOutput.ReadToEndAsync();
            Task<string> extractErr = extract.StandardError.ReadToEndAsync();
            await extract.WaitForExitAsync().ConfigureAwait(false);
            string stdout = await extractOut.ConfigureAwait(false);
            string stderr = await extractErr.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (extract.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            VocalSeparationResult separation = await separator.SeparateAsync(sourceWav, stemsDir, progress, ct).ConfigureAwait(false);
            if (!ExternalVocalSeparator.ValidateStems(sourceWav, separation.VocalsPath, separation.InstrumentalPath, out string? validationError)) throw new InvalidOperationException(validationError);
            string vocalsTarget = Path.Combine(stemsDir, "vocals.wav"), instrumentalTarget = Path.Combine(stemsDir, "instrumental.wav");
            if (!string.Equals(Path.GetFullPath(separation.VocalsPath), Path.GetFullPath(vocalsTarget), StringComparison.OrdinalIgnoreCase)) File.Move(separation.VocalsPath, vocalsTarget, true);
            if (!string.Equals(Path.GetFullPath(separation.InstrumentalPath), Path.GetFullPath(instrumentalTarget), StringComparison.OrdinalIgnoreCase)) File.Move(separation.InstrumentalPath, instrumentalTarget, true);
        }
        finally { try { File.Delete(sourceWav); } catch (IOException) { } }
    }

    public async Task<VideoDubPreprocessResult> PreprocessAsync(
        VideoDubPreprocessOptions options,
        Func<TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<TranslatedCue>>> extractChunkCuesAsync,
        ITextTranslator? translator,
        IDubbingTtsProvider ttsProvider,
        DubPackStore packStore,
        IProgress<VideoDubPreprocessProgress>? progress = null,
        CancellationToken ct = default,
        IVocalSeparator? vocalSeparator = null,
        SpeakerDiarizationService? diarizer = null,
        Func<TimeSpan, TimeSpan, string?, CancellationToken, Task<IReadOnlyList<TranslatedCue>>>? extractChunkCuesWithAudioAsync = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MediaPath);
        ArgumentNullException.ThrowIfNull(extractChunkCuesAsync);
        ArgumentNullException.ThrowIfNull(ttsProvider);
        ArgumentNullException.ThrowIfNull(packStore);
        if (options.Duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options.Duration));
        string packDir = packStore.GetPackDirectory(options.MediaPath, options.TargetLanguage, options.BackendName, options.VoiceId);
        string fingerprint = DubPackStore.ComputeMediaFingerprint(options.MediaPath);
        DubPackManifest? existing = null;
        if (options.ResumeExisting && packStore.TryLoadManifest(packDir, out DubPackManifest? loaded) &&
            loaded is not null && string.Equals(loaded.VideoFingerprint, fingerprint, StringComparison.Ordinal)) existing = loaded;

        Report(progress, 1, "Audio Preflight", 0, 0, existing?.Cues.Count ?? 0, "Checking audio preflight…");
        _ = await new AudioPreflightAnalyzer().AnalyzeAsync(options.MediaPath, options.Duration, ct).ConfigureAwait(false);

        var stems = existing is null ? default : packStore.ResolveStemPaths(packDir, existing);
        bool hasStems = stems.VocalsPath is not null && stems.InstrumentalPath is not null;
        string? vocalsRelativePath = hasStems ? existing!.VocalsRelativePath : null;
        string? instrumentalRelativePath = hasStems ? existing!.InstrumentalRelativePath : null;
        if (options.EnableVocalSeparation && !hasStems)
        {
            void ReportSeparation(string message) => Report(progress, 1, "Vocal Separation", 0, 0, 0, message);
            try
            {
                if (vocalSeparator is not { IsAvailable: true }) throw new InvalidOperationException("Separator unavailable.");
                ReportSeparation("Separating vocals…");
                await SeparateStemsAsync(options.MediaPath, packDir, vocalSeparator, new Progress<string>(ReportSeparation), ct).ConfigureAwait(false);
                vocalsRelativePath = Path.Combine("stems", "vocals.wav");
                instrumentalRelativePath = Path.Combine("stems", "instrumental.wav");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ReportSeparation("Vocal separation unavailable; falling back to dynamic ducking");
            }
            // Persist completed stems even if extraction or translation is cancelled.
            SaveManifest(packStore, options, packDir, fingerprint, existing?.Cues ?? [], existing?.Completed ?? false,
                existing?.AutoGlossarySummary, vocalsRelativePath, instrumentalRelativePath, existing?.SpeakerVoiceMap);
        }
        string? vocalsPath = vocalsRelativePath is null ? null : Path.GetFullPath(Path.Combine(packDir, vocalsRelativePath));
        if (existing is { Cues.Count: 0 }) existing = null;

        IReadOnlyList<TranslatedCue> cues;
        if (existing is not null)
        {
            cues = existing.Cues.Select(c => new TranslatedCue(TimeSpan.FromSeconds(c.StartSeconds), TimeSpan.FromSeconds(c.EndSeconds), c.TranslatedText, c.SourceText, c.SpeakerId)).ToArray();
            Report(progress, 2, "Extracting Subtitles", 100, cues.Count, cues.Count, "Reused extracted cues");
        }
        else
        {
            var raw = new List<TranslatedCue>();
            double chunk = Math.Max(0.1, options.ChunkDurationSeconds);
            int total = Math.Max(1, (int)Math.Ceiling(options.Duration.TotalSeconds / chunk));
            for (int index = 0; index < total; index++)
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan start = TimeSpan.FromSeconds(index * chunk);
                TimeSpan length = TimeSpan.FromSeconds(Math.Min(chunk, options.Duration.TotalSeconds - start.TotalSeconds));
                if (length <= TimeSpan.Zero) break;
                raw.AddRange(extractChunkCuesWithAudioAsync is null
                    ? await extractChunkCuesAsync(start, length, ct).ConfigureAwait(false)
                    : await extractChunkCuesWithAudioAsync(start, length, vocalsPath, ct).ConfigureAwait(false));
                Report(progress, 2, "Extracting Subtitles", (index + 1) * 100.0 / total, raw.Count, raw.Count, $"Extracted chunk {index + 1}/{total}");
            }
            cues = StitchCrossChunkCues(raw, options.SourceLanguage, options.TargetLanguage);
        }

        IReadOnlyList<SpeakerTurn> diarizationTurns = [];
        IReadOnlyDictionary<string, string> acousticHints = new Dictionary<string, string>();
        if (options.EnableSpeakerDiarization && diarizer is { IsAcousticAvailable: true })
        {
            try
            {
                diarizationTurns = await diarizer.DiarizeAsync(vocalsPath ?? options.MediaPath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
                Report(progress, 2, "Speaker Diarization", 100, cues.Count, cues.Count,
                    "Acoustic diarization unavailable. Using inline speaker tags.");
            }
            if (diarizationTurns.Count > 0)
            {
                var assignments = SpeakerAssignmentEngine.AssignSpeakers(cues, diarizationTurns);
                cues = SpeakerAssignmentEngine.ApplyAssignments(cues, assignments);
                acousticHints = await new SpeakerGenderEstimator().EstimateGendersAsync(
                    vocalsPath ?? options.MediaPath, cues, assignments, ct).ConfigureAwait(false);
            }
        }

        if (existing is null && options.EnableCinemaRewrite) cues = MergeShortAdjacentCues(cues, maxGapSeconds: 0.35);
        string? glossarySummary = existing?.AutoGlossarySummary;
        bool alreadyTranslated = existing is not null && existing.Cues.All(c => string.IsNullOrWhiteSpace(c.SourceText) || !string.Equals(c.SourceText, c.TranslatedText, StringComparison.Ordinal));
        if (translator is not null && !string.Equals(options.SourceLanguage, options.TargetLanguage, StringComparison.OrdinalIgnoreCase) && !alreadyTranslated)
        {
            var translated = new List<TranslatedCue>(cues.Count);
            if (options.AutoExtractGlossary && translator is IAdvancedLlmTextTranslator advanced && string.IsNullOrWhiteSpace(glossarySummary))
            {
                string sample = BuildEvenTranscriptSample(cues, 6000);
                VideoGlossaryResult glossary = await advanced.ExtractGlossaryAsync(sample, options.SourceLanguage, options.TargetLanguage, options.GlossaryPrompt, ct).ConfigureAwait(false);
                glossarySummary = glossary.ToPromptBlock();
            }
            for (int offset = 0; offset < cues.Count; offset += translator is IAdvancedLlmTextTranslator ? 10 : 12)
            {
                ct.ThrowIfCancellationRequested();
                int batchSize = translator is IAdvancedLlmTextTranslator ? 10 : 12;
                TranslatedCue[] batch = cues.Skip(offset).Take(batchSize).ToArray();
                string[] lines = batch.Select(c => c.SourceText ?? c.EnglishText).ToArray();
                string[] context = translated.TakeLast(3).Select(c => c.EnglishText).ToArray();
                IReadOnlyList<string> lookahead = cues.Skip(offset + batch.Length).Take(3).Select(c => c.SourceText ?? c.EnglishText).ToArray();
                IReadOnlyList<string> output = translator is IAdvancedLlmTextTranslator adv
                    ? await adv.TranslateCinemaBatchAsync(batch.Select(c => new CinemaCueInput(
                        c.SourceText ?? c.EnglishText, c.Duration.TotalSeconds, c.SpeakerId,
                        c.SpeakerId is null ? null : acousticHints.GetValueOrDefault(c.SpeakerId))).ToArray(),
                        context, lookahead, options.SourceLanguage, options.TargetLanguage,
                        string.IsNullOrWhiteSpace(glossarySummary) ? options.GlossaryPrompt : glossarySummary,
                        options.EnableCinemaRewrite, ct).ConfigureAwait(false)
                    : await translator.TranslateBatchAsync(lines, options.SourceLanguage, options.TargetLanguage, context, options.GlossaryPrompt, ct).ConfigureAwait(false);
                for (int i = 0; i < batch.Length; i++)
                {
                    string text = i < output.Count ? output[i] : batch[i].EnglishText;
                    if (translator is IAdvancedLlmTextTranslator advancedTranslator && DubDurationEstimator.ExceedsSlotBudget(text, options.TargetLanguage, batch[i].Duration.TotalSeconds, options.MaxDubSpeed))
                    {
                        try { text = await advancedTranslator.TrimCueForDurationAsync(text, batch[i].Duration.TotalSeconds, options.TargetLanguage, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { }
                    }
                    translated.Add(batch[i] with { EnglishText = text, RawChineseText = lines[i] });
                }
                Report(progress, 3, "Context Translation", Math.Min(100, (offset + batch.Length) * 100.0 / Math.Max(1, cues.Count)), offset + batch.Length, cues.Count, $"Translated {offset + batch.Length}/{cues.Count}");
            }
            cues = translated;
        }
        else Report(progress, 3, "Context Translation", 100, cues.Count, cues.Count, alreadyTranslated ? "Reused translated cues" : "Translation not required");

        var speakerGenderHints = new Dictionary<string, string>(StringComparer.Ordinal);
        cues = cues.Select(c =>
        {
            var tag = SpeakerDiarizationService.ParseInlineSpeakerTag(c.EnglishText);
            string? speaker = diarizationTurns.Count > 0 ? c.SpeakerId ?? tag.SpeakerId : tag.SpeakerId ?? c.SpeakerId;
            if (speaker is not null && tag.GenderHint is not null) speakerGenderHints[speaker] = tag.GenderHint;
            return c with { EnglishText = tag.CleanText, SpeakerId = speaker };
        }).ToArray();
        foreach (var hint in acousticHints) speakerGenderHints[hint.Key] = hint.Value;
        // Resumed cues already have their inline gender tags removed.
        IReadOnlyDictionary<string, string> speakerVoiceMap = existing?.SpeakerVoiceMap is { Count: > 0 } savedVoices
            && cues.All(c => c.SpeakerId is null || savedVoices.ContainsKey(c.SpeakerId))
            ? savedVoices
            : VoiceCatalog.BuildSpeakerVoiceMap(cues, options.BackendName, options.TargetLanguage, options.VoiceId, speakerGenderHints);
        IReadOnlyDictionary<string, SpeakerReferenceClip> references = new Dictionary<string, SpeakerReferenceClip>(StringComparer.Ordinal);
        if (options.EnablePerSpeakerCloning && speakerVoiceMap.Count > 0)
        {
            var acousticAssignments = diarizationTurns.Count > 0
                ? SpeakerAssignmentEngine.AssignSpeakers(cues, diarizationTurns)
                : Array.Empty<AssignedSpeakerCue>();
            if (acousticAssignments.Count == cues.Count)
                references = await new SpeakerReferenceExtractor().ExtractReferencesAsync(vocalsPath ?? options.MediaPath, Path.Combine(packDir, "refs"), cues, acousticAssignments, ct).ConfigureAwait(false);
        }
        string extension = options.BackendName is "VoxCpm2Local" or "VieNeuLocal" or "ChatterboxLocal" or "GeminiTts" or "OpenAiCompat" ? ".wav" : ".mp3";
        string clipsDir = Path.Combine(packDir, "clips");
        Directory.CreateDirectory(clipsDir);
        var entries = cues.Select((cue, index) =>
        {
            DubPackCueEntry? prior = existing is not null && index < existing.Cues.Count ? existing.Cues[index] : null;
            bool keepClip = prior is not null && !string.IsNullOrWhiteSpace(prior.ClipRelativePath) &&
                            File.Exists(Path.Combine(packDir, prior.ClipRelativePath)) &&
                            new FileInfo(Path.Combine(packDir, prior.ClipRelativePath)).Length > 0;
            return new DubPackCueEntry(cue.Start.TotalSeconds, cue.End.TotalSeconds, cue.EnglishText, cue.SourceText,
                keepClip ? prior!.ClipRelativePath : null, keepClip ? prior!.ClipDurationSeconds : 0, cue.SpeakerId,
                cue.SpeakerId is not null && speakerVoiceMap.TryGetValue(cue.SpeakerId, out string? voice) ? voice : null);
        }).ToArray();
        int synthesized = 0, reused = 0, skipped = 0, completed = 0;
        SaveManifest(packStore, options, packDir, fingerprint, entries, false, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap);
        int consecutiveFailures = 0;
        object manifestGate = new();
        async Task ProcessCueAsync(int index)
        {
            ct.ThrowIfCancellationRequested();
            TranslatedCue cue = cues[index];
            string relative = Path.Combine("clips", $"cue_{index:D4}{extension}");
            string clipPath = Path.Combine(packDir, relative);
            try
            {
                if (LiveDubbingCoordinator.ShouldSkipUntranslatedCue(cue, options.TargetLanguage))
                {
                    lock (manifestGate) { skipped++; entries[index] = entries[index] with { ClipRelativePath = null, ClipDurationSeconds = 0 }; }
                    return;
                }

                DubbedClip clip;
                if (options.ResumeExisting && File.Exists(clipPath) && new FileInfo(clipPath).Length > 0)
                {
                    DubPackCueEntry? prior = index < (existing?.Cues.Count ?? 0) ? existing!.Cues[index] : null;
                    TimeSpan duration = prior?.ClipDurationSeconds > 0 ? TimeSpan.FromSeconds(prior.ClipDurationSeconds) : AudioDurationProbe.MeasureDuration(clipPath, cue.Duration);
                    string reusedVoice = cue.SpeakerId is not null && speakerVoiceMap.TryGetValue(cue.SpeakerId, out string? rv) ? rv : VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
                    clip = new DubbedClip(clipPath, duration, reusedVoice, options.BackendName, [], true);
                    lock (manifestGate) { reused++; consecutiveFailures = 0; }
                }
                else
                {
                    string text = options.TargetLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? VietnameseSpeechNormalizer.NormalizeForSpeech(cue.EnglishText) : cue.EnglishText;
                    if (string.IsNullOrWhiteSpace(text) || text.All(ch => !char.IsLetterOrDigit(ch)))
                    {
                        lock (manifestGate) { skipped++; entries[index] = entries[index] with { ClipRelativePath = null, ClipDurationSeconds = 0 }; }
                        return;
                    }
                    try
                    {
                        string voiceId = cue.SpeakerId is not null && speakerVoiceMap.TryGetValue(cue.SpeakerId, out string? mapped) ? mapped : VoiceCatalog.ResolveVoiceId(options.TargetLanguage, options.VoiceId);
                        string? referencePath = cue.SpeakerId is not null && references.TryGetValue(cue.SpeakerId, out SpeakerReferenceClip? reference) ? reference.WavPath : options.ReferenceAudioPath;
                        clip = await ttsProvider.SynthesizeAsync(new DubbingOptions(text, options.TargetLanguage, voiceId, options.BaseRate, referencePath), clipPath, ct).ConfigureAwait(false);
                        TimeSpan duration = clip.EstimatedDuration > TimeSpan.Zero ? clip.EstimatedDuration : AudioDurationProbe.MeasureDuration(clip.AudioPath, cue.Duration);
                        clip = clip with { EstimatedDuration = duration };
                        lock (manifestGate) { synthesized++; consecutiveFailures = 0; }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        bool abort;
                        lock (manifestGate) { skipped++; consecutiveFailures++; entries[index] = entries[index] with { ClipRelativePath = null, ClipDurationSeconds = 0 }; abort = consecutiveFailures >= 5; if (abort) SaveManifest(packStore, options, packDir, fingerprint, entries, false, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap); }
                        Report(progress, 4, "Synthesizing Dub", (index + 1) * 100.0 / Math.Max(1, cues.Count), index + 1, cues.Count, $"Skipped cue {index + 1}/{cues.Count} (TTS error)");
                        if (abort) throw new InvalidOperationException($"Dub preprocessing aborted after {consecutiveFailures} consecutive TTS errors: {ex.Message}", ex);
                        return;
                    }
                }
                lock (manifestGate) entries[index] = new DubPackCueEntry(cue.Start.TotalSeconds, cue.End.TotalSeconds, cue.EnglishText, cue.SourceText, relative, clip.EstimatedDuration.TotalSeconds, cue.SpeakerId, clip.VoiceId);
            }
            finally
            {
                lock (manifestGate)
                {
                    completed++;
                    if (completed % 5 == 0) SaveManifest(packStore, options, packDir, fingerprint, entries, false, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap);
                }
                Report(progress, 4, "Synthesizing Dub", (index + 1) * 100.0 / Math.Max(1, cues.Count), index + 1, cues.Count, $"Processed {index + 1}/{cues.Count}");
            }
        }
        try
        {
            int warmup = Math.Min(3, cues.Count);
            for (int index = 0; index < warmup; index++)
            {
                await ProcessCueAsync(index).ConfigureAwait(false);
            }
            int maxWorkers = options.BackendName is "VoxCpm2Local" or "VieNeuLocal" or "ChatterboxLocal" ? 1 : 3;
            using var semaphore = new SemaphoreSlim(maxWorkers, maxWorkers);
            var tasks = Enumerable.Range(warmup, Math.Max(0, cues.Count - warmup)).Select(async index =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try { await ProcessCueAsync(index).ConfigureAwait(false); }
                finally { semaphore.Release(); }
            }).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (manifestGate) SaveManifest(packStore, options, packDir, fingerprint, entries, false, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap);
            throw;
        }
        DubPackManifest manifest = BuildManifest(options, fingerprint, entries, true, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap);
        packStore.SaveManifestAtomic(packDir, manifest);
        return new VideoDubPreprocessResult(packDir, manifest, synthesized, reused, skipped);
    }

    public static IReadOnlyList<string> BuildDualTrackRemuxArguments(string sourceVideoPath, string dubbedAudioPath, string outputVideoPath, string targetLanguage = "vi", double duckThreshold = 0.015, double duckRatio = 12.0, string? instrumentalAudioPath = null, double backgroundGain = 0.85)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVideoPath); ArgumentException.ThrowIfNullOrWhiteSpace(dubbedAudioPath); ArgumentException.ThrowIfNullOrWhiteSpace(outputVideoPath);
        if (string.Equals(Path.GetFullPath(outputVideoPath), Path.GetFullPath(sourceVideoPath), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The output video must not overwrite the source video.");
        string iso3 = targetLanguage.ToLowerInvariant() switch { "vi" or "vie" => "vie", "en" or "eng" => "eng", "zh" or "zho" or "cmn" => "zho", "ja" or "jpn" => "jpn", "ko" or "kor" => "kor", _ => targetLanguage[..Math.Min(3, targetLanguage.Length)] };
        string lang = targetLanguage.ToUpperInvariant();
        string chain = "[1:a]aresample=48000,aformat=channel_layouts=stereo,highpass=f=85:poles=2,equalizer=f=2400:width_type=o:width=1.1:g=2.2,equalizer=f=4200:width_type=o:width=1.2:g=2.5,acompressor=threshold=0.08:ratio=2.4:attack=10:release=120:makeup=2.6,alimiter=level=false:limit=0.84:attack=2:release=40,asplit=2[dub][dubsc]";
        string filter = string.IsNullOrWhiteSpace(instrumentalAudioPath)
            ? $"[0:a]aresample=48000,aformat=channel_layouts=stereo[orig];{chain};[orig][dubsc]sidechaincompress=threshold={duckThreshold.ToString("0.###", CultureInfo.InvariantCulture)}:ratio={duckRatio.ToString("0.###", CultureInfo.InvariantCulture)}:attack=10:release=350[ducked];[ducked][dub]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[mixed]"
            : $"[2:a]aresample=48000,aformat=channel_layouts=stereo,volume={backgroundGain.ToString("0.###", CultureInfo.InvariantCulture)}[bgm];{chain};[bgm][dubsc]sidechaincompress=threshold=0.03:ratio=2.2:attack=15:release=300[ducked];[ducked][dub]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[mixed]";
        var args = new List<string> { "-y", "-v", "error", "-i", sourceVideoPath, "-i", dubbedAudioPath };
        if (!string.IsNullOrWhiteSpace(instrumentalAudioPath)) { args.Add("-i"); args.Add(instrumentalAudioPath); }
        args.AddRange(["-filter_complex", filter, "-map", "0:v:0", "-map", "[mixed]", "-map", "0:a:0", "-c:v", "copy", "-c:a:0", "aac", "-b:a:0", "192k", "-ar", "48000", "-ac", "2", "-c:a:1", "copy", "-disposition:a:0", "default", "-disposition:a:1", "0", "-metadata:s:a:0", $"language={iso3}", "-metadata:s:a:0", $"title=Dub ({lang})", "-metadata:s:a:1", "title=Original", outputVideoPath]);
        return args;
    }

    public async Task<string> MuxDubbedVideoAsync(string sourceVideoPath, IReadOnlyList<TranslatedCue> cues, IDubbingTtsProvider provider, DubbingClipCache cache, DubbedAudioExportOptions options, string outputVideoPath, IProgress<(int Done, int Total, string Status)>? progress = null, CancellationToken ct = default, string? instrumentalAudioPath = null, double backgroundGain = 0.85)
    {
        if (string.Equals(Path.GetFullPath(sourceVideoPath), Path.GetFullPath(outputVideoPath), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The output video must not overwrite the source video.");
        string tempWav = Path.Combine(Path.GetTempPath(), $"lumen2-dub-{Guid.NewGuid():N}.wav");
        try
        {
            await new DubbedAudioExporter().ExportAsync(cues, provider, cache, options with { TotalDuration = options.TotalDuration }, tempWav, progress, ct).ConfigureAwait(false);
            string ffmpeg = FfmpegAudioExtractor.FindFfmpegExecutable() ?? throw new InvalidOperationException("ffmpeg.exe is required for video remuxing.");
            using var process = new Process { StartInfo = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true } };
            foreach (string arg in BuildDualTrackRemuxArguments(sourceVideoPath, tempWav, outputVideoPath, options.TargetLanguage, instrumentalAudioPath: instrumentalAudioPath, backgroundGain: backgroundGain)) process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) throw new InvalidOperationException("Failed to start ffmpeg.exe.");
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException(stderr);
            return outputVideoPath;
        }
        finally { try { File.Delete(tempWav); } catch (IOException) { } }
    }

    private static void SaveManifest(DubPackStore store, VideoDubPreprocessOptions options, string dir, string fingerprint, IReadOnlyList<DubPackCueEntry> entries, bool completed, string? glossarySummary = null, string? vocalsRelativePath = null, string? instrumentalRelativePath = null, IReadOnlyDictionary<string, string>? speakerVoiceMap = null) => store.SaveManifestAtomic(dir, BuildManifest(options, fingerprint, entries, completed, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap));
    private static DubPackManifest BuildManifest(VideoDubPreprocessOptions options, string fingerprint, IReadOnlyList<DubPackCueEntry> entries, bool completed, string? glossarySummary = null, string? vocalsRelativePath = null, string? instrumentalRelativePath = null, IReadOnlyDictionary<string, string>? speakerVoiceMap = null)
    {
        long length = 0; try { length = new FileInfo(options.MediaPath).Length; } catch { }
        return new DubPackManifest(DubPackStore.CurrentSchemaVersion, fingerprint, Path.GetFileName(options.MediaPath), length, options.Duration.TotalSeconds, options.SourceLanguage, options.TargetLanguage, options.BackendName, options.VoiceId ?? string.Empty, options.ReferenceAudioPath ?? string.Empty, completed, DateTimeOffset.UtcNow, entries, glossarySummary, vocalsRelativePath, instrumentalRelativePath, speakerVoiceMap);
    }
    private static string BuildEvenTranscriptSample(IReadOnlyList<TranslatedCue> cues, int maxChars)
    {
        if (cues.Count == 0) return string.Empty;
        int stride = Math.Max(1, (int)Math.Ceiling(cues.Count / 80.0));
        var parts = new List<string>();
        int length = 0;
        for (int i = 0; i < cues.Count && length < maxChars; i += stride)
        {
            string line = (cues[i].SourceText ?? cues[i].EnglishText).Trim();
            if (line.Length == 0) continue;
            int take = Math.Min(line.Length, maxChars - length);
            parts.Add(line[..take]); length += take + 1;
        }
        return string.Join("\n", parts);
    }
    private static void Report(IProgress<VideoDubPreprocessProgress>? progress, int stage, string name, double percent, int done, int total, string text) => progress?.Report(new VideoDubPreprocessProgress(stage, 4, name, Math.Clamp(percent, 0, 100), done, total, text));
    private static bool SemanticEqual(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) && string.Equals(string.Join(' ', left.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), string.Join(' ', right.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), StringComparison.OrdinalIgnoreCase);
}
