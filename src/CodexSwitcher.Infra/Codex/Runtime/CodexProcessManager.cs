using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Lifecycle;
using CodexSwitcher.Core.Common.Logging;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Common.Time;
using CodexSwitcher.Core.Providers.Catalog;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Security.Secrets;
using CodexSwitcher.Core.Security.Totp;
using CodexSwitcher.Core.Security.Verification;
using CodexSwitcher.Core.Settings.Contracts;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Core.Threads.Contracts;
using CodexSwitcher.Core.Threads.Models;
using CodexSwitcher.Core.Transfer.Contracts;
using CodexSwitcher.Core.Transfer.Models;
using CodexSwitcher.Core.Transfer.Services;
using CodexSwitcher.Core.Usage.Contracts;
using CodexSwitcher.Core.Usage.Formatting;
using CodexSwitcher.Core.Usage.Models;
using CodexSwitcher.Core.Usage.Services;
using CodexSwitcher.Infra.Accounts.Storage;
using CodexSwitcher.Infra.Codex.Routing;
using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Infra.Codex.Threads;
using CodexSwitcher.Infra.Codex.Usage;
using CodexSwitcher.Infra.Common.Logging;
using CodexSwitcher.Infra.Common.Paths;
using CodexSwitcher.Infra.Common.Storage;
using CodexSwitcher.Infra.Common.Time;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Secrets;
using CodexSwitcher.Infra.Providers.Storage;
using CodexSwitcher.Infra.Scheduling;
using CodexSwitcher.Infra.Security.Totp;
using CodexSwitcher.Infra.Settings;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using System.Diagnostics;

namespace CodexSwitcher.Infra.Codex.Runtime;

using SysProcess = System.Diagnostics.Process;

/// <summary>
/// Descobre e controla processos do Codex do usuário/sessão atual. Classifica por caminho do
/// executável (curado) para evitar falsos positivos. Nunca toca editores/IDE. O app desktop é
/// empacotado (MSIX, em WindowsApps) e é reaberto diretamente pelo AppUserModelID registrado no
/// Windows — nunca por <c>codex app</c>, que pode invocar o bootstrapper/atualizador. Ver §4.5.
/// </summary>
public sealed class CodexProcessManager : IProcessManager
{
    private readonly ISwitchboardCodexProcessRegistry? _registry;

    public CodexProcessManager() : this(null)
    {
    }

    public CodexProcessManager(ISwitchboardCodexProcessRegistry? registry = null)
    {
        _registry = registry;
    }

