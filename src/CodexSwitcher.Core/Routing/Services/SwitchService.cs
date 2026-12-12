using Credential.VaultKit;
using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Accounts.Formatting;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Dispatcher;
using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Common.Environment;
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
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Models;
using CodexSwitcher.Core.Common.Errors;

namespace CodexSwitcher.Core.Routing.Services;

/// <summary>Opções de execução de um switch (derivadas de <see cref="AppSettings"/>).</summary>
public sealed record SwitchExecutionOptions(
    CloseReopenMode CloseReopenMode,
    TimeSpan GracefulCloseTimeout,
    int BackupsToKeep,
    bool EnsureFileStore = true,
    bool ReopenDesktopAfterSwitch = true,
    IProgress<string>? Progress = null)
{
    public bool PrimaryRestartConfirmed { get; init; }

    /// <summary>Explicit CCC card consent to quit and reopen a verified idle Managed main window.</summary>
    public bool ManagedRestartConfirmed { get; init; }

    public static SwitchExecutionOptions From(AppSettings s) => new(
        s.CloseReopenMode,
        TimeSpan.FromSeconds(s.GracefulCloseTimeoutSeconds),
        s.ActiveSlotBackupsToKeep);
}

/// <summary>
/// Orquestra a troca de conta como transação reversível: (confirmar) → fechar apps → write-back →
/// backup → gravar novo slot (atômico) → metadados → reabrir. Em falha da troca, restaura o slot
/// pelo backup e reabre na conta original. Ver BUSINESS_RULES.md §4 e pontos 2, 3, 6, 10, 24, 25.
/// A confirmação (§4.2) é responsabilidade da UI e deve ocorrer ANTES de chamar <see cref="SwitchAsync"/>.
/// </summary>
public sealed class SwitchService
{
    private readonly IVaultService _vault;
    private readonly AccountRegistry _registry;
    private readonly IFileSystem _fs;
    private readonly IProcessManager _processes;
    private readonly ICodexConfigStore _config;
    private readonly IClock _clock;
    private readonly IAuditLog _audit;
    private readonly CodexPaths _paths;
    private readonly string _backupsDir;
    private readonly IProfileOperationCoordinator _coordinator;

    public IProfileOperationCoordinator Coordinator => _coordinator;

    public SwitchService(
        IVaultService vault,
        AccountRegistry registry,
        IFileSystem fs,
        IProcessManager processes,
        ICodexConfigStore config,
        IClock clock,
        IAuditLog audit,
        CodexPaths paths,
        string backupsDir,
        IProfileOperationCoordinator? coordinator = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _backupsDir = backupsDir ?? throw new ArgumentNullException(nameof(backupsDir));
        _coordinator = coordinator ?? _vault.Coordinator;
    }

    /// <summary>Monta o plano de switch para o popup de confirmação (§4.2). Não altera nada.</summary>
    public SwitchPlan BuildPlan(ProfileMetadata? from, ProfileMetadata to, CloseReopenMode mode)
    {
        var running = mode == CloseReopenMode.DoNothing
            ? []
            : PrimaryCodexProcessSelector.Capture(_processes);

        var toClose = running.Where(p => p.IsClosable).ToList();
        var toReopen = running.Where(p => p.IsReopenable).ToList();
        var hasCli = running.Any(p => p.Kind == CodexProcessKind.Cli);
        return new SwitchPlan(from, to, toClose, toReopen, hasCli);
    }

    /// <summary>Executes the switch using the registry's current account snapshot.</summary>
    public Task<SwitchResult> SwitchAsync(
        Guid targetProfileId,
        SwitchExecutionOptions options,
        CancellationToken cancellationToken = default) =>
        SwitchWithRoutingAsync(targetProfileId, options, null, cancellationToken);

