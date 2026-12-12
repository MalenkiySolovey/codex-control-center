using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Projects the qualified Store local-PNG history representation, including its materialized cache.</summary>
internal sealed class CodexWorkspacePngProjection(string stagedHome, string finalHome)
{
    internal const string AssetsDirectory = ".ccc-workspace-assets";
    private const int MaxRecordBytes = 32 * 1024 * 1024;
    private const string NativeTag = "<image name=[Image #";
    private const string PngUrl = "data:image/png;base64,";
    private readonly Dictionary<string, string> _assets = new(StringComparer.OrdinalIgnoreCase);
    private long _stagedBytes;

    internal void Discover(string sourceRollout, CancellationToken cancellationToken)
    {
        foreach (var bytes in ReadRecords(sourceRollout, cancellationToken))
            Visit(Parse(bytes), discover: true, historyCache: false);
    }

    // The materialized SQLite cursor is a byte offset in the *rollout*, not a line index.
    internal long? CopyRollout(string source, string destination, long? previousOffset, CancellationToken cancellationToken)
    {
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long inputOffset = 0;
        long? nextOffset = previousOffset == 0 ? 0 : null;
        foreach (var bytes in ReadRecords(source, cancellationToken))
        {
            var record = Parse(bytes);
            if (CodexWorkspaceResumePolicy.Project(record, out var changed))
            {
                if (Visit(record, discover: false, historyCache: false) || changed)
                    JsonSerializer.Serialize(output, record);
                else
                    output.Write(bytes);
                output.WriteByte((byte)'\n');
            }
            inputOffset += bytes.Length + 1L;
            if (previousOffset == inputOffset) nextOffset = output.Position;
        }
        if (previousOffset.HasValue && nextOffset is null)
            throw new InvalidDataException("A native history cursor is not aligned with its rollout.");
        return nextOffset;
    }

    internal string CopyHistoryItem(string original)
    {
        var record = Parse(original);
        return Visit(record, discover: false, historyCache: true) ? record.ToJsonString() : original;
    }

    private bool Visit(JsonNode node, bool discover, bool historyCache)
    {
        if (node is JsonArray array)
        {
            var changed = false;
            foreach (var child in array)
                if (child is not null) changed |= Visit(child, discover, historyCache);
            return changed;
        }
        if (node is not JsonObject obj) return false;
        var type = Text(obj["type"]);
        var modified = false;
        if (type is "local_image" or "localImage")
        {
            var path = QualifiedPath(Text(obj["path"]));
            if (!discover)
            {
                obj["path"] = Resolve(path);
                modified = true;
            }
        }
        else if (type is "local_audio" or "localAudio" or "audio" or "input_audio" or "input_file" or "file" or "attachment")
            throw Unsupported();
        else if (type is "input_image" or "image")
        {
            // Never allow the destination to retrieve a network URL or a source-account file ID.
            var url = Text(obj["image_url"]) ?? Text(obj["url"]);
            if (HasValue(obj["file_id"]) || HasValue(obj["fileId"]) || !IsInlineImage(url)) throw Unsupported();
        }
        else if (type == "user_message" && !historyCache)
        {
            foreach (var field in new[] { "file_ids", "audio", "audio_references", "local_audio" })
                if (HasValue(obj[field])) throw Unsupported();
            if (obj["images"] is JsonArray images && images.Any(value => !IsInlineImage(Text(value)))) throw Unsupported();
            if (obj["local_images"] is JsonArray local)
            {
                for (var i = 0; i < local.Count; i++)
                {
                    var path = QualifiedPath(Text(local[i]));
                    if (!discover) local[i] = Resolve(path);
                }
                modified |= !discover && local.Count != 0;
            }
        }

        if (type == "message" && obj["content"] is JsonArray content)
        {
            for (var i = 0; i < content.Count; i++)
            {
                if (content[i] is not JsonObject marker || Text(marker["type"]) != "input_text" ||
                    Text(marker["text"]) is not { } tag || !tag.StartsWith(NativeTag, StringComparison.Ordinal)) continue;
                const string pathAttribute = "] path=\"";
                var start = tag.IndexOf(pathAttribute, NativeTag.Length, StringComparison.Ordinal);
                if (start <= NativeTag.Length || !tag.EndsWith("\">", StringComparison.Ordinal) ||
                    tag.AsSpan(NativeTag.Length, start - NativeTag.Length).ContainsAnyExceptInRange('0', '9') ||
                    i + 2 >= content.Count || content[i + 1] is not JsonObject image || Text(image["type"]) != "input_image" ||
                    content[i + 2] is not JsonObject end || Text(end["type"]) != "input_text" || Text(end["text"]) != "</image>" ||
                    Text(obj["role"]) != "user")
                    throw Unsupported();
                start += pathAttribute.Length;
                var path = QualifiedPath(tag[start..^2]);
                var data = Text(image["image_url"]);
                if (discover) Stage(path, data);
                else
                {
                    marker["text"] = tag[..start] + Resolve(path) + "\">";
                    modified = true;
                }
            }
        }
        // Walk nested response/compaction items as well as structured native events. No
        // substring replacements in chat text, shell output, or unknown path properties.
        foreach (var property in obj)
            if (property.Value is JsonArray or JsonObject) modified |= Visit(property.Value, discover, historyCache);
        return modified;
    }

