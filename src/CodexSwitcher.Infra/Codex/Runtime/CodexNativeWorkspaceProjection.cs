using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Prepares the qualified native portion of an offline copy. Does not publish or launch it.</summary>
/// <remarks>The caller must prove the source is stopped and own the private batch directory for the entire transfer.</remarks>
internal static class CodexNativeWorkspaceProjection
{
    private static readonly Database State = new("state_5.sqlite",
        "0bd8b5be62466ab6520378ed502d9d6064510b429e5f321bc4189e5690c955f1",
        "7fb63eb2800d4f6c0ac114e1f0c7f09120a20c364fed8a9395d78bc7f4e42dba");
    private static readonly Database Goals = new("goals_1.sqlite",
        "e7184f82e8ad52f70d9f277ae0ac802f035aee86f211bdc96782c8dc21addaa2",
        "acaa07b8ccad7e041e610c1332cbb4988e279b76fa42e9964d448d47453f8293");
    private static readonly Database History = new("thread_history_1.sqlite",
        "19feaa4875a777453dfffbb3eae3e4a1b5caa7ae71c6d8aba7299701d1c66116",
        "3127a263f70acd018d915af1d2088a1bc8b6a865893f70c6e4622250a5e92a5e");
    private static readonly Database Queue = new("queue_1.sqlite",
        "2b1c6438804d15ad2b5bc539becd7a15d1a0297a71c3607a630517b3f710c983",
        "0e317f8dcf9eac23d011a74db4b87a10db47f074efb360b8dcd461918068b3fe");
    private static readonly Database[] Databases = [State, Goals, History, Queue];
    private static readonly string[] DatabaseSuffixes = ["", "-wal", "-shm", "-journal"];

    internal static string Prepare(CodexManagedWorkspace source, string sqliteHome, string batchDirectory,
        string finalHome, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var path in new[] { source.RootDirectory, sqliteHome, batchDirectory, finalHome })
            CodexProfileFiles.ValidateLocalPath(path);
        RequireDisjoint(source.RootDirectory, batchDirectory);
        RequireDisjoint(sqliteHome, batchDirectory);
        RequireDisjoint(source.RootDirectory, finalHome);
        RequireDisjoint(sqliteHome, finalHome);
        RequireDisjoint(batchDirectory, finalHome);
        if (!Directory.Exists(batchDirectory) || Directory.EnumerateFileSystemEntries(batchDirectory).Any())
            throw new IOException("Transfer staging must be an existing empty private directory.");
        if (File.Exists(finalHome) || Directory.Exists(finalHome))
            throw new IOException("The intended workspace destination is already occupied.");

        using var writerFence = CodexNativeWorkspaceWriterFence.Acquire(source);
        var backups = Directory.CreateDirectory(Path.Combine(batchDirectory, "snapshots")).FullName;
        var staged = new CodexManagedWorkspace(Directory.CreateDirectory(Path.Combine(batchDirectory,
            CodexWorkspaceCopyPublication.WorkspaceDirectoryName)).FullName);
        try
        {
            foreach (var database in Databases)
                CodexSqliteSnapshot.CopyToStaging(Path.Combine(sqliteHome, database.Name), Path.Combine(backups, database.Name), cancellationToken);
            ProjectWorkspace(source, staged, backups, finalHome, cancellationToken);
        }
        finally
        {
            // Raw snapshots may contain source-only private metadata. Keep only the projected workspace.
            foreach (var database in Databases)
            foreach (var suffix in DatabaseSuffixes)
            {
                var path = Path.Combine(backups, database.Name + suffix);
                CodexProfileFiles.ValidateLocalPath(path);
                File.Delete(path);
            }
            Directory.Delete(backups);
        }

