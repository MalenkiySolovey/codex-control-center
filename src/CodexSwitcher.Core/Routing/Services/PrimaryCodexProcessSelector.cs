using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Routing.Models;

namespace CodexSwitcher.Core.Routing.Services;

/// <summary>Fail-closed selection of the one responsive primary Store window for global switch.</summary>
public static class PrimaryCodexProcessSelector
{
    public static IReadOnlyList<CodexProcessInfo> Capture(IProcessManager processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var first = processes.FindRunningCodexProcesses();
        var hasVerifiedIdentity = first.Any(process => process.StartTimeUtc is not null);
        if (!hasVerifiedIdentity)
        {
            var candidates = first.Where(process => process.IsClosable).ToList();
            if (candidates.Any(process => !processes.CanRestartPrimary(process)))
                throw UnverifiedPrimary();
            return candidates;
        }

        if (first.Any(process => process.Kind == CodexProcessKind.Cli))
            throw new InvalidOperationException("The primary Codex switch requires an idle Store window; a Codex CLI process is also running.");

        var windows = first.Where(process => process.Kind == CodexProcessKind.DesktopApp &&
            process.HasMainWindow && process.IsResponding && process.StartTimeUtc is not null).ToArray();
        if (windows.Length != 1)
            throw new InvalidOperationException("The primary Codex switch could not identify exactly one responsive Store window.");

        var verified = windows[0];
        var second = processes.FindRunningCodexProcesses()
            .Where(process => process.Pid == verified.Pid)
            .SingleOrDefault();
        if (second is null || !SameIdentity(verified, second) ||
            !second.HasMainWindow || !second.IsResponding)
            throw new InvalidOperationException("The primary Store process changed during switch verification.");

        if (!processes.CanRestartPrimary(second)) throw UnverifiedPrimary();
        return [verified];
    }

    internal static async Task<(IReadOnlyList<CodexProcessInfo> Closed, string? Refusal)> CloseForSwitchAsync(
        IProcessManager processes,
        IReadOnlyList<CodexProcessInfo> targets,
        SwitchExecutionOptions options,
        CancellationToken cancellationToken)
    {
        if (targets.Count > 0 && !options.PrimaryRestartConfirmed)
            return ([], "Confirm restarting the primary Codex window before switching.");

        var closed = targets.Count == 0 ? [] : await processes.CloseGracefullyThenKillAsync(
            targets, options.GracefulCloseTimeout, cancellationToken).ConfigureAwait(false);
        if (closed.Count != targets.Count || targets.Any(target => !closed.Any(process => SameIdentity(target, process))))
            return (closed, "The primary Codex window did not exit normally. The switch was not applied.");
        if (processes.AnyCodexCliRunning())
            return (closed, "A Codex CLI process is still running. The switch was not applied.");

        return (closed, null);
    }

    internal static bool SameIdentity(CodexProcessInfo expected, CodexProcessInfo actual) =>
        expected.Pid == actual.Pid && expected.StartTimeUtc == actual.StartTimeUtc && expected.Kind == actual.Kind &&
        string.Equals(expected.ExecutablePath, actual.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException UnverifiedPrimary() => new(
        "Control Center cannot verify that the running Codex window owns the primary profile and is idle. Close the primary Codex normally after its work finishes before switching.");
}
