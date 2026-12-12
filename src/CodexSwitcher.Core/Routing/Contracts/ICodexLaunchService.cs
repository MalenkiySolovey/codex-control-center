using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Models;

namespace CodexSwitcher.Core.Routing.Contracts;

/// <summary>Starts and controls isolated Codex sessions owned by Switchboard.</summary>
public interface ICodexLaunchService
{
    event EventHandler? SessionsChanged;
    event Action<string>? WarningRaised;

    IReadOnlyList<CodexLaunchSession> GetRunningSessions();

    bool IsChatGptProfileInUse(Guid profileId);

    Task<CodexLaunchSession> LaunchAsync(
        CodexLaunchProfile profile,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the explicitly configured primary Codex Desktop profile or activates it when already running.</summary>
    Task<CodexLaunchSession> OpenMainDesktopAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops the selected session if it is still owned and running.</summary>
    Task StopSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Stops sessions started by this instance during automatic application shutdown.</summary>
    Task StopAllAsync(CancellationToken cancellationToken = default);
}

public interface ICodexManagedDefaultSelection
{
    void SetManagedDefaultProfile(Guid sessionId, Guid profileId);
}

public sealed record ManagedThreadReplacementChoices(Guid SessionId, long AdmissionRevision, IReadOnlyList<CodexThreadSummary> Threads);

public interface ICodexManagedThreadReplacement
{
    Task<ManagedThreadReplacementChoices> ListReplacementChoicesAsync(Guid targetProfileId, CancellationToken cancellationToken);
    Task ReplaceThreadConnectionAsync(Guid sessionId, long admissionRevision, Guid threadId, Guid targetProfileId,
        CancellationToken cancellationToken);
}
