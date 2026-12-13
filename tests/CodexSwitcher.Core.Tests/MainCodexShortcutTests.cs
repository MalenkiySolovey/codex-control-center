using System.Runtime.InteropServices;
using CodexSwitcher.App.Services;
using CodexSwitcher.Core.Tests.TestSupport;

namespace CodexSwitcher.Core.Tests;

public sealed class MainCodexShortcutTests
{
    [Fact]
    public void NativeShortcutIsUntouchedAndManagedLinkUsesExactPathsAfterUpdate()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var desktop = Directory.CreateDirectory(temp.Combine("test desktop")).FullName;
        var settings = Directory.CreateDirectory(temp.Combine("settings with spaces")).FullName;
        var first = MakeExecutable(temp, "first install");
        var second = MakeExecutable(temp, "second install");
        File.WriteAllText(Path.Combine(settings, "settings.json"), "{}");
        var native = Path.Combine(desktop, "Codex.lnk");
        var companion = Path.Combine(desktop, "Codex (CCC).lnk");
        File.WriteAllText(native, "untouched fixture");

        new MainCodexShortcut(desktop, settings, first).CreateOrUpdate();
        Assert.Equal((first, $"--open-main-codex \"{settings}\""), ReadShellLink(companion));
        var updated = new MainCodexShortcut(desktop, settings, second);
        updated.CreateOrUpdate();
        Assert.Equal((second, $"--open-main-codex \"{settings}\""), ReadShellLink(companion));
        updated.Remove();
        Assert.False(File.Exists(companion));
        Assert.Equal("untouched fixture", File.ReadAllText(native));
    }

    [Fact]
    public void CollidingModifiedAndOtherStoreLinksAreNotReplacedOrRemoved()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var desktop = Directory.CreateDirectory(temp.Combine("desktop")).FullName;
        var settings = Directory.CreateDirectory(temp.Combine("settings")).FullName;
        var other = Directory.CreateDirectory(temp.Combine("other settings")).FullName;
        File.WriteAllText(Path.Combine(settings, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(other, "settings.json"), "{}");
        var executable = MakeExecutable(temp, "installed");
        var managed = new MainCodexShortcut(desktop, settings, executable);
        var differentStore = new MainCodexShortcut(desktop, other, executable);
        var link = Path.Combine(desktop, "Codex (CCC).lnk");
        Assert.Equal(MainCodexShortcutStatus.Missing, managed.ReadStatus());
        File.WriteAllText(link, "existing user file");
        Assert.Equal(MainCodexShortcutStatus.Unverified, managed.ReadStatus());

        Assert.Throws<InvalidOperationException>(managed.CreateOrUpdate);
        Assert.Throws<InvalidOperationException>(managed.Remove);
        Assert.Equal("existing user file", File.ReadAllText(link));
        File.Delete(link);
        managed.CreateOrUpdate();
        Assert.Equal(MainCodexShortcutStatus.Owned, managed.ReadStatus());
        Assert.Equal(MainCodexShortcutStatus.Unverified, differentStore.ReadStatus());
        var original = File.ReadAllBytes(link);
        Assert.Throws<InvalidOperationException>(differentStore.CreateOrUpdate);
        Assert.Throws<InvalidOperationException>(differentStore.Remove);
        Assert.Equal(original, File.ReadAllBytes(link));

        File.AppendAllText(link, "external change");
        var edited = File.ReadAllBytes(link);
        Assert.Throws<InvalidOperationException>(managed.CreateOrUpdate);
        Assert.Throws<InvalidOperationException>(managed.Remove);
        Assert.Equal(edited, File.ReadAllBytes(link));
    }

    [Fact]
    public void UpdateAndRemoveRefuseAFileThatCannotBeReservedForMutation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var desktop = Directory.CreateDirectory(temp.Combine("desktop")).FullName;
        var settings = Directory.CreateDirectory(temp.Combine("settings")).FullName;
        File.WriteAllText(Path.Combine(settings, "settings.json"), "{}");
        var initial = new MainCodexShortcut(desktop, settings, MakeExecutable(temp, "first"));
        var update = new MainCodexShortcut(desktop, settings, MakeExecutable(temp, "second"));
        initial.CreateOrUpdate();

        var link = Path.Combine(desktop, "Codex (CCC).lnk");
        var receipt = Path.Combine(settings, "runtime-private", "main-codex-shortcut.sha256");
        var original = File.ReadAllBytes(link);
        var originalReceipt = File.ReadAllBytes(receipt);
        using (File.Open(link, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(update.CreateOrUpdate);
            Assert.Throws<IOException>(update.Remove);
            Assert.Equal(original, File.ReadAllBytes(link));
            Assert.Equal(originalReceipt, File.ReadAllBytes(receipt));
            Assert.Single(Directory.GetFiles(desktop));
        }

        update.CreateOrUpdate();
        update.Remove();
        Assert.Empty(Directory.GetFiles(desktop));
    }

    [Fact]
    public void CopiedIconsAreStableAndAreNotOverwrittenAfterTampering()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        using var buffer = new MemoryStream();
        System.Drawing.SystemIcons.Application.Save(buffer);
        var data = buffer.ToArray();
        var path = MainCodexShortcut.StoreIcon(temp.Combine("settings"), data);
        Assert.Equal(path, MainCodexShortcut.StoreIcon(temp.Combine("settings"), data));
        Assert.Equal(data, File.ReadAllBytes(path));
        File.WriteAllText(path, "changed");
        Assert.Throws<IOException>(() => MainCodexShortcut.StoreIcon(temp.Combine("settings"), data));
        Assert.Equal("changed", File.ReadAllText(path));
    }

    [Fact]
    public void InstalledCodexIconKeepsTheFullMultiResolutionResource()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        // Two distinct directory entries that reference the same dummy frame. Copying must
        // preserve the source bytes, regardless of what the current display DPI selects.
        byte[] resource = [0, 0, 1, 0, 2, 0,
            16, 16, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 38, 0, 0, 0,
            32, 32, 0, 0, 1, 0, 32, 0, 1, 0, 0, 0, 38, 0, 0, 0, 1];
        var source = temp.Combine("installed.ico");
        File.WriteAllBytes(source, resource);
        var output = MainCodexShortcut.StoreInstalledCodexIcon(temp.Combine("settings"), source);
        Assert.Equal(resource, File.ReadAllBytes(output));
        resource[34] = 200;
        File.WriteAllBytes(source, resource);
        Assert.Throws<InvalidDataException>(() => MainCodexShortcut.StoreInstalledCodexIcon(temp.Combine("settings"), source));
        Assert.Equal(38, File.ReadAllBytes(output)[34]);
    }

    private static string MakeExecutable(TempDir temp, string directory)
    {
        var path = Path.Combine(Directory.CreateDirectory(temp.Combine(directory)).FullName, "CodexSwitchboard.exe");
        File.WriteAllText(path, "not executed");
        return path;
    }

    private static (string Target, string Arguments) ReadShellLink(string path)
    {
        var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(path);
            return ((string)((dynamic)link!).TargetPath, (string)((dynamic)link).Arguments);
        }
        finally
        {
            if (link is not null) Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
    }
}
