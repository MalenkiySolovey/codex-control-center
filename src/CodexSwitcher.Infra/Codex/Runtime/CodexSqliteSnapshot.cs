using System.Runtime.InteropServices;
using System.Text;
using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Copies one database, including committed WAL pages, into a private transfer staging directory.</summary>
/// <remarks>A snapshot is not an import. It can contain non-workspace state and does not attest that the workspace is stopped.</remarks>
internal static class CodexSqliteSnapshot
{
    private const int ReadOnly = 0x01;
    private const int ReadWrite = 0x02;
    private const int NoFollow = 0x01000000;
    private const int Ok = 0;
    private const int Done = 101;
    private static readonly byte[] MainSchema = "main\0"u8.ToArray();

    // The destination must be on a private, caller-owned staging path, never a live database.
    // A failure leaves staging unpublished; the caller owns disposal of that directory.
    internal static void CopyToStaging(string source, string destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePath(source);
        ValidatePath(destination);

        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            CodexProfileFiles.ValidateLocalPath(source + suffix);
            var sidecar = destination + suffix;
            CodexProfileFiles.ValidateLocalPath(sidecar);
            if (File.Exists(sidecar) || Directory.Exists(sidecar))
                throw new IOException("The database staging path has an existing sidecar.");
        }
        if (!File.Exists(source)) throw new FileNotFoundException("The workspace database is missing.");

        nint input = 0;
        nint output = 0;
        nint backup = 0;
        try
        {
            RequireOk(Native.Open(Encoding.UTF8.GetBytes(source + '\0'), out input, ReadOnly | NoFollow, 0));
            using (new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            RequireOk(Native.Open(Encoding.UTF8.GetBytes(destination + '\0'), out output, ReadWrite | NoFollow, 0));
            backup = Native.BackupInit(output, MainSchema, input, MainSchema);
            if (backup == 0) throw new IOException("SQLite could not start a workspace snapshot.");

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = Native.BackupStep(backup, 128);
                if (result == Done) break;
                RequireOk(result);
            }

            var completed = Native.BackupFinish(backup);
            backup = 0;
            RequireOk(completed);
        }
        finally
        {
            if (backup != 0) _ = Native.BackupFinish(backup);
            if (output != 0) _ = Native.Close(output);
            if (input != 0) _ = Native.Close(input);
        }
    }

    private static void ValidatePath(string path)
    {
        CodexProfileFiles.ValidateLocalPath(path);
        if (path.AsSpan(2).Contains(':') || !Path.GetExtension(path).Equals(".sqlite", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The workspace database must be a local SQLite file.");
    }

    private static void RequireOk(int result)
    {
        // Do not disclose filesystem paths or SQL contents in user-facing diagnostics.
        if (result != Ok) throw new IOException($"The workspace database snapshot failed (SQLite {result}).");
    }

    private static class Native
    {
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Open(byte[] path, out nint database, int flags, nint vfs);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Close(nint database);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_init", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern nint BackupInit(nint destination, byte[] destinationName, nint source, byte[] sourceName);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_step", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int BackupStep(nint backup, int pages);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_backup_finish", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int BackupFinish(nint backup);
    }
}
