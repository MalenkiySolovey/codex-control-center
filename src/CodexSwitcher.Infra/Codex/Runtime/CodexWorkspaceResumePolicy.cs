using System.Text.Json.Nodes;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Initial policy for a new offline copy only. Never applied to an existing profile.</summary>
internal static class CodexWorkspaceResumePolicy
{
    internal const string Approval = "on-request";
    internal const string ReadOnly = """
        {"type":"managed","file_system":{"type":"restricted","entries":[{"path":{"type":"special","value":{"kind":"root"}},"access":"read"}]},"network":"restricted"}
        """;

    // 0.177.1 prefers owned settings checkpoints to newer turn contexts, even after a fork.
    // These are profile preferences (model, reviewer, service tier, grants), not chat items.
    // Omit them from the new copy. Keep the turns and replace the legacy resume fallback.
    internal static bool Project(JsonObject record, out bool changed)
    {
        changed = false;
        if (record["type"] is not JsonValue kind || !kind.TryGetValue<string>(out var type)) return true;
        if (type == "event_msg" && record["payload"] is JsonObject message &&
            message["type"] is JsonValue name && name.TryGetValue<string>(out var eventType) &&
            eventType == "thread_settings_applied")
            return false;
        if (type != "turn_context") return true;
        if (record["payload"] is not JsonObject context || context["approval_policy"] is null ||
            context["permission_profile"] is not JsonObject)
            throw new InvalidDataException("This turn uses an unsupported native permission format.");
        context.Remove("active_permission_profile");
        context["approval_policy"] = Approval;
        context["approvals_reviewer"] = "user";
        context["permission_profile"] = JsonNode.Parse(ReadOnly);
        context["sandbox_policy"] = new JsonObject { ["type"] = "read-only" };
        changed = true;
        return true;
    }
}
