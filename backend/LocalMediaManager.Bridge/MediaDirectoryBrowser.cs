using System.Text.Json;

namespace LocalMediaManager.Bridge;

public sealed record MediaDirectoryItem(string Name, string Path);

public sealed record MediaDirectoryListing(
    bool Available,
    string Path,
    string Name,
    IReadOnlyList<MediaDirectoryItem> Directories,
    string? Message);

public sealed class MediaDirectoryBrowser
{
    private const string DefaultRoot = "/media-roots";
    private readonly string mediaRoot;
    private readonly IReadOnlyDictionary<string, string> rootLabels;
    private readonly bool standardDockerMode;

    public MediaDirectoryBrowser(string? configuredMediaMounts = null, bool standardDockerMode = false)
        : this(configuredMediaMounts, standardDockerMode, null)
    {
    }

    internal MediaDirectoryBrowser(string? configuredMediaMounts, bool standardDockerMode, string? rootOverride)
    {
        mediaRoot = string.IsNullOrWhiteSpace(rootOverride) ? DefaultRoot : Normalize(rootOverride, DefaultRoot) ?? ToPosix(Path.GetFullPath(rootOverride)).TrimEnd('/');
        this.standardDockerMode = standardDockerMode;
        try
        {
            rootLabels = JsonSerializer.Deserialize<Dictionary<string, string>>(configuredMediaMounts ?? "")
                ?.ToDictionary(item => item.Value, item => FriendlyRoot(item.Key), StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch { rootLabels = new Dictionary<string, string>(StringComparer.Ordinal); }
        // Dev/community Compose files may omit LMM_FNOS_MEDIA_MOUNTS even
        // though the kernel still knows the bind source. Recover friendly
        // labels from mountinfo so the picker never exposes the hash ID.
        if (rootLabels.Count == 0 && !OperatingSystem.IsWindows())
            rootLabels = ReadLinuxMountLabels();
    }

    private static IReadOnlyDictionary<string, string> ReadLinuxMountLabels()
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        try {
            if (!File.Exists("/proc/self/mountinfo")) return labels;
            foreach (string line in File.ReadLines("/proc/self/mountinfo")) {
                string[] fields = line.Split(' ');
                if (fields.Length < 5) continue;
                string mountPoint = UnescapeMountPath(fields[4]);
                if (!mountPoint.StartsWith(DefaultRoot + "/", StringComparison.Ordinal)) continue;
                string root = UnescapeMountPath(fields[3]);
                if (root.Length <= 1 || root == "/") continue;
                labels[mountPoint] = FriendlyRoot(root);
            }
        } catch {
            // Mount metadata is an optional display enhancement only.
        }
        return labels;
    }

    private static string UnescapeMountPath(string value) =>
        value.Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal);

