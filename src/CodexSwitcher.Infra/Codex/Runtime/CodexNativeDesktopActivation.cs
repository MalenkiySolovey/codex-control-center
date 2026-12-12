using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Lifecycle;
using Codex.RuntimeKit.Lifecycle;

namespace CodexSwitcher.Infra.Codex.Runtime;

internal sealed class NativeCodexActivationUnverifiedException(Exception? cause = null) : InvalidOperationException(
    "Windows accepted a Native Codex activation, but the matching desktop process was not verified. Check the original Codex window before retrying.", cause);

internal static class CodexNativeDesktopActivation
{
    private static readonly Guid ActivationManagerClass = new("45BA127D-10A8-46EA-8AB7-56EA9078943C");

    internal static void Activate(CodexDesktopInstallation installation) =>
        Activate(installation, ActivateRegisteredApplication);

    internal static void Activate(CodexDesktopInstallation installation, Func<string, int> requestActivation,
        Func<Process, CodexDesktopInstallation, bool>? hasStoreIdentity = null)
    {
        var pid = requestActivation(installation.ApplicationUserModelId);
        if (pid <= 0)
            throw new NativeCodexActivationUnverifiedException();

        try
        {
            using var candidate = Process.GetProcessById(pid);
            using var current = Process.GetCurrentProcess();
            _ = candidate.Handle; // Pin the process identity through the check.
            if (candidate.HasExited || candidate.SessionId != current.SessionId ||
                CodexProcessLifecycle.TryGetStartTime(candidate) is null ||
                !string.Equals(CodexProcessLifecycle.TryGetExecutablePath(candidate), installation.ExecutablePath,
                    StringComparison.OrdinalIgnoreCase) ||
                !(hasStoreIdentity ?? CodexDesktopManagedLauncher.IsRegisteredStoreProcess)(candidate, installation))
                throw new NativeCodexActivationUnverifiedException();
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or NotSupportedException)
        {
            throw new NativeCodexActivationUnverifiedException(error);
        }

        // This establishes a live package process before the caller releases the CCC
        // lease. It is not proof of a profile owner, an initialized window, or idle work.
    }


    private static int ActivateRegisteredApplication(string appUserModelId)
    {
        object? instance = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ActivationManagerClass, throwOnError: true)!;
            instance = Activator.CreateInstance(type);
            if (instance is not IApplicationActivationManager activation)
                throw new InvalidOperationException("The Windows application activation manager is unavailable.");
            var hr = activation.ActivateApplication(appUserModelId, null, 0, out var pid);
            if (hr < 0) throw new InvalidOperationException("Windows declined the registered Native Codex activation.", Marshal.GetExceptionForHR(hr));
            return pid;
        }
        catch (COMException error)
        {
            throw new InvalidOperationException("The Windows application activation manager could not activate Native Codex.", error);
        }
        finally
        {
            if (instance is not null) _ = Marshal.FinalReleaseComObject(instance);
        }
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        // ActivateApplication is the first method after IUnknown in the documented interface.
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out int processId);
    }
}
