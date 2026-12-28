namespace Lumen2.Translation;

public sealed record VocalSeparationResult(string VocalsPath, string InstrumentalPath, string BackendName, TimeSpan Elapsed);

public interface IVocalSeparator
{
    string BackendName { get; }
    bool IsAvailable { get; }
    Task<VocalSeparationResult> SeparateAsync(string sourceAudioPath, string outputDirectory, IProgress<string>? progress = null, CancellationToken ct = default);
}