    public MediaDirectoryListing List(string? requestedPath)
    {
        string? path = Normalize(requestedPath, mediaRoot);
        if (path is null)
            throw new ArgumentException("媒体目录必须位于 /media-roots 下。", nameof(requestedPath));
        string displayName = path == mediaRoot ? "媒体文件" : Path.GetFileName(path);
        // fnOS also runs Compose with LMM_DEPLOY_MODE=docker, but it supplies a
        // host-to-container label map. Only fall back to raw container names
        // for an unmanaged generic-Docker mount with no such map.
        if (standardDockerMode && rootLabels.Count == 0)
        {
            if (!Directory.Exists(path))
                return new(false, path, displayName, Array.Empty<MediaDirectoryItem>(),
                    "当前媒体存储尚未挂载，请在 Docker Compose 中将宿主机媒体目录挂载到 /media-roots/<名称> 后重启容器。");

            var dockerDirectories = EnumerateVisibleDirectories(path, useHostLabels: false);
            if (path == mediaRoot && dockerDirectories.Length == 0)
                return new(false, path, displayName, Array.Empty<MediaDirectoryItem>(),
                    "当前媒体存储尚未挂载，请在 Docker Compose 中将宿主机媒体目录挂载到 /media-roots/<名称>（例如 /volume1/movies:/media-roots/movies）后重启容器。");

            return new(true, path, displayName, dockerDirectories, null);
        }
        // The environment flag is a runtime hint written into Compose. It can
        // briefly lag behind the fnOS managed authorization mount after an
        // install, restart, or lifecycle reconcile. The authoritative local
        // state for this browser is the validated host-to-container mapping
        // plus the actual directory mount. Do not hide an already authorized
        // folder merely because the stale flag still says "0".
        if (rootLabels.Count == 0)
            return new(false, path, displayName, Array.Empty<MediaDirectoryItem>(),
                "当前媒体目录尚未授权。请点击应用内的「授权媒体目录」授权顶层媒体文件夹（或在 fnOS 应用设置 → 访问权限中勾选），授权后会在十余秒内自动同步挂载。");
        if (!Directory.Exists(path))
            return new(false, path, displayName, Array.Empty<MediaDirectoryItem>(),
                "当前媒体存储正在等待挂载生效。如刚完成授权，请稍候十余秒后刷新；如尚未授权，请点击「授权媒体目录」授权顶层媒体文件夹。");

        return new(true, path, displayName, EnumerateVisibleDirectories(path, useHostLabels: true), null);
    }

    private MediaDirectoryItem[] EnumerateVisibleDirectories(string path, bool useHostLabels) =>
        Directory.EnumerateDirectories(path)
            .Where(directory => !ShouldSkipDirectoryName(Path.GetFileName(directory)))
            .Select(directory => new MediaDirectoryItem(
                useHostLabels && path == mediaRoot && TryGetRootLabel(directory, out string label)
                    ? label
                    : Path.GetFileName(directory),
                ToPosix(directory)))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

    private bool TryGetRootLabel(string directory, out string label)
    {
        string relative = Path.GetRelativePath(mediaRoot, directory).Replace('\\', '/');
        string virtualPath = "/media-roots/" + relative.TrimStart('/');
        if (rootLabels.TryGetValue(virtualPath, out string? value) && !string.IsNullOrWhiteSpace(value)) {
            label = value;
            return true;
        }
        label = "";
        return false;
    }

    private static bool ShouldSkipDirectoryName(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || name.StartsWith('.')
        || name.Equals("@eaDir", StringComparison.OrdinalIgnoreCase)
        || name.Equals("#recycle", StringComparison.OrdinalIgnoreCase);

    internal static string? Normalize(string? value, string root = DefaultRoot)
    {
        if (string.IsNullOrWhiteSpace(value)) return root;
        string input = value.Trim().Replace('\\', '/');
        if (input.Equals(DefaultRoot, StringComparison.Ordinal)) return root;
        if (input.StartsWith(DefaultRoot + "/", StringComparison.Ordinal) && root != DefaultRoot)
            input = root + input[DefaultRoot.Length..];
        if (input.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..")) return null;
        string path = input.StartsWith('/')
            ? "/" + string.Join('/', input.Split('/', StringSplitOptions.RemoveEmptyEntries))
            : string.Join('/', input.Split('/', StringSplitOptions.RemoveEmptyEntries));
        return path.Equals(root, StringComparison.Ordinal) || path.StartsWith(root + "/", StringComparison.Ordinal) ? path : null;
    }

    private static string ToPosix(string path) => path.Replace('\\', '/');

    private static string FriendlyRoot(string hostPath)
    {
        string[] parts = hostPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string leaf = parts.LastOrDefault() ?? "媒体目录";
        if (parts.FirstOrDefault() is string volume && volume.StartsWith("vol", StringComparison.OrdinalIgnoreCase)
            && volume.Length > 3 && volume[3..].All(char.IsDigit))
            return parts.Length == 2
                ? $"存储空间 {volume[3..]} 根目录"
                : $"存储空间 {volume[3..]} · {leaf}";
        return leaf;
    }
}
