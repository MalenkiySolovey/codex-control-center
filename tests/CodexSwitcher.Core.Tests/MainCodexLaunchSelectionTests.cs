using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class MainCodexLaunchSelectionTests
{
    [Theory]
    [InlineData(@"D:\WindowsApps\OpenAI.Codex_26.1209.2433.0_x64__2p2nqsd0c76g0\app\resources\codex.exe", true)]
    [InlineData(@"C:\Users\test\AppData\Roaming\npm\codex.exe", false)]
    [InlineData(@"C:\Tools\ChatGPT.exe", false)]
    [InlineData(null, false)]
    public void StoreDetectionDoesNotDependOnTheCurrentlyRegisteredVersion(string? executable, bool expected)
    {
        Assert.Equal(expected, CodexLaunchService.IsStoreDesktopProcessPath(executable, null));
    }

    [Fact]
    public void ActiveApiProducesInternalMainLaunchWithoutSavedProfile()
    {
        var api = new ApiProviderProfile { Id = Guid.NewGuid(), MultiplexerEnabled = true };
        var launch = CodexLaunchService.CreateMainDesktopLaunch(new ActiveTarget.Api(api), null);

        Assert.Equal(api.Id, launch.CredentialProfileId);
        Assert.Equal(CodexLaunchTargetKind.ApiProvider, launch.TargetKind);
        Assert.True(launch.UseMainDesktop && launch.UseMultipleProviders && launch.UseManagedWorkspace);

        api.MultiplexerEnabled = false;
        Assert.Throws<InvalidOperationException>(() => CodexLaunchService.CreateMainDesktopLaunch(new ActiveTarget.Api(api), null));
    }

    [Fact]
    public void ManagedRestartMatchesConnectionIdentityNotModelSlug()
    {
        var first = new ApiProviderProfile { Id = Guid.NewGuid(), MultiplexerEnabled = true, SelectedModel = "same-model" };
        var second = new ApiProviderProfile { Id = Guid.NewGuid(), MultiplexerEnabled = true, SelectedModel = "same-model" };
        var launch = CodexLaunchService.CreateMainDesktopLaunch(new ActiveTarget.Api(first), null);

        Assert.True(CodexLaunchService.MatchesSwitchTarget(launch, new ActiveTarget.Api(first)));
        Assert.False(CodexLaunchService.MatchesSwitchTarget(launch, new ActiveTarget.Api(second)));
        Assert.False(CodexLaunchService.MatchesSwitchTarget(launch, new ActiveTarget.ChatGpt(first.Id)));
    }

    [Fact]
    public void UnknownExternalAndMismatchedAccountNeverFallBackToAnotherConnection()
    {
        var account = new ProfileMetadata { Id = Guid.NewGuid(), IsActive = true, MultiplexerEnabled = true };
        var active = new ActiveTarget.ChatGpt(account.Id, null);
        Assert.Equal(account.Id, CodexLaunchService.CreateMainDesktopLaunch(active, account).CredentialProfileId);
        Assert.Throws<InvalidOperationException>(() => CodexLaunchService.CreateMainDesktopLaunch(active, null));
        Assert.Throws<InvalidOperationException>(() => CodexLaunchService.CreateMainDesktopLaunch(new ActiveTarget.ChatGpt(Guid.NewGuid(), null), account));
        Assert.Throws<InvalidOperationException>(() => CodexLaunchService.CreateMainDesktopLaunch(new ActiveTarget.External("unverified"), account));
    }
}
