namespace Lumen2.Core.Models;

/// <summary>
/// Represents an embedded audio, video, or subtitle stream reported by the media engine.
/// </summary>
/// <param name="Id">1-based track identifier used by libmpv <c>aid</c>/<c>sid</c>/<c>vid</c>.</param>
/// <param name="Type">Track category: <c>audio</c>, <c>sub</c>, or <c>video</c>.</param>
/// <param name="Language">ISO language code if present, otherwise empty string.</param>
/// <param name="Title">Track display title if present, otherwise empty string.</param>
/// <param name="IsSelected">True when currently active in playback.</param>
public sealed record MediaTrackInfo(
    long Id,
    string Type,
    string Language,
    string Title,
    bool IsSelected)
{
    /// <summary>Human-readable label suitable for context submenus.</summary>
    public string DisplayLabel
    {
        get
        {
            string desc = !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Language)
                ? $"{Title} [{Language}]"
                : !string.IsNullOrWhiteSpace(Title)
                    ? Title
                    : !string.IsNullOrWhiteSpace(Language)
                        ? Language.ToUpperInvariant()
                        : $"Track {Id}";

            return $"#{Id}: {desc}";
        }
    }
}