    private void Stage(string path, string? data)
    {
        if (data is null || !data.StartsWith(PngUrl, StringComparison.Ordinal) || data.Length > 23_000_000) throw Unsupported();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data[PngUrl.Length..]); }
        catch (FormatException) { throw Unsupported(); }
        ValidatePng(bytes);
        var name = Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".png";
        if (_assets.TryGetValue(path, out var existing))
        {
            if (existing != name) throw Unsupported(); // same path, different historical contents
            return;
        }
        var directory = Path.Combine(stagedHome, AssetsDirectory);
        var file = Path.Combine(directory, name);
        CodexProfileFiles.ValidateLocalPath(file);
        if (!File.Exists(file))
        {
            _stagedBytes += bytes.Length;
            if (_stagedBytes > 512L * 1024 * 1024) throw Unsupported();
            Directory.CreateDirectory(directory);
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        _assets.Add(path, name);
    }

    private string Resolve(string key) => _assets.TryGetValue(key, out var asset)
        ? Path.Combine(finalHome, AssetsDirectory, asset) : throw Unsupported();

    private static string QualifiedPath(string? path)
    {
        // Match only the emitted on-disk Windows representation. The source reference
        // is only an identifier; never open it (even if it points inside the workspace).
        if (string.IsNullOrEmpty(path) || path.Length < 8 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || path.AsSpan(3).ContainsAny('"', ':', '/') || path.Any(char.IsControl) ||
            !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            path[3..].Split(Path.DirectorySeparatorChar).Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' '))) throw Unsupported();
        return path;
    }

    private static void ValidatePng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 45 or > 16 * 1024 * 1024 ||
            !bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is 0 or > 16384 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is 0 or > 16384)
            throw Unsupported();
        var sawData = false;
        for (var offset = 8; offset <= bytes.Length - 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) throw Unsupported();
            var kind = bytes.Slice(offset + 4, 4);
            offset += 12 + (int)length;
            if (kind.SequenceEqual("IDAT"u8) && length > 0) sawData = true;
            if (kind.SequenceEqual("IEND"u8) && sawData && length == 0 && offset == bytes.Length) return;
        }
        throw Unsupported();
    }

    private static IEnumerable<byte[]> ReadRecords(string path, CancellationToken cancellationToken)
    {
        CodexProfileFiles.ValidateLocalPath(path);
        using var input = new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), 64 * 1024);
        using var line = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var start = 0; start < count;)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                var length = (newline < 0 ? count : newline) - start;
                if (line.Length + length > MaxRecordBytes) throw Unsupported();
                line.Write(buffer, start, length);
                if (newline < 0) break;
                yield return line.ToArray();
                line.SetLength(0);
                start = newline + 1;
            }
        }
        if (line.Length != 0) throw new InvalidDataException("The native rollout has an incomplete final record.");
    }

    private static JsonObject Parse(byte[] json)
    {
        try { return JsonNode.Parse(json) is JsonObject record ? record : throw Unsupported(); }
        catch (JsonException) { throw Unsupported(); }
    }

    private static JsonObject Parse(string json)
    {
        try { return JsonNode.Parse(json) is JsonObject record ? record : throw Unsupported(); }
        catch (JsonException) { throw Unsupported(); }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool HasValue(JsonNode? node) => node is not null && (node is not JsonArray array || array.Count != 0);
    private static bool IsInlineImage(string? value) => value is not null &&
        (value.StartsWith(PngUrl, StringComparison.Ordinal) || value.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) ||
         value.StartsWith("data:image/webp;base64,", StringComparison.Ordinal) || value.StartsWith("data:image/gif;base64,", StringComparison.Ordinal));
    private static InvalidDataException Unsupported() => new("The native history contains an attachment or record that has not been qualified for offline transfer.");
}
