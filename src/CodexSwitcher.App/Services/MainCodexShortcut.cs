using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Codex.RuntimeKit.Configuration;
using Microsoft.Win32.SafeHandles;

namespace CodexSwitcher.App.Services;

internal enum MainCodexShortcutStatus { Missing, Owned, Unverified }

internal sealed class MainCodexShortcut(string desktop, string settingsRoot, string executable)
{
    private static readonly object Gate = new();
    private readonly string _link = Path.Combine(desktop, "Codex (CCC).lnk");
    private readonly string _receipt = Path.Combine(settingsRoot, "runtime-private", "main-codex-shortcut.sha256");

    internal MainCodexShortcutStatus ReadStatus()
    {
        lock (Gate)
        {
            try
            {
                ValidatePaths();
                using var owned = OpenOwnedLink(out _);
                return owned is null ? MainCodexShortcutStatus.Missing : MainCodexShortcutStatus.Owned;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return MainCodexShortcutStatus.Unverified;
            }
        }
    }

    internal void CreateOrUpdate()
    {
        lock (Gate)
        {
            ValidatePaths();
            CodexProfileFiles.ValidateLocalPath(executable);
            var settings = Path.Combine(settingsRoot, "settings.json");
            CodexProfileFiles.ValidateLocalPath(settings);
            if (!File.Exists(settings) || !File.Exists(executable) ||
                !string.Equals(Path.GetFileName(executable), "CodexSwitchboard.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The running Control Center and its settings could not be verified.");

            var staged = Path.Combine(desktop, $".ccc-{Guid.NewGuid():N}.lnk");
            try
            {
                WriteShellLink(staged, executable, FormatArguments(settingsRoot));
                var next = Digest(staged);
                using var previous = OpenOwnedLink(out var previousDigest);
                SaveReceipt(previousDigest is null ? [next] : [previousDigest, next]);
                if (previous is null)
                {
                    File.Move(staged, _link, overwrite: false);
                    return;
                }

                // Retire the verified handle, not whatever currently resolves by path.
                // A concurrent claimant of the original name must never be overwritten.
                var retired = Path.Combine(desktop, $".ccc-{Guid.NewGuid():N}.previous");
                RenameWithoutReplacement(previous.SafeFileHandle, retired);
                try { File.Move(staged, _link, overwrite: false); }
                catch (Exception publicationError) when (publicationError is IOException or UnauthorizedAccessException)
                {
                    try { RenameWithoutReplacement(previous.SafeFileHandle, _link); }
                    catch (IOException rollbackError)
                    {
                        throw new IOException("The shortcut name changed. The previous shortcut was preserved separately.",
                            new AggregateException(publicationError, rollbackError));
                    }
                    throw;
                }
                MarkForDeletion(previous.SafeFileHandle);
            }
            finally { File.Delete(staged); }
        }
    }

    internal void Remove()
    {
        lock (Gate)
        {
            ValidatePaths();
            using (var previous = OpenOwnedLink(out _))
            {
                if (previous is null) return;
                MarkForDeletion(previous.SafeFileHandle);
            }
            File.Delete(_receipt);
        }
    }

    internal static string FormatArguments(string settingsRoot)
    {
        if (!Path.IsPathFullyQualified(settingsRoot) || settingsRoot.Contains('"'))
            throw new ArgumentException("The settings path cannot be used in a shortcut.", nameof(settingsRoot));
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settingsRoot));
        // Windows command-line quoting requires a doubled trailing backslash inside quotes.
        return $"{Program.OpenMainCodexArgument} \"{normalized}{(normalized.EndsWith('\\') ? "\\" : "")}\"";
    }

    private void ValidatePaths()
    {
        CodexProfileFiles.ValidateLocalPath(_link);
        CodexProfileFiles.ValidateLocalPath(_receipt);
        if (!Directory.Exists(desktop) || Directory.Exists(_link))
            throw new IOException("The desktop shortcut path is not available.");
    }

    private FileStream? OpenOwnedLink(out string? digest)
    {
        const uint genericReadAndDelete = 0x80010000;
        const uint openReparsePoint = 0x00200000;
        digest = null;
        var handle = CreateFileW(_link, genericReadAndDelete, FileShare.Read, 0, FileMode.Open, openReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 2) return null; // ERROR_FILE_NOT_FOUND
            throw new IOException("Could not reserve the desktop shortcut.", new Win32Exception(error));
        }

        FileStream? stream = null;
        try
        {
            if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0 ||
                !File.Exists(_receipt) || new FileInfo(_receipt).Length > 160)
                throw new InvalidOperationException("The desktop shortcut belongs to another file or settings store and was left untouched.");
            stream = new FileStream(handle, FileAccess.Read);
            var current = Convert.ToHexString(SHA256.HashData(stream));
            if (!File.ReadAllLines(_receipt).Contains(current, StringComparer.Ordinal))
                throw new InvalidOperationException("The desktop shortcut belongs to another file or settings store and was left untouched.");
            digest = current;
            return stream;
        }
        catch
        {
            stream?.Dispose();
            handle.Dispose();
            throw;
        }
    }

    private static void RenameWithoutReplacement(SafeFileHandle file, string path)
    {
        // FILE_RENAME_INFO: ReplaceIfExists=false, RootDirectory=null, followed by the full path.
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var name = Encoding.Unicode.GetBytes(Path.GetFullPath(path) + '\0');
        var data = new byte[nameOffset + name.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(lengthOffset), name.Length - sizeof(char));
        name.CopyTo(data.AsSpan(nameOffset));
        SetInfo(file, 3, data); // FileRenameInfo
    }

    private static void MarkForDeletion(SafeFileHandle handle) => SetInfo(handle, 4, [1]); // FileDispositionInfo

    private static void SetInfo(SafeFileHandle file, int informationClass, byte[] data)
    {
        if (!SetFileInformationByHandle(file, informationClass, data, (uint)data.Length))
            throw new IOException("Could not change the reserved desktop shortcut.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] data, uint size);

    private void SaveReceipt(string[] digests)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_receipt)!);
        CodexProfileFiles.ValidateLocalPath(_receipt);
        var stage = _receipt + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                foreach (var digest in digests) writer.WriteLine(digest);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(stage, _receipt, overwrite: true);
        }
        finally { File.Delete(stage); }
    }

    private static string Digest(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // Same per-user Shell Link mechanism used by CCC's Startup shortcut.
    private static void WriteShellLink(string path, string target, string arguments)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Shell Link support is unavailable.");
        object? shell = null;
        object? link = null;
        try
        {
            shell = Activator.CreateInstance(shellType) ?? throw new InvalidOperationException("Cannot create a Shell Link.");
            link = ((dynamic)shell).CreateShortcut(path);
            dynamic shortcut = link!;
            shortcut.TargetPath = target;
            shortcut.Arguments = arguments;
            shortcut.WorkingDirectory = Path.GetDirectoryName(target)!;
            shortcut.IconLocation = $"{target},0";
            shortcut.Description = "Open the installed main Codex with Codex Control Center.";
            shortcut.Save();
        }
        finally
        {
            if (link is not null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }
}
