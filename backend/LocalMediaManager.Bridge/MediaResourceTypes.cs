namespace LocalMediaManager.Bridge;

/// <summary>
/// Single classification for media resources stored under MediaStorage.
/// Health analysis and repair must not maintain separate filename rules.
/// </summary>
internal static class MediaResourceTypes
{
    public static readonly string[] Repair = ["Poster", "Fanart", "Preview", "Screenshot", "NFO"];

    public static readonly string[] Health = ["Poster", "Fanart", "Thumbnail", "GeneratedCard", "Preview", "Screenshot", "GIF", "NFO"];

    public static string? ClassifyFile(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        if (name.EndsWith("-poster", StringComparison.OrdinalIgnoreCase)) return "Poster";
        if (name.EndsWith("-thumb", StringComparison.OrdinalIgnoreCase)) return "Thumbnail";
        if (name.EndsWith("-fanart", StringComparison.OrdinalIgnoreCase)) return "Fanart";
        if (name.EndsWith("-wallcrop", StringComparison.OrdinalIgnoreCase)) return "GeneratedCard";
        if (name.Contains("-preview-", StringComparison.OrdinalIgnoreCase)) return "Preview";
        if (name.Contains("-screenshot-", StringComparison.OrdinalIgnoreCase)) return "Screenshot";
        if (Path.GetExtension(file).Equals(".nfo", StringComparison.OrdinalIgnoreCase)) return "NFO";
        if (Path.GetExtension(file).Equals(".gif", StringComparison.OrdinalIgnoreCase)) return "GIF";
        return null;
    }
}

internal static class MediaFileExtensions
{
    public static readonly HashSet<string> PlayableVideoExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".mp4", ".m4v", ".mkv", ".avi", ".wmv", ".mov", ".ts", ".m2ts", ".flv", ".webm", ".vob", ".mpg", ".mpeg", ".iso", ".rmvb",
    };

    public static readonly HashSet<string> LibraryVideoExtensions = new(
        PlayableVideoExtensions,
        StringComparer.OrdinalIgnoreCase);

    public static readonly HashSet<string> FilenameStripExtensions = new(
        LibraryVideoExtensions.Concat([".strm", ".nfo"]),
        StringComparer.OrdinalIgnoreCase);

    public static bool IsPlayableVideoFile(string path) =>
        PlayableVideoExtensions.Contains(Path.GetExtension(path));

    public static bool IsLibraryVideoFile(string path) =>
        LibraryVideoExtensions.Contains(Path.GetExtension(path));

    public static bool IsDiscImageFile(string path) =>
        Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase);

    public static string StripKnownExtension(string value)
    {
        string normalized = (value ?? string.Empty).Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        string name = (slash >= 0 ? normalized[(slash + 1)..] : normalized).Trim();
        int dot = name.LastIndexOf('.');
        return dot > 0 && FilenameStripExtensions.Contains(name[dot..]) ? name[..dot].Trim() : name;
    }
}
