using System.Diagnostics;
using Codex.RuntimeKit.AppServer;
using CodexSwitcher.Core.Routing.Contracts;

namespace CodexSwitcher.Infra.Codex.Threads;

/// <summary>Supplies Control Center process tracking and client metadata to RuntimeKit.</summary>
public static class ControlCenterAppServer
{
    public static CodexAppServerClient Create(string executable, string home, ISwitchboardCodexProcessRegistry? registry = null) =>
        new(CreateOptions(executable, home, registry));

    internal static AppServerClientOptions CreateOptions(string executable, string home, ISwitchboardCodexProcessRegistry? registry) => new()
    {
        ExecutablePath = executable,
        CodexHome = home,
        ClientInfo = new AppServerClientInfo("CodexSwitchboard", "Codex Switchboard", "1.0.0"),
        ProcessLifecycleObserver = registry is null ? null : new CodexAppServerProcessLifecycleObserverAdapter(registry),
    };
}

internal sealed class CodexAppServerProcessLifecycleObserverAdapter(ISwitchboardCodexProcessRegistry registry)
    : IAppServerProcessLifecycleObserver
{
    public async ValueTask<IDisposable?> AcquireStartLeaseAsync(CancellationToken cancellationToken) =>
        await registry.AcquireProcessLifecycleLeaseAsync(cancellationToken).ConfigureAwait(false);

    public void RegisterStartedProcess(Process process) => registry.RegisterOwnedProcess(process);

    public void UnregisterExitedProcess(int processId) => registry.UnregisterOwnedProcess(processId);
}
