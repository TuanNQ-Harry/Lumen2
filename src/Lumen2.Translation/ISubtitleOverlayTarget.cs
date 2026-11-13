namespace Lumen2.Translation;

/// <summary>
/// Target capable of rendering and clearing ASS dialogue overlays (adapted to libmpv osd-overlay).
/// </summary>
public interface ISubtitleOverlayTarget
{
    /// <summary>Renders ASS dialogue event text on the given overlay slot.</summary>
    void SetAssOverlay(int overlayId, string assEventsData, int resX = 1280, int resY = 720);

    /// <summary>Clears any active overlay on the given slot.</summary>
    void ClearAssOverlay(int overlayId);
}
