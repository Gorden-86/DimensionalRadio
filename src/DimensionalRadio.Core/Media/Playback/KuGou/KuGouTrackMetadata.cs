namespace DimensionalRadio.Core.Media.Playback;

internal static class KuGouTrackMetadata
{
    internal static bool TryParse(string? caption, out string title, out string artist)
    {
        title = artist = string.Empty;
        const string suffix = " - 酷狗音乐";
        var text = caption?.Trim();
        if (text is null || !text.EndsWith(suffix, StringComparison.Ordinal)) return false;
        text = text[..^suffix.Length].Trim();
        if (text.Length == 0) return false;
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0)
        {
            artist = text[..separator].Trim().Replace('、', ',');
            title = text[(separator + 3)..].Trim();
        }
        else title = text;
        return title.Length > 0;
    }
}