    public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses()
    {
        using var lifecycleLease = _registry?.AcquireProcessLifecycleLease();
        var currentSession = SafeSessionId(SysProcess.GetCurrentProcess());
        var ownedProcessIds = new HashSet<int>(_registry?.GetOwnedProcessTreeIds() ?? Array.Empty<int>());
        var found = new List<CodexProcessInfo>();

        // O pacote OpenAI.Codex atual usa ChatGPT.exe para o desktop app; a CLI é codex.exe.
        foreach (var processName in new[] { "ChatGPT", "codex" })
        {
            foreach (var proc in SysProcess.GetProcessesByName(processName))
            {
                try
                {
                    if (SafeSessionId(proc) != currentSession)
                        continue; // só a sessão atual (ponto 26)

                    if (ownedProcessIds.Contains(proc.Id))
                        continue; // Root/descendant launched by Switchboard; don't include it in route-switch targets.

                    var path = SafeExecutablePath(proc);
                    if (path is null)
                        continue;

                    var kind = Classify(path.ToLowerInvariant());
                    if (kind == CodexProcessKind.Unknown)
                        continue;

                    DateTimeOffset? startTime = null;
                    try { startTime = proc.StartTime.ToUniversalTime(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    var hasMainWindow = proc.MainWindowHandle != IntPtr.Zero;
                    var responding = false;
                    try { responding = proc.Responding; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    found.Add(new CodexProcessInfo(proc.Id, proc.ProcessName, path, null, kind)
                    {
                        StartTimeUtc = startTime,
                        HasMainWindow = hasMainWindow,
                        IsResponding = responding,
                    });
                }
                catch (InvalidOperationException) { /* processo terminou */ }
                finally { proc.Dispose(); }
            }
        }

        return found;
    }

    public bool AnyCodexCliRunning() =>
        FindRunningCodexProcesses().Any(p => p.Kind == CodexProcessKind.Cli);

    public async Task<IReadOnlyList<CodexProcessInfo>> CloseGracefullyThenKillAsync(
        IReadOnlyList<CodexProcessInfo> targets, TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        using var lifecycleLease = _registry is null
            ? null
            : await _registry.AcquireProcessLifecycleLeaseAsync(cancellationToken).ConfigureAwait(false);
        var ownedProcessIds = new HashSet<int>(_registry?.GetOwnedProcessTreeIds() ?? Array.Empty<int>());
        if (targets.Count != 1) return [];
        var target = targets[0];
        if (target.Kind != CodexProcessKind.DesktopApp || target.StartTimeUtc is null ||
            ownedProcessIds.Contains(target.Pid) || !((IProcessManager)this).CanRestartPrimary(target)) return [];

        using var proc = TryGetProcess(target.Pid);
        if (proc is null) return [];
        try
        {
            // Pin the process handle and recheck the captured identity before addressing its window.
            _ = proc.Handle;
            if (proc.HasExited || proc.StartTime.ToUniversalTime() != target.StartTimeUtc ||
                !string.Equals(SafeExecutablePath(proc), target.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                proc.MainWindowHandle == IntPtr.Zero || !proc.Responding) return [];

            cancellationToken.ThrowIfCancellationRequested();
            if (!proc.CloseMainWindow()) return [];
            await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(gracefulTimeout, cancellationToken).ConfigureAwait(false);
            return [target];
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    public async Task<bool> CloseDesktopGracefullyAsync(
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracefulTimeout, TimeSpan.Zero);

        var candidates = FindRunningCodexProcesses()
            .Where(process => process.Kind == CodexProcessKind.DesktopApp)
            .ToArray();
        if (candidates.Length == 0)
        {
            return true;
        }

        using var lifecycleLease = _registry is null
            ? null
            : await _registry.AcquireProcessLifecycleLeaseAsync(cancellationToken).ConfigureAwait(false);
        var ownedProcessIds = new HashSet<int>(_registry?.GetOwnedProcessTreeIds() ?? Array.Empty<int>());
        var targets = candidates.Where(target => !ownedProcessIds.Contains(target.Pid)).ToArray();
        if (targets.Length == 0)
        {
            return true;
        }

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = TryGetProcess(target.Pid);
            if (process is null)
            {
                continue;
            }

            try
            {
                if (!process.HasExited && process.MainWindowHandle != IntPtr.Zero)
                {
                    // CloseMainWindow gives Codex the opportunity to finish its
                    // normal shutdown and any user-facing save confirmation.
                    // This path intentionally never falls back to Process.Kill.
                    process.CloseMainWindow();
                }
            }
            catch (InvalidOperationException)
            {
                // It exited between discovery and close request.
            }
        }

        var deadline = DateTimeOffset.UtcNow + gracefulTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (targets.All(target => !IsProcessRunning(target.Pid)))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }

        return targets.All(target => !IsProcessRunning(target.Pid));
    }

    public void Relaunch(CodexProcessInfo process)
    {
        if (process.Kind != CodexProcessKind.DesktopApp)
            throw new InvalidOperationException("Apenas o app desktop é reabrível.");

        var appUserModelId = TryGetAppUserModelId(process.ExecutablePath);
        if (appUserModelId is null)
            throw new InvalidOperationException("Não foi possível identificar o pacote instalado do Codex.");

        // shell:AppsFolder ativa o app MSIX registrado. Não executa o binário protegido de
        // WindowsApps diretamente e não chama `codex app`, portanto não dispara instalador.
        LaunchRegisteredDesktop(appUserModelId);
    }

    internal static void LaunchRegisteredDesktop(string appUserModelId)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = true,
        };
        psi.ArgumentList.Add($"shell:AppsFolder\\{appUserModelId}");
        using var launched = Process.Start(psi);
    }

    public bool TryLaunchDesktop()
    {
        var running = FindRunningCodexProcesses().FirstOrDefault(p => p.Kind == CodexProcessKind.DesktopApp);
        if (running != null)
        {
            try
            {
                Relaunch(running);
                return true;
            }
            catch
            {
                // Fall through to standard AppUserModelId
            }
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
            };
            psi.ArgumentList.Add("shell:AppsFolder\\OpenAI.Codex_2p2nqsd0c76g0!App");
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryOpenThreadDeepLink(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return false;
        }

        try
        {
            var deepLink = $"codex://threads/{Uri.EscapeDataString(threadId)}";
            Process.Start(new ProcessStartInfo
            {
                FileName = deepLink,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static CodexProcessKind Classify(string lowerPath)
    {
        // App desktop empacotado (MSIX): ...\WindowsApps\OpenAI.Codex_<ver>_..\app\ChatGPT.exe.
        if (lowerPath.Contains("openai.codex") || lowerPath.Contains(@"\windowsapps\openai"))
            return CodexProcessKind.DesktopApp;

        // CLI standalone (npm global ou binário em AppData\Local\OpenAI\Codex\bin).
        if (lowerPath.Contains(@"\npm\")
            || lowerPath.Contains(@"\openai\codex\bin")
            || lowerPath.Contains(@"node_modules\@openai\codex"))
            return CodexProcessKind.Cli;

        return CodexProcessKind.Unknown;
    }

    /// <summary>
    /// Converte o diretório de instalação MSIX em AppUserModelID. Ex.:
    /// OpenAI.Codex_26.721.4979.0_x64__2p2nqsd0c76g0 -> OpenAI.Codex_2p2nqsd0c76g0!App.
    /// </summary>
    private static string? TryGetAppUserModelId(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;

        var packageDirectory = Directory.GetParent(executablePath)?.Parent?.Name;
        if (string.IsNullOrWhiteSpace(packageDirectory)) return null;

        var separator = packageDirectory.LastIndexOf("__", StringComparison.Ordinal);
        var firstUnderscore = packageDirectory.IndexOf('_');
        if (separator <= 0 || firstUnderscore <= 0 || separator + 2 >= packageDirectory.Length)
            return null;

        var packageName = packageDirectory[..firstUnderscore];
        var publisherId = packageDirectory[(separator + 2)..];
        return $"{packageName}_{publisherId}!App";
    }

    private static SysProcess? TryGetProcess(int pid)
    {
        try { return SysProcess.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool IsProcessRunning(int pid)
    {
        using var process = TryGetProcess(pid);
        try
        {
            return process is not null && !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string? SafeExecutablePath(SysProcess proc)
    {
        try { return proc.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null; // acesso negado (outro usuário) ou processo protegido → ignorar
        }
    }

    private static int SafeSessionId(SysProcess proc)
    {
        try { return proc.SessionId; }
        catch (InvalidOperationException) { return -1; }
    }
}
