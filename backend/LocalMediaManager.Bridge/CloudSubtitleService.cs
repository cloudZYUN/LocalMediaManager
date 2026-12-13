using System.Text;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record CloudSubtitleContent(byte[] Content, string FileName, string ContentType);

/// <summary>On-demand cloud subtitles. Listing reads only database paths; file
/// bytes are fetched through the library's own direct/proxy channel and cached
/// in the LMM subtitle cache keyed by MovieId.</summary>
public sealed class CloudSubtitleService(
    string databasePath,
    RemoteConnectionService connections,
    MetadataProviderSettingsService settings,
    ResourceAccessTicketService tickets)
{
    public async Task<VideoSubtitleListDto> ListAsync(long movieId, long mediaFileId, CancellationToken token)
    {
        await using var db = new SqliteConnection($"Data Source={databasePath}");
        await db.OpenAsync(token);
        await using (var pragma = db.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT s.Id,s.FileName,s.Format
              FROM CloudSubtitleFiles s
              JOIN MediaFiles f ON f.Id=s.MediaFileId
             WHERE s.MovieId=$movie AND ($media=0 OR s.MediaFileId=$media)
             ORDER BY s.FileName
            """;
        command.Parameters.AddWithValueSafe("$movie", movieId);
        command.Parameters.AddWithValueSafe("$media", mediaFileId);
        var result = new List<VideoSubtitleTrackDto>();
        await using var reader = await command.ExecuteReaderAsync(token);
        int index = 0;
        while (await reader.ReadAsync(token)) {
            long id = reader.GetInt64(0);
            string name = reader.GetString(1);
            string format = reader.GetString(2);
            string ticket = tickets.Issue(movieId, "subtitle", TimeSpan.FromHours(6), "subtitle").Token;
            result.Add(new(index++, name, "外挂字幕", format, name,
                $"/api/media/{movieId}/cloud-subtitles/{id}/content?ticket={Uri.EscapeDataString(ticket)}",
                Source: "cloud", Deletable: false));
        }
        return new(result);
    }

    public async Task<CloudSubtitleContent> ReadAsync(long movieId, long subtitleId, CancellationToken token)
    {
        await using var db = new SqliteConnection($"Data Source={databasePath}");
        await db.OpenAsync(token);
        await using (var pragma = db.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT s.RelativePath,s.FileName,s.Format,s.MovieId,COALESCE(l.StorageType,'local'),
                   COALESCE(l.NetworkPolicy,'direct'),COALESCE(l.RemoteConnectionId,0)
              FROM CloudSubtitleFiles s
              JOIN MediaFiles f ON f.Id=s.MediaFileId
              LEFT JOIN Libraries l ON l.Id=f.LibraryId
             WHERE s.Id=$id AND s.MovieId=$movie
            """;
        command.Parameters.AddWithValueSafe("$id", subtitleId);
        command.Parameters.AddWithValueSafe("$movie", movieId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new KeyNotFoundException("字幕记录不存在。");
        string relativePath = reader.GetString(0);
        string fileName = reader.GetString(1);
        string format = reader.GetString(2);
        long connectionId = reader.GetInt64(6);
        if (!string.Equals(reader.GetString(4), "remote_cloud", StringComparison.OrdinalIgnoreCase) || connectionId <= 0)
            throw new InvalidOperationException("该字幕不属于远程网盘库。");
        RemoteConnectionRecord record = await connections.GetRecordAsync(connectionId, token)
            ?? throw new KeyNotFoundException("远程连接不存在。");
        RemoteStorageContext context = await connections.BuildContextAsync(record,
            CloudLibraryPolicy.ParseNetworkPolicy(reader.GetString(5)), token);
        IRemoteStorageProvider provider = RemoteStorageProviderFactory.Create(context, await settings.ReadNetworkAsync());
        await using RemoteReadResult read = await provider.OpenReadAsync(context, relativePath, null, token);
        const int MaxSubtitleBytes = 4 * 1024 * 1024;
        if (read.ContentLength is > MaxSubtitleBytes)
            throw new InvalidOperationException("字幕文件超过 4 MB 上限。");
        await using var buffer = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        int totalRead = 0;
        while (true) {
            int n = await read.Stream.ReadAsync(chunk.AsMemory(0, chunk.Length), token);
            if (n <= 0) break;
            totalRead += n;
            if (totalRead > MaxSubtitleBytes)
                throw new InvalidOperationException("字幕文件超过 4 MB 上限。");
            buffer.Write(chunk, 0, n);
        }
        string text = DecodeSubtitle(buffer.ToArray());
        string vtt = format.Equals("vtt", StringComparison.OrdinalIgnoreCase)
            ? (text.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ? text : "WEBVTT\n\n" + text)
            : (format.Equals("ass", StringComparison.OrdinalIgnoreCase) || format.Equals("ssa", StringComparison.OrdinalIgnoreCase))
                ? AssToVtt(text)
                : SrtToVtt(text);
        string outputName = Path.GetFileNameWithoutExtension(fileName) + ".vtt";
        await CacheAsync(movieId, outputName, vtt, token);
        return new(Encoding.UTF8.GetBytes(vtt), outputName, "text/vtt; charset=utf-8");
    }

    internal static string DecodeSubtitle(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try {
            return new UTF8Encoding(false, true).GetString(bytes);
        } catch (DecoderFallbackException) {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }

    private async Task CacheAsync(long movieId, string fileName, string content, CancellationToken token)
    {
        // Cache only under the LMM data root; never derive a folder from the
        // remote video path.
        string root = Path.Combine(Path.GetDirectoryName(databasePath) ?? AppContext.BaseDirectory, "cache", "subtitles", movieId.ToString());
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, Path.GetFileName(fileName));
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), token);
    }

    internal static string SrtToVtt(string value)
    {
        var builder = new StringBuilder("WEBVTT\n\n");
        foreach (string line in value.Replace("\r\n", "\n").Split('\n')) {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) { builder.AppendLine(); continue; }
            if (int.TryParse(trimmed, out _)) continue;
            builder.AppendLine(trimmed.Replace(',', '.'));
        }
        return builder.ToString();
    }

    internal static string AssToVtt(string value)
    {
        var builder = new StringBuilder("WEBVTT\n\n");
        bool events = false;
        foreach (string raw in value.Replace("\r\n", "\n").Split('\n')) {
            string line = raw.Trim();
            if (line.StartsWith("[", StringComparison.Ordinal)) { events = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!events || !line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split(',', 10);
            if (parts.Length < 10) continue;
            string start = AssTime(parts[1]);
            string end = AssTime(parts[2]);
            string text = System.Text.RegularExpressions.Regex.Replace(parts[9], @"\{[^}]*\}", "").Replace("\\N", "\n").Trim();
            builder.AppendLine($"{start} --> {end}");
            builder.AppendLine(text);
            builder.AppendLine();
        }
        return builder.ToString();
    }

    private static string AssTime(string value)
    {
        string[] parts = value.Trim().Split(':');
        if (parts.Length != 3) return "00:00:00.000";
        string[] secondParts = parts[2].Replace(',', '.').Split('.');
        string whole = secondParts[0].PadLeft(2, '0');
        string fraction = (secondParts.Length > 1 ? secondParts[1] : "0").PadRight(3, '0')[..3];
        return $"{parts[0].PadLeft(2, '0')}:{parts[1].PadLeft(2, '0')}:{whole}.{fraction}";
    }
}
