using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Models;

namespace CodexSwitcher.Core.Routing.Contracts;

public enum MainCodexDesktopState { NotDetected, Managed, Transition, Unverified }

/// <summary>Starts and controls isolated Codex sessions owned by Switchboard.</summary>
public interface ICodexLaunchService
{
    event EventHandler? SessionsChanged;
    event Action<string>? WarningRaised;

    IReadOnlyList<CodexLaunchSession> GetRunningSessions();

    /// <summary>Reads the selected connection's revisions across owned sessions without starting or contacting a worker.</summary>
    IReadOnlyList<CodexConnectionRevision> ReadConnectionRevisions(Guid profileId);

    bool IsChatGptProfileInUse(Guid profileId);

    /// <summary>Excludes only the main session that a confirmed global Switch can stop.</summary>
    bool IsChatGptProfileInUseOutsideMainDesktop(Guid profileId) => IsChatGptProfileInUse(profileId);

    Task<CodexLaunchSession> LaunchAsync(
        CodexLaunchProfile profile,
        CancellationToken cancellationToken = default);

    bool CanReceiveWorkspaceCopy(CodexLaunchProfile source, CodexLaunchProfile destination) => false;

    Task CopyWorkspaceAsync(CodexLaunchProfile source, CodexLaunchProfile destination,
        CancellationToken cancellationToken = default) => Task.FromException(new NotSupportedException());

    MainCodexDesktopState ReadMainDesktopState() => MainCodexDesktopState.Unverified;

    /// <summary>Opens the main Codex Desktop in managed mode, or activates the verified owned session.</summary>
    Task<CodexLaunchSession> OpenMainDesktopAsync(CancellationToken cancellationToken = default);

    Task OpenNativeMainDesktopAsync(CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException());

    ValueTask<IMainDesktopSwitchTransition> AcquireMainDesktopSwitchGuardAsync(
        ActiveTarget target, bool managedRestartConfirmed, CancellationToken cancellationToken = default) =>
        ValueTask.FromException<IMainDesktopSwitchTransition>(new NotSupportedException());

    /// <summary>Reserve orderly CCC exit without detaching the transport of a live main session.</summary>
    bool TryBeginMainDesktopShutdown() => true;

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
