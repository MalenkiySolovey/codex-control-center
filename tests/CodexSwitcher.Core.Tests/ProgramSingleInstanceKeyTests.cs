using CodexSwitcher.App;

namespace CodexSwitcher.Core.Tests;

public sealed class ProgramSingleInstanceKeyTests
{
    [Fact]
    public void ResolveSingleInstanceKey_UsesExistingKeyForDefaultHome()
    {
        const string defaultHome = @"C:\Users\tester\AppData\Local\CodexSwitchboard";

        var key = Program.ResolveSingleInstanceKey(defaultHome, defaultHome);

        Assert.Equal(Program.SingleInstanceKey, key);
    }

    [Fact]
    public void ResolveSingleInstanceKey_CustomHomesReceiveDistinctStableKeys()
    {
        const string defaultHome = @"C:\Users\tester\AppData\Local\CodexSwitchboard";
        const string qaHome = @"C:\Users\tester\AppData\Local\Temp\ccc-qa";

        var first = Program.ResolveSingleInstanceKey(qaHome, defaultHome);
        var repeated = Program.ResolveSingleInstanceKey(qaHome + "\\", defaultHome);
        var another = Program.ResolveSingleInstanceKey(qaHome + "-other", defaultHome);

        Assert.NotEqual(Program.SingleInstanceKey, first);
        Assert.Equal(first, repeated);
        Assert.NotEqual(first, another);
    }

    [Fact]
    public void RedirectedMainDesktopRequest_AllowsOnlyOurOptionalExecutablePrefix()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Control Center test");
        var app = Path.Combine(folder, "CodexSwitchboard.exe");
        var store = Path.Combine(folder, "settings here");
        var command = $"--open-main-codex \"{store}\"";
        string? Parse(string text) => Program.ResolveRedirectedMainDesktopRequest(text, app);

        Assert.Equal(store, Parse(command));
        Assert.Equal(store, Parse($"\"{app}\" {command}"));
        Assert.Equal(store, Parse($"\"{app.ToUpperInvariant()}\" {command}"));
        Assert.Null(Parse($"\"{app}.other\" {command}"));
        Assert.Null(Parse($"CodexSwitchboard.exe {command}"));
        Assert.Null(Parse($"--extra {command}"));
        Assert.Null(Parse($"\"{app}\" {command} --extra"));
        Assert.Null(Parse($"\"{app}\" --open-main-codex relative"));
        Assert.Null(Program.ResolveRedirectedMainDesktopRequest($"\"{app}\" {command}", null));
        Assert.Null(Program.ResolveMainDesktopRequest([app, "--open-main-codex", store]));
    }

    [Fact]
    public void ResolveMainDesktopRequest_RequiresOnlyTheVerbAndAnAbsoluteSettingsDirectory()
    {
        var appHome = Path.Combine(Path.GetTempPath(), "Stage 7 acceptance");

        Assert.Equal(appHome, Program.ResolveMainDesktopRequest(["--open-main-codex", appHome + "\\"]));
        Assert.Null(Program.ResolveMainDesktopRequest(["--open-main-codex", "relative"]));
        Assert.Null(Program.ResolveMainDesktopRequest(["--open-main-codex"]));
        Assert.Null(Program.ResolveMainDesktopRequest(["--open-main-codex", appHome, "--start-in-tray"]));
        Assert.Null(Program.ResolveMainDesktopRequest(["--other", appHome]));
    }
}
