namespace CodexSwitcher.Infra.Codex.Runtime;

internal sealed class ManagedMainDesktopQuitUnconfirmedException(string message, Exception? cause = null)
    : InvalidOperationException(message, cause);

/// <summary>
/// Keeps new work out after a one-way quit signal, even if the caller abandons the transition.
/// Owned by the session and accessed under its completion gate.
/// </summary>
internal sealed class ManagedMainDesktopQuit : IDisposable
{
    private IDisposable? _reservedAdmission;

    internal bool SignalMayHaveBeenIssued => Volatile.Read(ref _reservedAdmission) is not null;

    internal async Task ConfirmAsync(
        Func<CancellationToken, Task<IDisposable>> reserveIdle,
        Func<CancellationToken, ValueTask<IDisposable>> verifyAndHoldProcessInventory,
        Func<IDisposable?> signalSupervisor,
        Func<CancellationToken, Task<int>> waitForDesktopExit,
        TimeSpan exitTimeout,
        CancellationToken cancellationToken)
    {
        if (SignalMayHaveBeenIssued) throw Unconfirmed();
        IDisposable? idle = await reserveIdle(cancellationToken).ConfigureAwait(false);
        IDisposable? supervisor = null;
        try
        {
            using (await verifyAndHoldProcessInventory(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Do not undo this fence on an uncertain signal/exit. A late quit would
                // otherwise race newly admitted work. Session cleanup owns it from here.
                _reservedAdmission = idle;
                idle = null;
                try { supervisor = signalSupervisor(); }
                catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                {
                    throw Unconfirmed(error);
                }
                if (supervisor is null)
                {
                    Dispose(); // The lifecycle API verified that no quit signal was issued.
                    throw new InvalidOperationException("The owned Codex quit supervisor could not be verified.");
                }
            }

            // Cancellation before signaling is harmless; after signaling, still resolve the
            // actual exit (bounded) before the caller decides whether to open another mode.
            using var timeout = new CancellationTokenSource(exitTimeout);
            int exitCode;
            try { exitCode = await waitForDesktopExit(timeout.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or
                OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                throw Unconfirmed(error);
            }
            if (exitCode != 0) throw Unconfirmed();
        }
        finally
        {
            supervisor?.Dispose();
            idle?.Dispose();
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _reservedAdmission, null)?.Dispose();

    private static ManagedMainDesktopQuitUnconfirmedException Unconfirmed(Exception? cause = null) => new(
        "Managed Codex did not confirm an orderly exit. No other mode was opened. Check the existing window and use its normal Quit command if it is still running.", cause);
}
