namespace CodexSwitcher.Core.Routing.Contracts;

/// <summary>Holds exclusive CCC main Desktop ownership across mutation and any one-shot reopen.</summary>
public interface IMainDesktopSwitchTransition : IDisposable
{
    bool StoppedManagedDesktop { get; }
    Task ReopenManagedAsync(CancellationToken cancellationToken);
}

/// <summary>A user-visible, credential-free reason an anticipated Switch could not proceed.</summary>
public sealed class MainDesktopSwitchRefusedException(string reason) : InvalidOperationException(reason);
