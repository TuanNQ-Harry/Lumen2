using Lumen2.Playback;
using Lumen2.Translation;

namespace Lumen2.App.Services;

/// <summary>Bridges live translation ASS overlays to an active <see cref="MpvPlayer"/> instance.</summary>
public sealed class MpvSubtitleOverlayTarget : ISubtitleOverlayTarget
{
    private readonly MpvPlayer _player;

    /// <summary>Initializes an overlay target backed by <paramref name="player"/>.</summary>
    public MpvSubtitleOverlayTarget(MpvPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        _player = player;
    }

    /// <inheritdoc />
    public void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720)
    {
        if (!_player.IsInitialized)
        {
            return;
        }

        try
        {
            _player.SetAssOverlay(overlayId, assEventsData, resX, resY);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public void ClearAssOverlay(int overlayId)
    {
        if (!_player.IsInitialized)
        {
            return;
        }

        try
        {
            _player.ClearAssOverlay(overlayId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }
}
