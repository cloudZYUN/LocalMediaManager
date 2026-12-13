using System.Text;

namespace LocalMediaManager.Bridge;

/// <summary>Short-lived sibling paths and UTF-8-safe resource file names.
/// Temporary names are deliberately independent from the (possibly 244-byte)
/// target name so Linux ext4/btrfs 255-byte NAME_MAX is never exceeded by an
/// extra suffix.</summary>
public static class FileMutationPaths
{
    public const int SafeNameBytes = 180;

    public static string TempPath(string targetPath)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        return Path.Combine(directory, $".lmmtmp-{Guid.NewGuid().ToString("N")[..12]}.tmp");
    }

    public static string BackupPath(string targetPath)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        return Path.Combine(directory, $".lmmbak-{Guid.NewGuid().ToString("N")[..12]}.tmp");
    }

    public static string SafePath(string targetPath, int maxBytes = SafeNameBytes)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        return Path.Combine(directory, SafeFileName(Path.GetFileName(targetPath), maxBytes));
    }

    public static string SafeFileName(string fileName, int maxBytes = SafeNameBytes)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return fileName;
        string extension = Path.GetExtension(fileName);
        int extensionBytes = Encoding.UTF8.GetByteCount(extension);
        if (extensionBytes + 2 >= maxBytes) {
            extension = TruncateUtf8(extension, Math.Max(1, maxBytes / 4));
            extensionBytes = Encoding.UTF8.GetByteCount(extension);
        }
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int budget = Math.Max(1, maxBytes - extensionBytes);
        string safeStem = TruncateUtf8(stem, budget);
        if (safeStem.Length == 0) safeStem = "file";
        return safeStem + extension;
    }

    public static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        var builder = new StringBuilder();
        int used = 0;
        foreach (Rune rune in value.EnumerateRunes()) {
            int bytes = rune.Utf8SequenceLength;
            if (used + bytes > maxBytes) break;
            builder.Append(rune.ToString());
            used += bytes;
        }
        return builder.ToString();
    }
}
