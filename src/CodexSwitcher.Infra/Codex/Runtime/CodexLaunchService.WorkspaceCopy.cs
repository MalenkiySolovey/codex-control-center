using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.Core.Settings.Models;

namespace CodexSwitcher.Infra.Codex.Runtime;

public sealed partial class CodexLaunchService
{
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