        return staged.RootDirectory;
    }

    private static void ProjectWorkspace(CodexManagedWorkspace source, CodexManagedWorkspace staged, string backups,
        string finalHome, CancellationToken cancellationToken)
    {
        using (var queue = new CodexWorkspaceSqlite(Path.Combine(backups, Queue.Name)))
        {
            ValidateSchema(queue, Queue, "main");
            RequireEmpty(queue, "SELECT 1 FROM queued_items LIMIT 1", "The source has queued input.");
        }

        var cursorOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var history = new CodexWorkspaceSqlite(Path.Combine(backups, History.Name)))
        {
            ValidateSchema(history, History, "main");
            foreach (var row in history.Read("SELECT thread_id,cast(next_rollout_byte_offset AS text) FROM thread_history_projection_state"))
            {
                if (row is not [string threadId, string offset] ||
                    !long.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) ||
                    !cursorOffsets.TryAdd(threadId, cursor))
                    throw new InvalidDataException("The native history has an invalid rollout cursor.");
            }
        }
        var projectedOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        var images = new CodexWorkspacePngProjection(staged.RootDirectory, finalHome);
        var knownThreads = new HashSet<string>(StringComparer.Ordinal);
        Project(State, backups, staged, destination =>
        {
            RequireEmpty(destination, "SELECT 1 FROM incoming.thread_attachments LIMIT 1",
                "The source has attachments that have not been qualified for offline transfer.");
            RequireEmpty(destination, "SELECT 1 FROM incoming.thread_dynamic_tools LIMIT 1",
                "The source has thread-local tool bindings that have not been qualified for offline transfer.");

            CopyProjectRows(destination);
            CopyTables(destination, "thread_sections");
            CopyThreadRows(destination);
            CopyTables(destination, "thread_read_receipts", "thread_spawn_edges");
            var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rollouts = new List<(string Id, string Original, string Relative)>();
            foreach (var row in destination.Read("SELECT id,rollout_path,cast(archived AS text) FROM threads"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row is not [string id, string path, "0" or "1"] || !Guid.TryParse(id, out _) || !knownThreads.Add(id))
                    throw new InvalidDataException("The source has an invalid native thread record.");
                var archived = row[2] == "1";
                var original = source.ResolveRolloutPath(path, archived);
                var relative = Path.GetRelativePath(source.RootDirectory, original);
                var expectedDirectory = archived ? "archived_sessions" : "sessions";
                if (!relative.StartsWith(expectedDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The native thread refers to a rollout outside its source workspace.");
                if (!copied.Add(original)) throw new InvalidDataException("Two thread records refer to the same rollout.");
                rollouts.Add((id, original, relative));
            }
            RequireAllRolloutsIndexed(source.SessionsDirectory, copied, cancellationToken);
            RequireAllRolloutsIndexed(source.ArchivedSessionsDirectory, copied, cancellationToken);
            // Index embedded content before rewriting: a fork can reference its parent's image
            // without duplicating the model-facing image content in its own rollout.
            foreach (var rollout in rollouts) images.Discover(rollout.Original, cancellationToken);
            foreach (var (id, original, relative) in rollouts)
            {
                var stagedRollout = Path.Combine(staged.RootDirectory, relative);
                CodexProfileFiles.ValidateLocalPath(stagedRollout);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedRollout)!);
                var offset = cursorOffsets.TryGetValue(id, out var previous) ? (long?)previous : null;
                if (images.CopyRollout(original, stagedRollout, offset, cancellationToken) is { } projected)
                    projectedOffsets.Add(id, projected);
                var rebased = Path.Combine(Path.GetFullPath(finalHome), relative);
                destination.Execute("UPDATE threads SET rollout_path=?,sandbox_policy=?,approval_mode=? WHERE id=?",
                    rebased, CodexWorkspaceResumePolicy.ReadOnly, CodexWorkspaceResumePolicy.Approval, id);
            }
            CodexWorkspaceSidebar.Prepare(destination, staged.RootDirectory);
            CodexProfileFiles.ValidateLocalPath(source.SessionIndexPath);
            if (File.Exists(source.SessionIndexPath)) File.Copy(source.SessionIndexPath, staged.SessionIndexPath, overwrite: false);
        });
        cancellationToken.ThrowIfCancellationRequested();

        Project(Goals, backups, staged, destination =>
        {
            RequireEmpty(destination, "SELECT 1 FROM incoming.thread_goals WHERE status NOT IN ('paused','blocked','usage_limited','budget_limited','complete') LIMIT 1",
                "The source has active or unrecognized Goals.");
            RequireKnownThreads(destination, knownThreads, "thread_goals", "thread_goal_continuation_deferrals");
            CopyTables(destination, "thread_goals", "thread_goal_continuation_deferrals");
        });
        cancellationToken.ThrowIfCancellationRequested();

        Project(History, backups, staged, destination =>
        {
            RequireEmpty(destination, "SELECT 1 FROM incoming.thread_turns WHERE status NOT IN ('completed','interrupted','failed') LIMIT 1",
                "The source has unfinished or unrecognized turns.");
            RequireKnownThreads(destination, knownThreads, "thread_history_projection_state", "thread_turns", "thread_items", "thread_realtime_items");
            CopyTables(destination, "thread_history_projection_state", "thread_turns", "thread_items", "thread_realtime_items");
            foreach (var (threadId, offset) in projectedOffsets)
                destination.Execute("UPDATE thread_history_projection_state SET next_rollout_byte_offset=? WHERE thread_id=?",
                    offset.ToString(CultureInfo.InvariantCulture), threadId);
            RebaseItems(destination, images, "thread_items", cancellationToken);
            RebaseItems(destination, images, "thread_realtime_items", cancellationToken);
        });
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void RebaseItems(CodexWorkspaceSqlite db, CodexWorkspacePngProjection images, string table, CancellationToken cancellationToken)
    {
        // Batch records by SQLite rowid to bound materialized strings while updating the private copy.
        var cursor = "-9223372036854775808";
        while (true)
        {
            var rows = db.Read($"SELECT cast(rowid AS text),item_json FROM main.{table} WHERE rowid > CAST(? AS INTEGER) ORDER BY rowid LIMIT 1", cursor);
            if (rows.Count == 0) return;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row is not [string rowId, string json]) throw new InvalidDataException("The native history item is invalid.");
                cursor = rowId;
                var rewritten = images.CopyHistoryItem(json);
                if (!string.Equals(json, rewritten, StringComparison.Ordinal))
                    db.Execute($"UPDATE main.{table} SET item_json=? WHERE rowid=?", rewritten, rowId);
            }
        }
    }

    private static void Project(Database database, string backups, CodexManagedWorkspace staging, Action<CodexWorkspaceSqlite> transfer)
    {
        var snapshot = Path.Combine(backups, database.Name);
        var output = Path.Combine(staging.RootDirectory, database.Name);
        using (new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var target = new CodexWorkspaceSqlite(output);
        target.Execute("PRAGMA trusted_schema=OFF");
        target.Execute("PRAGMA foreign_keys=ON");
        target.Execute("ATTACH DATABASE ? AS incoming", new Uri(snapshot).AbsoluteUri + "?mode=ro");
        var schema = ValidateSchema(target, database, "incoming");

        target.Execute("BEGIN IMMEDIATE");
        // DDL is executed only after comparing every schema object and migration checksum to the qualified build.
        foreach (var type in new[] { "table", "index", "trigger" })
        {
            foreach (var row in schema.Where(row => row[0] == type && !string.IsNullOrEmpty(row[3])))
                target.Execute(row[3]!);
        }
        // Recreated migration receipts preserve the native schema contract. No source enrolment, analytics or worker settings are imported.
        CopyTables(target, "_sqlx_migrations");
        transfer(target);
        RequireEmpty(target, "PRAGMA main.foreign_key_check", "The transferred workspace contains inconsistent references.");
        if (target.Read("PRAGMA main.quick_check(1)") is not [["ok"]])
            throw new InvalidDataException("The transferred workspace failed its database integrity check.");
        _ = ValidateSchema(target, database, "main");
        target.Execute("COMMIT");
    }

    private static List<string?[]> ValidateSchema(CodexWorkspaceSqlite file, Database expected, string alias)
    {
        var schema = file.Read($"SELECT type,name,tbl_name,coalesce(sql,'') FROM {alias}.sqlite_schema WHERE name NOT GLOB 'sqlite_*' ORDER BY type,name");
        if (Hash(schema) != expected.SchemaHash ||
            Hash(file.Read($"SELECT cast(version AS text),description,cast(success AS text),hex(checksum) FROM {alias}._sqlx_migrations ORDER BY version")) != expected.MigrationsHash)
            throw new InvalidDataException("The workspace database belongs to an unqualified Codex storage version.");
        return schema;
    }

    private static string Hash(IEnumerable<string?[]> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in rows)
        {
            foreach (var value in row)
            {
                if (value is null || value.Contains('\0')) throw new InvalidDataException("The native schema identity is invalid.");
                hash.AppendData(Encoding.UTF8.GetBytes(value + '\0'));
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void CopyTables(CodexWorkspaceSqlite db, params string[] tables)
    {
        foreach (var table in tables) db.Execute($"INSERT INTO main.{table} SELECT * FROM incoming.{table}");
    }

    internal static void CopyProjectRows(CodexWorkspaceSqlite db)
    {
        // Desktop also stores account-owned ChatGPT backing in this field. A qualified
        // table schema does not qualify its open-ended metadata for another profile.
        const string reason = "The source has native project metadata that has not been qualified for offline transfer.";
        RequireEmpty(db, "SELECT 1 FROM incoming.projects WHERE typeof(metadata) <> 'text' LIMIT 1", reason);
        foreach (var row in db.Read("SELECT metadata FROM incoming.projects WHERE metadata <> '{}'"))
        {
            try
            {
                using var metadata = JsonDocument.Parse(row[0]!);
                if (metadata.RootElement.ValueKind != JsonValueKind.Object ||
                    metadata.RootElement.EnumerateObject().MoveNext())
                    throw new InvalidDataException(reason);
            }
            catch (JsonException)
            {
                // Keep parser diagnostics and values out of transfer errors.
                throw new InvalidDataException(reason);
            }
        }
        // Transfer the entire registry for the qualified schema. A key without a live
        // project is a native tombstone: omitting it would allow import to resurrect a
        // deleted project, just as dropping a live key would allow duplicate import.
        CopyTables(db, "projects", "project_roots", "project_idempotency_keys");
    }

    internal static void CopyThreadRows(CodexWorkspaceSqlite db)
    {
        RequireEmpty(db, "SELECT 1 FROM incoming.threads WHERE attached_thread_parent_id IS NOT NULL LIMIT 1",
            "The source has attached threads that have not been qualified for offline transfer.");

        // The schema has already been fingerprinted. Preserve workspace metadata, not source account attribution.
        var columns = string.Join(',', db.Read("SELECT name FROM main.pragma_table_info('threads') ORDER BY cid")
            .Select(row => row[0] ?? throw new InvalidDataException("The native thread column is missing a name."))
            .Where(name => name is not ("creator_user_id" or "creator_account_id"))
            .Select(name => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""));
        db.Execute($"INSERT INTO main.threads({columns}) SELECT {columns} FROM incoming.threads");
    }

    private static void RequireKnownThreads(CodexWorkspaceSqlite db, HashSet<string> known, params string[] tables)
    {
        foreach (var table in tables)
        {
            if (db.Read($"SELECT DISTINCT thread_id FROM incoming.{table}").Any(row => row[0] is not { } id || !known.Contains(id)))
                throw new InvalidDataException("The source database contains a reference to an unavailable thread.");
        }
    }

    private static void RequireEmpty(CodexWorkspaceSqlite db, string sql, string reason)
    {
        if (db.Read(sql).Count != 0) throw new InvalidDataException(reason);
    }

    private static void RequireDisjoint(string left, string right)
    {
        static bool Contains(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (Contains(left, right) || Contains(right, left))
            throw new InvalidDataException("Workspace source, staging and destination must be separate.");
    }

    private static void RequireAllRolloutsIndexed(string directory, HashSet<string> indexed, CancellationToken cancellationToken)
    {
        CodexProfileFiles.ValidateLocalPath(directory);
        if (!Directory.Exists(directory)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CodexProfileFiles.ValidateLocalPath(entry);
            if (Directory.Exists(entry)) RequireAllRolloutsIndexed(entry, indexed, cancellationToken);
            else if (!indexed.Contains(entry)) throw new InvalidDataException("A conversation file is not represented in the qualified native index.");
        }
    }

    private sealed record Database(string Name, string SchemaHash, string MigrationsHash);
}
