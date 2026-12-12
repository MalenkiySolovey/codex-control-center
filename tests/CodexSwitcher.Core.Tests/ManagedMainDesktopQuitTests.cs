using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class ManagedMainDesktopQuitTests
{
    [Fact]
    public async Task OnlySignalsWhileBothReservationsAreHeldAndRetainsAdmissionThroughCleanup()
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var inventory = new TestLease();
        using var supervisor = new TestLease();
        var requested = false;

        await quit.ConfirmAsync(_ => Reserve(idle), _ => Inventory(inventory), () =>
        {
            Assert.False(idle.Released);
            Assert.False(inventory.Released);
            requested = true;
            return supervisor;
        }, _ =>
        {
            Assert.True(requested);
            Assert.False(idle.Released);
            Assert.True(inventory.Released);
            Assert.False(supervisor.Released);
            return Task.FromResult(0);
        }, TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.True(supervisor.Released);
        Assert.True(quit.SignalMayHaveBeenIssued);
        Assert.False(idle.Released);
        quit.Dispose(); // Completion of the old session, not exit of just its PID.
        Assert.True(idle.Released);
    }

    [Fact]
    public async Task UnverifiedInventoryOrCancellationBeforeSignalDoesNotLeaveAGateClosed()
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var cancelledIdle = new TestLease();
        using var inventory = new TestLease();
        using var caller = new CancellationTokenSource();
        var signals = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => quit.ConfirmAsync(_ => Reserve(idle),
            _ => throw new InvalidOperationException("unverified inventory"), Signal, UnexpectedExit, TimeSpan.FromSeconds(3), CancellationToken.None));
        Assert.True(idle.Released);
        Assert.False(quit.SignalMayHaveBeenIssued);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => quit.ConfirmAsync(_ => Reserve(cancelledIdle), _ =>
        {
            caller.Cancel();
            return Inventory(inventory);
        }, Signal, UnexpectedExit, TimeSpan.FromSeconds(3), caller.Token));
        Assert.Equal(0, signals);
        Assert.True(inventory.Released && cancelledIdle.Released);
        Assert.False(quit.SignalMayHaveBeenIssued);

        IDisposable? Signal() { signals++; return null; }
    }

    [Fact]
    public async Task AnUnverifiedSupervisorDoesNotWaitOrFenceANewAttempt()
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var inventory = new TestLease();
        await Assert.ThrowsAsync<InvalidOperationException>(() => quit.ConfirmAsync(_ => Reserve(idle), _ => Inventory(inventory),
            () => null, UnexpectedExit, TimeSpan.FromSeconds(3), CancellationToken.None));
        Assert.True(idle.Released && inventory.Released);
        Assert.False(quit.SignalMayHaveBeenIssued);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonzeroExitOrTimeoutRetainsAdmissionAndProhibitsAnotherSignal(bool timeout)
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var inventory = new TestLease();
        using var supervisor = new TestLease();
        var signals = 0;
        var waits = 0;

        await Assert.ThrowsAsync<ManagedMainDesktopQuitUnconfirmedException>(AttemptAsync);
        Assert.True(quit.SignalMayHaveBeenIssued);
        Assert.True(supervisor.Released && inventory.Released);
        Assert.False(idle.Released);
        await Assert.ThrowsAsync<ManagedMainDesktopQuitUnconfirmedException>(AttemptAsync);
        Assert.Equal(1, signals);
        Assert.Equal(1, waits);
        quit.Dispose();
        Assert.True(idle.Released);

        Task AttemptAsync() => quit.ConfirmAsync(_ => Reserve(idle), _ => Inventory(inventory), () =>
        {
            signals++;
            return supervisor;
        }, async token =>
        {
            waits++;
            if (timeout) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 7;
        }, TimeSpan.FromMilliseconds(40), CancellationToken.None);
    }

    [Fact]
    public async Task AnAmbiguousSignalFailureNeverReopensAdmissionOrWaitsForAnotherProcess()
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var inventory = new TestLease();
        var failure = new IOException("lost supervisor receipt");
        var result = await Assert.ThrowsAsync<ManagedMainDesktopQuitUnconfirmedException>(() => quit.ConfirmAsync(
            _ => Reserve(idle), _ => Inventory(inventory), () => throw failure,
            UnexpectedExit, TimeSpan.FromSeconds(3), CancellationToken.None));
        Assert.Same(failure, result.InnerException);
        Assert.True(quit.SignalMayHaveBeenIssued);
        Assert.False(idle.Released);
        Assert.True(inventory.Released);
    }

    [Fact]
    public async Task CallerCancellationAfterSignalingDoesNotReleaseAdmissionOrCancelExitVerification()
    {
        using var quit = new ManagedMainDesktopQuit();
        using var idle = new TestLease();
        using var inventory = new TestLease();
        using var supervisor = new TestLease();
        using var caller = new CancellationTokenSource();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var stop = quit.ConfirmAsync(_ => Reserve(idle), _ => Inventory(inventory), () =>
        {
            caller.Cancel();
            return supervisor;
        }, token => exited.Task.WaitAsync(token), TimeSpan.FromSeconds(3), caller.Token);
        Assert.True(caller.IsCancellationRequested);
        Assert.False(stop.IsCompleted);
        Assert.False(idle.Released);
        exited.TrySetResult(0);
        await stop;
        Assert.False(idle.Released);
    }

    [Fact]
    public void TransitionRetainsTheExistingCrossRootLockHandleWithoutAReacquireGap()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TestSupport.TempDir();
        using var initial = MainCodexDesktopLease.Acquire(temp.Root);
        var handle = initial.TransferToSession();
        using var transition = MainCodexDesktopLease.ReclaimStoppedSession(handle);
        Assert.Throws<InvalidOperationException>(() => MainCodexDesktopLease.Acquire(temp.Root));
        transition.Dispose();
        using var next = MainCodexDesktopLease.Acquire(temp.Root);
    }

    private static Task<IDisposable> Reserve(TestLease lease) => Task.FromResult<IDisposable>(lease);
    private static ValueTask<IDisposable> Inventory(TestLease lease) => ValueTask.FromResult<IDisposable>(lease);
    private static Task<int> UnexpectedExit(CancellationToken _) => throw new InvalidOperationException("No exit should be awaited.");

    private sealed class TestLease : IDisposable
    {
        internal bool Released { get; private set; }
        public void Dispose() => Released = true;
    }
}
