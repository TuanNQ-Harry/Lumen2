namespace Lumen2.Core.Models;

/// <summary>Applies a non-destructive temporary volume ducking multiplier on top of the user's base volume.</summary>
public interface IDuckingVolumeTarget
{
    /// <summary>Gets the current ducking multiplier in [0.0, 1.0].</summary>
    double DuckFactor { get; }

    /// <summary>Applies a temporary ducking multiplier in [0.0, 1.0] without modifying the user's base volume.</summary>
    void SetDuckFactor(double factor);

    /// <summary>Restores the ducking multiplier back to 1.0 immediately.</summary>
    void ResetDuck();
}

/// <summary>Audio-only playback handle used for live translated dubbing clips.</summary>
public interface IDubAudioPlayer : IDisposable
{
    /// <summary>Gets whether a dub clip is currently playing.</summary>
    bool IsPlaying { get; }

    /// <summary>Raised when the active dub clip finishes playing naturally.</summary>
    event Action? ClipFinished;

    /// <summary>Loads and plays a clip at the given volume [0..200] and pitch-preserving speed.</summary>
    void PlayClip(string audioPath, double volumePercent, double speed);

    /// <summary>Pauses or resumes the active dub clip.</summary>
    void SetPaused(bool paused);

    /// <summary>Stops the active dub clip immediately.</summary>
    void Stop();

    /// <summary>Updates active clip volume [0..200].</summary>
    void SetVolume(double volumePercent);

    /// <summary>Updates the active audio mastering profile.</summary>
    void SetAudioProfile(string profile) { }

    /// <summary>Updates the active mute state.</summary>
    void SetMuted(bool muted) { }

    /// <summary>Updates active clip playback speed (pitch-preserving).</summary>
    void SetSpeed(double speed);
}