    internal async Task<SwitchResult> SwitchWithRoutingAsync(
        Guid targetProfileId,
        SwitchExecutionOptions options,
        Action? prepareRouting,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        var allProfiles = _registry.Snapshot().ToList();
        var to = allProfiles.FirstOrDefault(p => p.Id == targetProfileId);
        if (to is null)
            return Fail(ErrorCategory.Unknown, "Perfil de destino não encontrado.");

        var from = allProfiles.FirstOrDefault(p => p.IsActive && p.Id != targetProfileId);

        if (to.IsActive)
        {
            _audit.Record("switch", "noop", $"{to.DisplayName} já está ativa");
            return new SwitchResult(SwitchOutcome.Success, $"{to.DisplayName} já é a conta ativa.");
        }

        var lockHandle = from is not null
            ? await _coordinator.LockTwoAsync(from.Id, to.Id, cancellationToken).ConfigureAwait(false)
            : await _coordinator.LockAsync(to.Id, cancellationToken).ConfigureAwait(false);

        try
        {
            // (2) Fail-fast: decifrar o destino ANTES de fechar qualquer app. Se não decifrar, nada é tocado.
            byte[] targetBytes;
            try
            {
                targetBytes = _vault.LoadBlob(to.Id);
            }
            catch (SecretDecryptionException)
            {
                _registry.UpdateUnderLock(to.Id, profile =>
                {
                    profile.HealthStatus = HealthStatus.Unknown;
                    profile.LastError = ErrorInfo.Create(ErrorCategory.DecryptionFailed,
                        "Perfil não pôde ser decifrado neste usuário/máquina.", _clock.UtcNow);
                });
                _audit.Record("switch", "failed", "destino não decifrável");
                return Fail(ErrorCategory.DecryptionFailed,
                    "Não foi possível ler a credencial do perfil de destino. Nada foi alterado.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var closeApps = options.CloseReopenMode == CloseReopenMode.Automatic;
            IReadOnlyList<CodexProcessInfo> captured = [];
            IReadOnlyList<CodexProcessInfo> closed = [];

            if (closeApps)
            {
                try { captured = PrimaryCodexProcessSelector.Capture(_processes); }
                catch (InvalidOperationException exception) { return Fail(ErrorCategory.ProcessRemnant, exception.Message); }
                var close = await PrimaryCodexProcessSelector.CloseForSwitchAsync(_processes, captured, options, cancellationToken)
                    .ConfigureAwait(false);
                closed = close.Closed;

                if (close.Refusal is { } reason)
                {
                    _audit.Record("switch", "aborted", reason);
                    return new SwitchResult(SwitchOutcome.AbortedProcessRemnant,
                        reason, ErrorInfo.Create(ErrorCategory.ProcessRemnant, reason, _clock.UtcNow),
                        closed);
                }

                captured = closed;
            }

            // An enclosing route transaction restores its own snapshot before reopening Desktop.
            var reopenOnFailure = prepareRouting is null || options.ReopenDesktopAfterSwitch;
            try { prepareRouting?.Invoke(); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new SwitchResult(SwitchOutcome.Failed, "Could not prepare ChatGPT routing.",
                    ErrorInfo.Create(Categorize(exception), "Could not prepare ChatGPT routing.", _clock.UtcNow), closed);
            }

            // Ler o slot ativo atual (pós-encerramento) — base do write-back, do backup e do rollback.
            byte[]? originalActiveBytes = _fs.FileExists(_paths.ActiveAuthPath)
                ? _fs.ReadAllBytes(_paths.ActiveAuthPath)
                : null;

            var now = _clock.UtcNow;
            var backupPath = originalActiveBytes is not null
                ? Path.Combine(_backupsDir, $"auth-{now.UtcDateTime:yyyyMMddTHHmmssfffZ}.bin")
                : null;
            string? sourceCredentialFingerprint = null;
            DateTimeOffset? sourceLastRefreshedAt = null;
            var sourceCredentialWrittenBack = false;

            try
            {
                // (5) Write-back do slot ativo atual no perfil de origem (preserva refresh/rotação: pontos 2, 3).
                if (from is not null && originalActiveBytes is not null)
                {
                    sourceCredentialFingerprint = _vault.SaveBlob(from.Id, originalActiveBytes);
                    var info = AuthJsonReader.TryRead(originalActiveBytes);
                    if (info?.LastRefresh is { } lr)
                        sourceLastRefreshedAt = lr;
                    sourceCredentialWrittenBack = true;
                    _audit.Record("write-back", "ok", from.DisplayName);
                }

                // (6) Backup cifrado do slot ativo antes de sobrescrever.
                if (originalActiveBytes is not null && backupPath is not null)
                {
                    _vault.SaveEncryptedFile(backupPath, originalActiveBytes);
                    RotateBackups(options.BackupsToKeep);
                }

                // (7) Gravar o novo slot com escrita atômica (temp + move).
                _fs.WriteAllBytesAtomic(_paths.ActiveAuthPath, targetBytes);

                // (8) Garantir cli_auth_credentials_store = "file" (idempotente).
                if (options.EnsureFileStore)
                {
                    try { _config.EnsureFileStore(_paths.ConfigTomlPath); }
                    catch (IOException) { /* não fatal para a troca da credencial */ }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecretDecryptionException)
            {
                // (rollback) Restaurar o slot ativo e reabrir na conta original.
                return Rollback(from, to, originalActiveBytes, captured, reopenOnFailure, sourceCredentialFingerprint,
                    sourceLastRefreshedAt, sourceCredentialWrittenBack, ex);
            }

            // (9) Metadados: destino vira ativo; origem deixa de ser.
            try
            {
                var metadataUpdates = new Dictionary<Guid, Action<ProfileMetadata>>
                {
                    [to.Id] = profile =>
                    {
                        profile.LastSwitchedAt = now;
                        profile.IsActive = true;
                        profile.HealthStatus = profile.HealthStatus == HealthStatus.Unknown ? HealthStatus.Valid : profile.HealthStatus;
                        profile.LastError = null;
                        profile.BlobFingerprint = Fingerprint.Compute(targetBytes);
                    },
                };
                if (from is not null)
                {
                    metadataUpdates[from.Id] = profile =>
                    {
                        profile.IsActive = false;
                        if (sourceCredentialWrittenBack)
                        {
                            profile.BlobFingerprint = sourceCredentialFingerprint;
                            if (sourceLastRefreshedAt is { } refreshedAt)
                                profile.LastRefreshedAt = refreshedAt;
                            profile.HealthStatus = HealthStatus.Valid;
                        }
                    };
                }

                _registry.UpdateManyUnderLock(metadataUpdates);
            }
            catch (Exception ex)
            {
                return Rollback(from, to, originalActiveBytes, captured, reopenOnFailure, sourceCredentialFingerprint,
                    sourceLastRefreshedAt, sourceCredentialWrittenBack, ex);
            }

            // (10) Reabrir SOMENTE após o slot estar persistido (ponto 25). CLIs não reabrem (ponto 20).
            var reopenFailures = new List<CodexProcessInfo>();
            if (closeApps && options.ReopenDesktopAfterSwitch)
                ReopenDesktop(captured, out reopenFailures);

            if (reopenFailures.Count > 0)
            {
                _audit.Record("switch", "ok-reopen-warn", $"{from?.DisplayName ?? "-"} -> {to.DisplayName}");
                return new SwitchResult(SwitchOutcome.SuccessWithReopenWarning,
                    $"Conta trocada para {to.DisplayName}, mas alguns apps não puderam ser reabertos automaticamente.",
                    null, closed, reopenFailures);
            }

            _audit.Record("switch", "ok", $"{from?.DisplayName ?? "-"} -> {to.DisplayName}");
            return new SwitchResult(SwitchOutcome.Success, $"Conta trocada para {to.DisplayName}.", null, closed);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private SwitchResult Rollback(
        ProfileMetadata? from,
        ProfileMetadata to,
        byte[]? originalActiveBytes,
        IReadOnlyList<CodexProcessInfo> captured,
        bool reopen,
        string? sourceCredentialFingerprint,
        DateTimeOffset? sourceLastRefreshedAt,
        bool sourceCredentialWrittenBack,
        Exception cause)
    {
        try
        {
            if (originalActiveBytes is not null)
                _fs.WriteAllBytesAtomic(_paths.ActiveAuthPath, originalActiveBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Falha catastrófica ao restaurar: a credencial original ainda está no backup e no cofre.
            _audit.Record("switch", "rollback-restore-failed", ex.GetType().Name);
        }

        // Metadados permanecem: origem segue ativa, destino inativo. Registry owns this commit.
        try
        {
            var metadataUpdates = new Dictionary<Guid, Action<ProfileMetadata>>
            {
                [to.Id] = profile => profile.IsActive = false,
            };
            if (from is not null)
            {
                metadataUpdates[from.Id] = profile =>
                {
                    profile.IsActive = true;
                    if (sourceCredentialWrittenBack)
                    {
                        profile.BlobFingerprint = sourceCredentialFingerprint;
                        if (sourceLastRefreshedAt is { } refreshedAt)
                            profile.LastRefreshedAt = refreshedAt;
                        profile.HealthStatus = HealthStatus.Valid;
                    }
                };
            }
            _registry.UpdateManyUnderLock(metadataUpdates);
        }
        catch (Exception ex)
        {
            _audit.Record("switch", "rollback-metadata-failed", ex.GetType().Name);
        }

        var reopenFailures = new List<CodexProcessInfo>();
        if (reopen) ReopenDesktop(captured, out reopenFailures);

        _audit.Record("switch", "rolled-back", cause.GetType().Name);
        return new SwitchResult(SwitchOutcome.RolledBack,
            "A troca falhou. A conta original foi restaurada e os apps reabertos. Nenhuma credencial foi perdida.",
            ErrorInfo.Create(Categorize(cause), "Falha ao gravar o novo slot ativo.", _clock.UtcNow),
            ClosedProcesses: captured,
            ReopenFailures: reopenFailures.Count > 0 ? reopenFailures : null);
    }

    private void ReopenDesktop(IReadOnlyList<CodexProcessInfo> captured, out List<CodexProcessInfo> failures)
    {
        failures = [];
        // O app desktop tem vários processos (estilo Electron) com o mesmo executável — reabrir só
        // UMA vez por executável (ponto 27: reabertura é efeito colateral controlado).
        var distinct = captured
            .Where(p => p.IsReopenable)
            .GroupBy(p => p.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First());

        foreach (var p in distinct)
        {
            try { _processes.Relaunch(p); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failures.Add(p);
            }
        }
    }

    private void RotateBackups(int keep)
    {
        if (keep <= 0) return;
        var backups = _fs.EnumerateFiles(_backupsDir, "auth-*.bin")
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .Skip(keep)
            .ToList();
        foreach (var old in backups)
        {
            try { _fs.Delete(old); }
            catch (IOException) { /* rotação é best-effort */ }
        }
    }

    private static ErrorCategory Categorize(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ErrorCategory.PermissionDenied,
        SecretDecryptionException => ErrorCategory.DecryptionFailed,
        _ => ErrorCategory.Unknown,
    };

    private SwitchResult Fail(ErrorCategory category, string message) =>
        new(SwitchOutcome.Failed, message, ErrorInfo.Create(category, message, _clock.UtcNow));
}
