using Codex.RuntimeKit.Desktop.Discovery;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace CodexSwitcher.App.Features.CodexDesktopBalance;

/// <summary>Adapts Windows package registration and content checks to RuntimeKit.</summary>
internal sealed class WindowsStorePackageVerifier : ICodexDesktopStorePackageVerifier
{
    public bool IsTrusted(CodexDesktopInstallation installation) => FindStorePackage(installation) is not null;

    public async ValueTask<CodexDesktopPackageIntegrity> VerifyContentAsync(
        CodexDesktopInstallation installation, CancellationToken cancellationToken)
    {
        var package = FindStorePackage(installation);
        if (package is null) return CodexDesktopPackageIntegrity.Unavailable;
        return await package.VerifyContentIntegrityAsync().AsTask(cancellationToken).ConfigureAwait(false)
            ? CodexDesktopPackageIntegrity.Verified : CodexDesktopPackageIntegrity.Invalid;
    }

    private static Package? FindStorePackage(CodexDesktopInstallation installation)
    {
        var installLocation = installation.InstallLocation;
        var name = Path.GetFileName(installLocation);
        var package = new PackageManager().FindPackageForUser(string.Empty, name);
        return package is { SignatureKind: PackageSignatureKind.Store, IsDevelopmentMode: false } &&
            package.Id.FamilyName == installation.PackageFamilyName && package.Status.VerifyIsOK() &&
            string.Equals(package.InstalledLocation.Path, installLocation, StringComparison.OrdinalIgnoreCase) ? package : null;
    }
}
