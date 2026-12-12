using System.Globalization;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>First-start project state for a vacant 26.1209.2770.0 home, built only from the projected registry.</summary>
internal static class CodexWorkspaceSidebar
{
    internal static void Prepare(CodexWorkspaceSqlite db, string stagedHome)
    {
        var projects = new Dictionary<string, object>(StringComparer.Ordinal);
        var order = new List<string>();
        var roots = db.Read("SELECT project_id,path FROM main.project_roots ORDER BY project_id,position")
            .ToLookup(row => row[0], row => row[1], StringComparer.Ordinal);
        foreach (var row in db.Read("""
            SELECT id,name,cast(created_at_ms AS text),cast(updated_at_ms AS text)
            FROM main.projects ORDER BY position,id
            """))
        {
            if (row is not [string id, string name, string created, string updated] ||
                !Guid.TryParseExact(id, "D", out _) || string.IsNullOrWhiteSpace(name) ||
                !long.TryParse(created, NumberStyles.None, CultureInfo.InvariantCulture, out var createdAt) ||
                !long.TryParse(updated, NumberStyles.None, CultureInfo.InvariantCulture, out var updatedAt))
                throw new InvalidDataException("This project cannot be shown in a new Desktop profile.");
            var rootPaths = roots[id].ToArray();
            foreach (var path in rootPaths)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                    throw new InvalidDataException("A project root is not a local absolute path.");
                CodexProfileFiles.ValidateLocalPath(path);
            }
            // Use the server id as the local id. Desktop resolves it directly during
            // initializeProjects, without importing by name, path or an old host key.
            projects.Add(id, new { id, name, rootPaths, createdAt, updatedAt });
            order.Add(id);
        }

        var assignments = new Dictionary<string, object>(StringComparer.Ordinal);
        var hosts = new Dictionary<string, string>(StringComparer.Ordinal);
        var pinned = new List<string>();
        foreach (var row in db.Read("""
            SELECT id,project_id,cast(is_pinned AS text) FROM main.threads
            ORDER BY section_position,recency_at_ms DESC,id
            """))
        {
            if (row is not [string threadId, _, "0" or "1"] || !Guid.TryParseExact(threadId, "D", out _))
                throw new InvalidDataException("A thread has invalid sidebar metadata.");
            if (row[1] is string projectId)
            {
                if (!projects.ContainsKey(projectId))
                    throw new InvalidDataException("A thread references an unavailable project.");
                assignments.Add(threadId, new { projectKind = "local", projectId });
                hosts.Add(threadId, "local");
            }
            if (row[2] == "1") pinned.Add(threadId);
        }

        if (projects.Count == 0 && pinned.Count == 0) return;
        var pathToState = Path.Combine(stagedHome, ".codex-global-state.json");
        CodexProfileFiles.ValidateLocalPath(pathToState);
        using var output = new FileStream(pathToState, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, new Dictionary<string, object>
        {
            ["local-projects"] = projects,
            ["project-order"] = order,
            ["thread-project-assignments"] = assignments,
            ["thread-project-membership-host-ids"] = hosts,
            ["pinned-thread-ids"] = pinned,
        });
        output.Flush(flushToDisk: true);
    }
}
