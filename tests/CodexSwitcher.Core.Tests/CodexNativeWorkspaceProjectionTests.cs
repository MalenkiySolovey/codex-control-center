using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.Core.Tests.TestSupport;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexNativeWorkspaceProjectionTests
{
    [Fact]
    public void FreshSidebarResolvesSameNameProjectsByIdAndDoesNotGrantWritableRoots()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var stage = Directory.CreateDirectory(temp.Combine("stage")).FullName;
        var database = temp.Combine("projected.sqlite");
        File.WriteAllBytes(database, []);
        using var db = new CodexWorkspaceSqlite(database);
        db.Execute("CREATE TABLE projects(id TEXT,name TEXT,created_at_ms INTEGER,updated_at_ms INTEGER,position INTEGER)");
        db.Execute("CREATE TABLE project_roots(project_id TEXT,path TEXT,position INTEGER)");
        db.Execute("CREATE TABLE threads(id TEXT,project_id TEXT,is_pinned INTEGER,section_position INTEGER,recency_at_ms INTEGER)");
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        var thread = Guid.NewGuid().ToString();
        db.Execute("INSERT INTO projects VALUES (?,'same',1,2,1),(?,'same',1,2,0)", second, first);
        db.Execute("INSERT INTO project_roots VALUES (?,?,0),(?,?,0)", first, stage, second, stage);
        db.Execute("INSERT INTO threads VALUES (?,?,1,0,1)", thread, second);
        CodexWorkspaceSidebar.Prepare(db, stage);
        var state = File.ReadAllText(Path.Combine(stage, ".codex-global-state.json"));
        using var json = System.Text.Json.JsonDocument.Parse(state);
        var root = json.RootElement;
        Assert.Equal(5, root.EnumerateObject().Count());
        Assert.Equal(first, root.GetProperty("project-order")[0].GetString());
        Assert.Equal(second, root.GetProperty("thread-project-assignments").GetProperty(thread).GetProperty("projectId").GetString());
        Assert.Equal(2, root.GetProperty("local-projects").EnumerateObject().Count());
        Assert.Equal(thread, root.GetProperty("pinned-thread-ids")[0].GetString());
        Assert.False(root.TryGetProperty("thread-writable-roots", out _));
        Assert.Throws<IOException>(() => CodexWorkspaceSidebar.Prepare(db, stage));
    }

    [Fact]
    public void ExistingWorkspaceDestinationIsNeverModified()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = new CodexManagedWorkspace(Directory.CreateDirectory(temp.Combine("source")).FullName);
        var batch = Directory.CreateDirectory(temp.Combine("batch")).FullName;
        var destination = Directory.CreateDirectory(temp.Combine("destination")).FullName;
        var original = Path.Combine(destination, "config.toml");
        File.WriteAllText(original, "# existing destination settings");

        Assert.Throws<IOException>(() => CodexNativeWorkspaceProjection.Prepare(source, source.SqliteHome, batch, destination));

        Assert.Empty(Directory.EnumerateFileSystemEntries(batch));
        Assert.Equal("# existing destination settings", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransferRejectsOverlappingSourceStagingOrDestination(bool overlapStaging)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = new CodexManagedWorkspace(Directory.CreateDirectory(temp.Combine("source")).FullName);
        var batch = Directory.CreateDirectory(overlapStaging ? Path.Combine(source.RootDirectory, "batch") : temp.Combine("batch")).FullName;
        var destination = overlapStaging ? temp.Combine("destination") : Path.Combine(source.RootDirectory, "destination");

        Assert.Throws<InvalidDataException>(() => CodexNativeWorkspaceProjection.Prepare(source, source.SqliteHome, batch, destination));

        Assert.Empty(Directory.EnumerateFileSystemEntries(batch));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void UnknownDatabaseSchemaIsNotPublishedAndRawSnapshotsAreRemoved()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = new CodexManagedWorkspace(Directory.CreateDirectory(temp.Combine("source")).FullName);
        var batch = Directory.CreateDirectory(temp.Combine("batch")).FullName;
        var destination = temp.Combine("destination");
        SeedCoordinationFile(source);
        foreach (var name in new[] { "state_5.sqlite", "goals_1.sqlite", "thread_history_1.sqlite", "queue_1.sqlite" })
        {
            var sourceDatabase = Path.Combine(source.RootDirectory, name);
            using (new FileStream(sourceDatabase, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            using var db = new CodexWorkspaceSqlite(sourceDatabase);
            db.Execute("CREATE TABLE unqualified (name TEXT)");
            db.Execute("INSERT INTO unqualified VALUES (?)", "source 'must' stay unchanged");
        }

        var error = Assert.Throws<InvalidDataException>(() => CodexNativeWorkspaceProjection.Prepare(source, source.SqliteHome, batch, destination));

        Assert.Contains("unqualified", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(Path.Combine(batch, "snapshots")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(batch, "workspace")));
        using var reopened = new CodexWorkspaceSqlite(Path.Combine(source.RootDirectory, "queue_1.sqlite"));
        Assert.Equal("source 'must' stay unchanged", Assert.Single(reopened.Read("SELECT name FROM unqualified"))[0]);
    }

    [Fact]
    public void MissingNativeWriterNamespaceFailsBeforeAnySnapshots()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = new CodexManagedWorkspace(Directory.CreateDirectory(temp.Combine("source")).FullName);
        var batch = Directory.CreateDirectory(temp.Combine("batch")).FullName;

        Assert.Throws<InvalidDataException>(() => CodexNativeWorkspaceProjection.Prepare(
            source, source.SqliteHome, batch, temp.Combine("destination")));

        Assert.Empty(Directory.EnumerateFileSystemEntries(batch));
        Assert.False(Directory.Exists(source.NativeWriterLocksDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenWriterFileRefusesPreparationAndReleasesCoordination(bool perThread)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = new CodexManagedWorkspace(Directory.CreateDirectory(temp.Combine("source")).FullName);
        var batch = Directory.CreateDirectory(temp.Combine("batch")).FullName;
        var coordination = SeedCoordinationFile(source);
        var path = perThread ? Path.Combine(source.NativeWriterLocksDirectory, $"{Guid.NewGuid():D}.lock") : coordination;
        if (perThread) File.WriteAllText(path, string.Empty);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Throws<InvalidOperationException>(() => CodexNativeWorkspaceProjection.Prepare(
                source, source.SqliteHome, batch, temp.Combine("destination")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(batch));
        }

        using var fence = CodexNativeWorkspaceWriterFence.Acquire(source);
        Assert.Throws<IOException>(() => File.OpenRead(coordination).Dispose());
    }

    private static string SeedCoordinationFile(CodexManagedWorkspace source)
    {
        Directory.CreateDirectory(source.NativeWriterLocksDirectory);
        var coordination = Path.Combine(source.NativeWriterLocksDirectory, CodexNativeWorkspaceWriterFence.CoordinationFileName);
        File.WriteAllText(coordination, string.Empty);
        return coordination;
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData(" {\r\n } ", true)]
    [InlineData("{\"codex.chatGptBacking\":\"source-owned\"}", false)]
    [InlineData("{\"codex.chatGptBackingCreation\":\"source-owned\"}", false)]
    [InlineData("{\"codex.retiredChatGptBacking\":\"source-owned\"}", false)]
    [InlineData("{\"codex.localProjectId\":\"unverified-mapping\"}", false)]
    [InlineData("{\"futureField\":\"source-owned\"}", false)]
    [InlineData("[]", false)]
    [InlineData("{source-owned", false)]
    [InlineData(null, false)]
    public void ProjectProjectionKeepsOnlyProjectsWithQualifiedMetadata(string? metadata, bool permitted)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var database = temp.Combine("empty.sqlite");
        using (new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = new CodexWorkspaceSqlite(database);
        db.Execute("ATTACH DATABASE ':memory:' AS incoming");
        foreach (var schema in new[] { "main", "incoming" })
        {
            db.Execute($"CREATE TABLE {schema}.projects (id TEXT PRIMARY KEY, name TEXT, metadata TEXT)");
            db.Execute($"CREATE TABLE {schema}.project_roots (project_id TEXT, position INTEGER, path TEXT)");
            db.Execute($"CREATE TABLE {schema}.project_idempotency_keys (key TEXT PRIMARY KEY, project_id TEXT, created_at_ms INTEGER)");
        }
        db.Execute("INSERT INTO incoming.projects VALUES ('safe','First project','{}')");
        if (metadata is null)
            db.Execute("INSERT INTO incoming.projects VALUES ('candidate','Second project',X'7b7d')");
        else
            db.Execute("INSERT INTO incoming.projects VALUES ('candidate','Second project',?)", metadata);
        db.Execute("INSERT INTO incoming.project_roots VALUES ('candidate',0,'synthetic-root')");
        db.Execute("INSERT INTO incoming.project_idempotency_keys VALUES ('candidate-key','candidate',123)");

        if (!permitted)
        {
            var error = Assert.Throws<InvalidDataException>(() => CodexNativeWorkspaceProjection.CopyProjectRows(db));
            Assert.Contains("native project metadata", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("source-owned", error.Message, StringComparison.Ordinal);
            Assert.Null(error.InnerException);
            Assert.Empty(db.Read("SELECT 1 FROM main.projects"));
            Assert.Empty(db.Read("SELECT 1 FROM main.project_roots"));
        }
        else
        {
            CodexNativeWorkspaceProjection.CopyProjectRows(db);
            Assert.Equal(new[] { "candidate", "Second project", metadata }, Assert.Single(
                db.Read("SELECT id,name,metadata FROM main.projects WHERE id='candidate'")));
            Assert.Equal("synthetic-root", Assert.Single(db.Read("SELECT path FROM main.project_roots WHERE project_id='candidate'"))[0]);
            var key = Assert.Single(db.Read("SELECT key,project_id,cast(created_at_ms AS text) FROM main.project_idempotency_keys"));
            Assert.Equal(("candidate-key", "candidate", "123"), (key[0], key[1], key[2]));
        }
        Assert.Equal(2, db.Read("SELECT id FROM incoming.projects").Count);
        Assert.Equal(metadata ?? "{}", Assert.Single(db.Read("SELECT metadata FROM incoming.projects WHERE id='candidate'"))[0]);
        Assert.Single(db.Read("SELECT 1 FROM incoming.project_roots"));
    }

    [Fact]
    public void ProjectProjectionKeepsNativeDeletionTombstoneWithoutRecreatingTheProject()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var database = temp.Combine("empty.sqlite");
        using (new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = new CodexWorkspaceSqlite(database);
        db.Execute("ATTACH DATABASE ':memory:' AS incoming");
        foreach (var schema in new[] { "main", "incoming" })
        {
            db.Execute($"CREATE TABLE {schema}.projects (id TEXT PRIMARY KEY, name TEXT, metadata TEXT)");
            db.Execute($"CREATE TABLE {schema}.project_roots (project_id TEXT, position INTEGER, path TEXT)");
            db.Execute($"CREATE TABLE {schema}.project_idempotency_keys (key TEXT PRIMARY KEY, project_id TEXT, created_at_ms INTEGER)");
        }
        db.Execute("INSERT INTO incoming.projects VALUES ('known','Known','{}')");
        db.Execute("INSERT INTO incoming.project_idempotency_keys VALUES ('deleted-key','deleted-project',1)");

        CodexNativeWorkspaceProjection.CopyProjectRows(db);

        Assert.Equal("known", Assert.Single(Assert.Single(db.Read("SELECT id FROM main.projects"))));
        Assert.True(Assert.Single(db.Read("SELECT key,project_id,cast(created_at_ms AS text) FROM main.project_idempotency_keys"))
            is ["deleted-key", "deleted-project", "1"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreadProjectionDoesNotCarryCreatorIdsOrUnsupportedAttachedThreads(bool attachedThread)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var database = temp.Combine("empty.sqlite");
        using (new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = new CodexWorkspaceSqlite(database);
        const string columns = "id TEXT, project_id TEXT, creator_user_id TEXT, creator_account_id TEXT, attached_thread_parent_id TEXT";
        db.Execute($"CREATE TABLE main.threads ({columns})");
        db.Execute("ATTACH DATABASE ':memory:' AS incoming");
        db.Execute($"CREATE TABLE incoming.threads ({columns})");
        db.Execute("INSERT INTO incoming.threads VALUES ('thread','project','source-user','source-account',NULL)");
        if (attachedThread) db.Execute("INSERT INTO incoming.threads VALUES ('child','project',NULL,NULL,'thread')");

        if (attachedThread)
        {
            Assert.Throws<InvalidDataException>(() => CodexNativeWorkspaceProjection.CopyThreadRows(db));
            Assert.Empty(db.Read("SELECT id FROM main.threads"));
        }
        else
        {
            CodexNativeWorkspaceProjection.CopyThreadRows(db);
            var projected = Assert.Single(db.Read("SELECT id, project_id, creator_user_id, creator_account_id FROM main.threads"));
            Assert.Equal(("thread", "project", (string?)null, (string?)null),
                (projected[0], projected[1], projected[2], projected[3]));
        }
        var original = Assert.Single(db.Read("SELECT creator_user_id, creator_account_id FROM incoming.threads WHERE id='thread'"));
        Assert.Equal(("source-user", "source-account"), (original[0], original[1]));
    }
}
