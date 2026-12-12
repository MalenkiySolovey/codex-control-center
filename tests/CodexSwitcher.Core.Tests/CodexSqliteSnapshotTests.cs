using System.Runtime.InteropServices;
using System.Text;
using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Core.Tests.TestSupport;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexSqliteSnapshotTests
{
    [Fact]
    public void SnapshotContainsCommittedWalRowsButNotAnUncommittedTransaction()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = temp.Combine("source.sqlite");
        var destination = temp.Combine("snapshot.sqlite");

        using (var writer = new Database(source))
        {
            writer.Execute("CREATE TABLE records (name TEXT NOT NULL); PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            writer.Execute("INSERT INTO records VALUES ('committed'); BEGIN; INSERT INTO records VALUES ('uncommitted');");
            Assert.True(new FileInfo(source + "-wal").Length > 0);

            CodexSqliteSnapshot.CopyToStaging(source, destination);
            Assert.Equal(["committed", "uncommitted"], writer.Read("SELECT name FROM records ORDER BY name;"));
            writer.Execute("ROLLBACK; INSERT INTO records VALUES ('after-backup');");
        }

        // A later writer commit and the source's closing checkpoint cannot alter the exported snapshot.
        using var snapshot = new Database(destination);
        Assert.Equal(["ok"], snapshot.Read("PRAGMA integrity_check;"));
        Assert.Equal(["committed"], snapshot.Read("SELECT name FROM records;"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void ExistingDestinationOrSidecarIsNeverReplaced(string occupiedSuffix)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var source = temp.Combine("source.sqlite");
        var target = temp.Combine("existing.sqlite");
        using (var writer = new Database(source)) writer.Execute("CREATE TABLE protected_rows (value TEXT);");
        File.WriteAllText(target + occupiedSuffix, "existing destination data");

        Assert.ThrowsAny<IOException>(() => CodexSqliteSnapshot.CopyToStaging(source, target));

        Assert.Equal("existing destination data", File.ReadAllText(target + occupiedSuffix));
        if (occupiedSuffix.Length != 0) Assert.False(File.Exists(target));
    }

    [Fact]
    public void CancellationBeforeSnapshotDoesNotCreateTheDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var destination = temp.Combine("snapshot.sqlite");
        Assert.ThrowsAny<OperationCanceledException>(() => CodexSqliteSnapshot.CopyToStaging(
            temp.Combine("source.sqlite"), destination, new CancellationToken(canceled: true)));
        Assert.False(File.Exists(destination));
    }

    private sealed class Database : IDisposable
    {
        private readonly nint _handle;

        public Database(string path) => Assert.Equal(0, Open(Utf8(path), out _handle, 0x06, 0));

        public void Execute(string sql) => Assert.Equal(0, Exec(_handle, Utf8(sql), null, 0, 0));

        public string[] Read(string sql)
        {
            var values = new List<string>();
            Assert.Equal(0, Exec(_handle, Utf8(sql), (_, _, columns, _) =>
            {
                values.Add(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(columns))!);
                return 0;
            }, 0, 0));
            return values.ToArray();
        }

        public void Dispose() => _ = Close(_handle);

        private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int RowCallback(nint context, int columnCount, nint values, nint names);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int Open(byte[] path, out nint database, int flags, nint vfs);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int Close(nint database);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int Exec(nint database, byte[] sql, RowCallback? callback, nint context, nint errorMessage);
    }
}
