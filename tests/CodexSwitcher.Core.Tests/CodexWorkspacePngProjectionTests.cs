using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexWorkspacePngProjectionTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string PathReference = @"C:\offline-fixture\original image.png";

    [Fact]
    public void TransferResetsOnlyNativeResumeSettingsAndRebasesOffsetAfterOmittedCheckpoint()
    {
        using var temp = new TempDir();
        const string turn = """{"type":"turn_context","payload":{"approval_policy":"never","permission_profile":{"type":"disabled"},"active_permission_profile":{"id":"custom"},"model":"past"}}""";
        const string checkpoint = """{"type":"event_msg","payload":{"type":"thread_settings_applied","thread_settings":{"approval_policy":"never"}}}""";
        const string message = """{"type":"response_item","payload":{"type":"message","text":"thread_settings_applied"}}""";
        var source = temp.Combine("original");
        var target = temp.Combine("copy");
        var prefix = turn + "\n" + checkpoint + "\n";
        File.WriteAllText(source, prefix + message + "\n");
        var converter = new CodexWorkspacePngProjection(temp.Combine("stage"), temp.Combine("final"));
        var offset = converter.CopyRollout(source, target, Encoding.UTF8.GetByteCount(prefix), default);
        Assert.Equal(prefix + message + "\n", File.ReadAllText(source));
        var lines = File.ReadAllLines(target);
        Assert.Equal(2, lines.Length);
        Assert.Equal(message, lines[1]);
        Assert.Equal(Encoding.UTF8.GetByteCount(lines[0] + "\n"), offset);
        using var projected = JsonDocument.Parse(lines[0]);
        var payload = projected.RootElement.GetProperty("payload");
        Assert.Equal("past", payload.GetProperty("model").GetString());
        Assert.Equal("on-request", payload.GetProperty("approval_policy").GetString());
        Assert.Equal("user", payload.GetProperty("approvals_reviewer").GetString());
        Assert.Equal("read-only", payload.GetProperty("sandbox_policy").GetProperty("type").GetString());
        Assert.Equal("restricted", payload.GetProperty("permission_profile").GetProperty("network").GetString());
        Assert.False(payload.TryGetProperty("active_permission_profile", out _));
    }

    [Fact]
    public void QualifiedPngUsesEmbeddedBytesAndRebasesNativeAndMaterializedHistory()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var staged = Directory.CreateDirectory(temp.Combine("staged")).FullName;
        var final = temp.Combine("different final path");
        var source = temp.Combine("source.jsonl");
        var output = temp.Combine("target.jsonl");
        var sourceMessage = Message(PathReference, Png);
        var nativeEvent = JsonSerializer.Serialize(new
        {
            type = "event_msg",
            payload = new { type = "item_completed", item = new { type = "UserMessage", content = new[] { new { type = "local_image", path = PathReference } } } },
        });
        var text = JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "normal_text", text = PathReference } });
        var original = string.Join('\n', nativeEvent, sourceMessage, text, string.Empty);
        File.WriteAllText(source, original);
        var converter = new CodexWorkspacePngProjection(staged, final);

        converter.Discover(source, default);
        var offset = converter.CopyRollout(source, output, Encoding.UTF8.GetByteCount(nativeEvent + "\n"), default);
        var cache = converter.CopyHistoryItem(JsonSerializer.Serialize(new
        {
            type = "userMessage", content = new[] { new { type = "localImage", detail = (string?)null, path = PathReference } },
        }));

        var bytes = Convert.FromBase64String(Png);
        var name = Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".png";
        var asset = Path.Combine(staged, CodexWorkspacePngProjection.AssetsDirectory, name);
        var rebased = Path.Combine(final, CodexWorkspacePngProjection.AssetsDirectory, name);
        Assert.Equal(bytes, File.ReadAllBytes(asset));
        Assert.False(Directory.Exists(final));
        Assert.Equal(original, File.ReadAllText(source));
        var lines = File.ReadAllLines(output);
        Assert.Equal(text, lines[2]);
        Assert.Equal(Encoding.UTF8.GetByteCount(lines[0] + "\n"), offset);
        using var evt = JsonDocument.Parse(lines[0]);
        Assert.Equal(rebased, evt.RootElement.GetProperty("payload").GetProperty("item").GetProperty("content")[0].GetProperty("path").GetString());
        using var message = JsonDocument.Parse(lines[1]);
        var content = message.RootElement.GetProperty("payload").GetProperty("content");
        Assert.Equal($"<image name=[Image #1] path=\"{rebased}\">", content[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64," + Png, content[1].GetProperty("image_url").GetString());
        using var item = JsonDocument.Parse(cache);
        Assert.Equal(rebased, item.RootElement.GetProperty("content")[0].GetProperty("path").GetString());
    }

    [Theory]
    [InlineData("{\"type\":\"image\",\"url\":\"https://example.invalid/png\"}")]
    [InlineData("{\"type\":\"input_image\",\"file_id\":\"source-only\"}")]
    [InlineData("{\"type\":\"localAudio\",\"path\":\"source-only\"}")]
    [InlineData("{\"type\":\"localImage\",\"path\":\"preview.png\"}")]
    [InlineData("{\"type\":\"localImage\",\"path\":\"C:\\\\fixture\\\\preview.png:stream\"}")]
    [InlineData("{\"type\":\"localImage\",\"path\":\"C:\\\\fixture\\\\preview.png\"}")]
    public void UnsupportedAndUncorroboratedHistoryItemsFailClosed(string item)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var converter = new CodexWorkspacePngProjection(temp.Combine("staging"), temp.Combine("final"));
        var error = Assert.Throws<InvalidDataException>(() => converter.CopyHistoryItem(item));
        Assert.DoesNotContain("source-only", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(temp.Combine("staging")));
    }

    [Fact]
    public void FakeImageDataAndNonBoundaryCursorAreRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = temp.Combine("source.jsonl");
        var converter = new CodexWorkspacePngProjection(temp.Combine("staging"), temp.Combine("final"));
        File.WriteAllText(source, Message(PathReference, "dGVzdA==") + "\n");
        Assert.Throws<InvalidDataException>(() => converter.Discover(source, default));
        Assert.False(Directory.Exists(temp.Combine("staging")));
        File.WriteAllText(source, "{\"type\":\"event_msg\"}\n");
        Assert.Throws<InvalidDataException>(() => converter.CopyRollout(source, temp.Combine("staged"), 2, default));
    }

    private static string Message(string path, string data) => JsonSerializer.Serialize(new
    {
        type = "response_item",
        payload = new
        {
            type = "message", role = "user", content = new object[]
            {
                new { type = "input_text", text = $"<image name=[Image #1] path=\"{path}\">" },
                new { type = "input_image", image_url = "data:image/png;base64," + data },
                new { type = "input_text", text = "</image>" },
            },
        },
    });
}
