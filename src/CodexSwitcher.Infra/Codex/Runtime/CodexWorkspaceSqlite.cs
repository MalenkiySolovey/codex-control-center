using System.Runtime.InteropServices;
using System.Text;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Small SQLite boundary for projecting qualified workspace tables in private staging.</summary>
internal sealed class CodexWorkspaceSqlite : IDisposable
{
    private const int Ok = 0;
    private const int Row = 100;
    private const int Done = 101;
    private const int ReadWrite = 0x02;
    private const int Uri = 0x40;
    private const int NoFollow = 0x01000000;
    private nint _handle;

    public CodexWorkspaceSqlite(string path)
    {
        var status = Native.Open(Utf8(path), out _handle, ReadWrite | Uri | NoFollow, 0);
        if (status == Ok) return;
        Dispose();
        Check(status);
    }

    public void Execute(string sql, params string[] arguments) => Run(sql, arguments, accept: null);

    public List<string?[]> Read(string sql, params string[] arguments)
    {
        var rows = new List<string?[]>();
        Run(sql, arguments, rows.Add);
        return rows;
    }

    private void Run(string sql, string[] arguments, Action<string?[]>? accept)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        Check(Native.Prepare(_handle, Utf8(sql), -1, out var statement, 0));
        try
        {
            for (var i = 0; i < arguments.Length; i++)
                Check(Native.BindText(statement, i + 1, Utf8(arguments[i]), -1, -1)); // SQLITE_TRANSIENT
            while (true)
            {
                var status = Native.Step(statement);
                if (status == Done) return;
                if (status != Row) Check(status);
                if (accept is null) continue;
                var columns = new string?[Native.ColumnCount(statement)];
                for (var i = 0; i < columns.Length; i++)
                {
                    var text = Native.ColumnText(statement, i);
                    columns[i] = text == 0 ? null : Marshal.PtrToStringUTF8(text, Native.ColumnBytes(statement, i));
                }
                accept(columns);
            }
        }
        finally { _ = Native.Finalize(statement); }
    }

    public void Dispose()
    {
        if (_handle == 0) return;
        _ = Native.Close(_handle);
        _handle = 0;
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    private static void Check(int status)
    {
        if (status != Ok) throw new IOException($"Preparing the workspace database failed (SQLite {status}).");
    }

    private static class Native
    {
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Open(byte[] path, out nint database, int flags, nint vfs);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Close(nint database);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Prepare(nint database, byte[] sql, int bytes, out nint statement, nint tail);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int BindText(nint statement, int index, byte[] text, int bytes, nint destructor);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Step(nint statement);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int ColumnCount(nint statement);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern nint ColumnText(nint statement, int index);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int ColumnBytes(nint statement, int index);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int Finalize(nint statement);
    }
}
