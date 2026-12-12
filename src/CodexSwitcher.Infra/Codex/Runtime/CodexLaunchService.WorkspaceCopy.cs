using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.Core.Settings.Models;

namespace CodexSwitcher.Infra.Codex.Runtime;

public sealed partial class CodexLaunchService
{
    public bool CanReceiveWorkspaceCopy(CodexLaunchProfile source, CodexLaunchProfile destination)
    {
        if (source.Id == destination.Id || !IsIsolatedDesktop(source) || !IsIsolatedDesktop(destination) ||
            source.TargetKind != destination.TargetKind ||
            (source.TargetKind == CodexLaunchTargetKind.ApiProvider &&
                source.CredentialProfileId != destination.CredentialProfileId)) return false;
        try
        {
            var home = GetHomePath(_paths.LaunchHomesDir, destination);
            CodexProfileFiles.ValidateLocalPath(home);
            return !Directory.Exists(home) && !File.Exists(home);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    public Task CopyWorkspaceAsync(CodexLaunchProfile source, CodexLaunchProfile destination,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.CodexLaunchProfiles.Contains(source) || !_settings.CodexLaunchProfiles.Contains(destination) ||
            !CanReceiveWorkspaceCopy(source, destination))
            throw new InvalidOperationException("Choose a new, compatible Desktop profile.");

        return Task.Run(() =>
        {
            var installation = ResolveDesktopInstallation();
            if (!CodexStoppedWorkspaceReceipt.IsQualified(installation))
                throw new NotSupportedException("This Desktop version has not been qualified for offline copies.");
            var provider = destination.TargetKind == CodexLaunchTargetKind.ChatGptAccount ? "openai" :
                _providerStore.GetById(destination.CredentialProfileId)?.StableCodexProviderId;
            if (string.IsNullOrWhiteSpace(provider))
                throw new InvalidOperationException("The selected API provider is unavailable.");
            using var lease = ReserveWorkspaceCopy(source, destination);
            var publication = CodexWorkspaceCopyPublication.Begin(lease.DestinationHome);
            publication.Prepare((batch, _) =>
            {
                var staged = lease.StageNativeProjection(batch, cancellationToken);
                // A profile may have been edited since the source was stopped. Native
                // thread/list filters by provider, even if the UI labels still match.
                using var state = new CodexWorkspaceSqlite(Path.Combine(staged, "state_5.sqlite"));
                if (state.Read("SELECT 1 FROM threads WHERE model_provider IS NOT ? LIMIT 1", provider).Count != 0)
                    throw new InvalidDataException("This workspace contains threads for another model provider.");
            });
            if (ResolveDesktopInstallation() != installation)
                throw new InvalidOperationException("Codex Desktop changed while copying the workspace.");
            publication.Publish(cancellationToken);
        }, cancellationToken);
    }

    internal CodexStoppedWorkspaceCopyLease ReserveWorkspaceCopy(CodexLaunchProfile source, CodexLaunchProfile destination)
    {
        ValidateProfile(source);
        ValidateProfile(destination);
        if (source.Id == destination.Id || !IsIsolatedDesktop(source) || !IsIsolatedDesktop(destination))
            throw new InvalidOperationException("An offline copy requires two distinct isolated Codex Desktop profiles.");

        var sourceLease = CodexLaunchHomeLease.Acquire(_paths.Root, source.Id);
        CodexLaunchHomeLease? destinationLease = null;
        try
        {
            // Acquisitions are nonblocking, so simultaneous requests in reverse order cannot deadlock.
            destinationLease = CodexLaunchHomeLease.Acquire(_paths.Root, destination.Id);
            var sourceHome = GetHomePath(_paths.LaunchHomesDir, source);
            var destinationHome = GetHomePath(_paths.LaunchHomesDir, destination);
            var desktopData = Path.Combine(sourceHome, "user-data");
            var manifest = GetManifestPath(sourceHome);
            var auth = CodexRuntimeAuthFile.GetPath(sourceHome);
            var shared = Path.Combine(sourceHome, SharedChatsManifestFileName);
            foreach (var path in new[] { desktopData, manifest, auth, shared, destinationHome })
                CodexProfileFiles.ValidateLocalPath(path);

            if (!Directory.Exists(desktopData) || !sourceLease.HasStopReceipt(sourceHome))
                throw new InvalidOperationException("Stop the source with Control Center before preparing an offline copy.");
            if (File.Exists(manifest) || File.Exists(auth) || File.Exists(shared) ||
                Directory.Exists(manifest) || Directory.Exists(auth) || Directory.Exists(shared))
                throw new InvalidOperationException("The source still has pending recovery or a legacy shared workspace.");
            if (Directory.Exists(destinationHome) || File.Exists(destinationHome))
                throw new InvalidOperationException("An offline copy cannot overwrite an existing destination profile.");

            return new CodexStoppedWorkspaceCopyLease(sourceHome, destinationHome, sourceLease, destinationLease);
        }
        catch
        {
            try { destinationLease?.Dispose(); }
            finally { sourceLease.Dispose(); }
            throw;
        }
    }

    private static bool IsIsolatedDesktop(CodexLaunchProfile profile) =>
        profile.RuntimeKind == CodexLaunchRuntimeKind.Desktop && !profile.UseMainDesktop && !profile.UseManagedWorkspace &&
        !profile.UseMultipleProviders && !profile.ShareChatsWithMainCodex && string.IsNullOrWhiteSpace(profile.Arguments);
}
