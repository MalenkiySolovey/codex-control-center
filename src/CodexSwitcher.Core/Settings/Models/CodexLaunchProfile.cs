using Codex.RuntimeKit.Lifecycle;
using Codex.RuntimeKit.Configuration;
namespace CodexSwitcher.Core.Settings.Models;

/// <summary>Credential source used by an isolated Codex launch.</summary>
public enum CodexLaunchTargetKind
{
    ChatGptAccount = 1,
    ApiProvider = 2,
}

public static class CodexDesktopBalanceLaunchPolicy
{
    public static bool ShouldEnableLoopbackDebugging(bool integrationEnabled, CodexLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return integrationEnabled &&
               profile.TargetKind == CodexLaunchTargetKind.ApiProvider &&
               profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop;
    }
}

/// <summary>
/// A user-visible launch recipe. It stores profile references and launch preferences only;
/// credentials remain in the encrypted account vault or API-key secret store.
/// </summary>
public sealed class CodexLaunchProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public CodexLaunchTargetKind TargetKind { get; set; }
    public CodexLaunchRuntimeKind RuntimeKind { get; set; }
    public Guid CredentialProfileId { get; set; }
    public string? Model { get; set; }
    public bool UseManagedWorkspace { get; set; }
    public bool UseMultipleProviders { get; set; }
    /// <summary>Starts the regular Desktop profile over the main Codex conversation storage.</summary>
    public bool UseMainDesktop { get; set; }
    /// <summary>
    /// Shares Codex conversation/session storage and SQLite state with the main Codex home.
    /// Credentials, provider configuration, and Desktop user data remain profile-scoped.
    /// </summary>
    public bool ShareChatsWithMainCodex { get; set; }
    public string WorkingDirectory { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>Read-only UI projection of one process launched and owned by Switchboard.</summary>
public sealed record CodexLaunchSession(
    Guid Id,
    Guid LaunchProfileId,
    CodexLaunchTargetKind TargetKind,
    CodexLaunchRuntimeKind RuntimeKind,
    string ProfileName,
    string CredentialName,
    string? Model,
    string WorkingDirectory,
    int ProcessId,
    DateTimeOffset StartedAt)
{
    /// <summary>The isolated CODEX_HOME recorded by the managed launch owner.</summary>
    public string? CodexHomePath { get; init; }

    /// <summary>Credential profile captured for this managed process when it started.</summary>
    public Guid CredentialProfileId { get; init; }

    /// <summary>API credential owner captured when this managed session started.</summary>
    public Guid? CredentialOwnerId { get; init; }

    /// <summary>Non-secret credential revision captured when this managed session started.</summary>
    public string? CredentialRevision { get; init; }
    public string? ConfigurationRevision { get; init; }
    public string? SourceConfigurationHash { get; init; }
    public string? DesiredConfigurationRevision { get; init; }
    public CodexProfileRevisionState? ProfileRevisionState { get; init; }
    public bool UseMultipleProviders { get; init; }
    public string? DesktopUserDataDirectory { get; init; }

    public string RuntimeLabel => DesktopUserDataDirectory is not null ? "Main Codex Desktop" :
        RuntimeKind == CodexLaunchRuntimeKind.Desktop ? "Codex Desktop · Experimental" : "Codex CLI";
}

/// <summary>Separates a validated source from a revision confirmed in a running native worker.</summary>
public sealed record CodexConnectionRevision(string SessionName, string? DesiredRevisionId,
    string? RunningRevisionId, CodexProfileRevisionState State, bool RequiresRelaunch);
