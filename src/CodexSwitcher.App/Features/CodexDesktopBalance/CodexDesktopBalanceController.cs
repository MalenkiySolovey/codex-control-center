using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.AppServer;
using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Desktop.DebugTransport;
using Codex.RuntimeKit.Desktop.Discovery;
using Codex.RuntimeKit.Desktop.Renderer;
using Codex.RuntimeKit.Desktop.Usage;
using CodexSwitcher.App.Localization;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Settings.Models;
using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Infra.Providers.Inspection;
using Microsoft.Extensions.Hosting;

namespace CodexSwitcher.App.Features.CodexDesktopBalance;

/// <summary>Shows third-party usage for the verified API scope of an owned multi-provider Desktop session.</summary>
public sealed class CodexDesktopBalanceController(ICodexLaunchService launchService, IApiProviderStore providerStore,
    IApiKeySecretStore apiKeyStore, CodexDesktopBalanceBillingRefresh billing, ApiUsageAnalyticsReader analytics) : BackgroundService
{
    private static readonly WindowsStorePackageVerifier StoreVerifier = new();
    private static readonly CodexDesktopDiscovery Discovery = new();
    private static readonly CodexDesktopDebugTransport Transport = new();
    private static readonly WindowsCodexDesktopListenerOwnerResolver ListenerOwner = new();
    private static readonly JsonSerializerOptions RendererJson = new(JsonSerializerDefaults.Web);
    private readonly CodexDesktopBalanceBillingRefresh _billing = billing;
    private readonly CodexDesktopNativeUsagePackage _nativePackages = new(StoreVerifier);
    private readonly Dictionary<Guid, PresentationAttachment> _attachments = [];
    private string _statusText = Strings.Current.CodexDesktopBalanceStatusNoApiSessions;

    public event Action? StatusChanged;
    public string StatusText => Volatile.Read(ref _statusText);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try { await RefreshAsync(stoppingToken).ConfigureAwait(false); }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                {
                    await DetachAllAsync().ConfigureAwait(false);
                    SetStatus(Strings.Current.CodexDesktopBalanceStatusUnavailable);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(DetachAllAsync(), _billing.DrainAsync()).ConfigureAwait(false); }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (launchService is not CodexLaunchService owned) return;
        var sessions = owned.GetRunningSessions().Where(session => session.UseMultipleProviders).ToArray();
        var pending = sessions.ToDictionary(session => session.Id, session => GetScope(owned.GetManagedMultiplexer(session.Id)));
        foreach (var (session, attached) in _attachments.ToArray())
            if (!pending.TryGetValue(session, out var current) || current?.Key != attached.Scope)
                await DetachAsync(session).ConfigureAwait(false);
        _billing.Retain(pending.Values.OfType<ApiScope>().Select(binding => binding.Key.ProfileId).ToHashSet());

        if (sessions.Length == 0)
        {
            SetStatus(Strings.Current.CodexDesktopBalanceStatusNoApiSessions);
            return;
        }

        var native = 0;
        var fallback = 0;
        string? failure = null;
        foreach (var session in sessions)
        {
            var result = await PresentAsync(session, owned.GetManagedMultiplexer(session.Id), token).ConfigureAwait(false);
            if (result is null)
            {
                if (_attachments[session.Id].Attachment.IsNativeActive) native++;
                else fallback++;
            }
            else failure ??= result;
        }

        SetStatus(native + fallback == 0 ? failure ?? Strings.Current.CodexDesktopBalanceStatusNoApiRoute
            : Strings.Current.CodexDesktopBalanceStatusNativeWatching(native, fallback, sessions.Length - native - fallback));
    }

    private async Task<string?> PresentAsync(CodexLaunchSession session, CodexAppServerMultiplexer mux, CancellationToken token)
    {
        var loc = Strings.Current;
        await mux.RefreshDesktopApiUsageAsync(token).ConfigureAwait(false);
        if (GetScope(mux) is not { } scope)
        {
            await DetachAsync(session.Id).ConfigureAwait(false);
            return loc.CodexDesktopBalanceStatusNoApiRoute;
        }

        if (session.CodexHomePath is not { } codeHome) return loc.CodexDesktopBalanceStatusInvalidProfile;
        _attachments.TryGetValue(session.Id, out var current);
        var installation = current?.Attachment.Installation ?? Discovery.FindForProcess(session.ProcessId, session.StartedAt, StoreVerifier);
        if (installation is null) return loc.CodexDesktopBalanceStatusDesktopUnavailable;
        if (!CodexDesktopBalanceCompatibilityPolicy.IsSupportedVersion(installation.Version))
            return loc.CodexDesktopBalanceStatusUnsupportedVersion;
        if (!CodexDesktopDebugEndpoint.TryReadManagedProfile(
                session.DesktopUserDataDirectory ?? Path.Combine(codeHome, "user-data"), installation.ExecutablePath,
                session.ProcessId, session.StartedAt, ListenerOwner, out var endpoint) || endpoint is null)
            return loc.CodexDesktopBalanceStatusRestartProfile;
        var targets = await Transport.GetTargetsAsync(endpoint, token).ConfigureAwait(false);
        if (CodexDesktopRendererVerifier.SelectMainRenderer(targets, endpoint.Port).Target is not { } target)
            return loc.CodexDesktopBalanceStatusWaitingForRenderer;

        if (GetScope(mux)?.Key != scope.Key)
        {
            await DetachAsync(session.Id).ConfigureAwait(false);
            return loc.CodexDesktopBalanceStatusNoApiRoute;
        }

        if (current is null || current.Scope != scope.Key || !current.Attachment.Matches(endpoint, target, currentPreference: true))
        {
            await DetachAsync(session.Id).ConfigureAwait(false);
            var attached = await Transport.AttachToManagedEditorAsync(endpoint, targets, token).ConfigureAwait(false);
            if (attached.Session is not { } renderer) return loc.CodexDesktopBalanceStatusWaitingForRenderer;
            var attachment = new CodexDesktopUsageAttachment(endpoint, renderer, installation, _nativePackages, preferNative: true);
            current = new(scope.Key, attachment);
            _attachments.Add(session.Id, current);
        }

        _ = _billing.Schedule(scope.Provider, scope.CredentialRevision, token);
        var russian = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        var result = await current.Attachment.PresentManagedAsync(scope.Key, surface =>
        {
            if (GetScope(mux) is not { } fresh || fresh.Key != scope.Key) return null;
            var now = DateTimeOffset.UtcNow;
            var fingerprint = CodexDesktopBalancePresentationMapper.CreateCodeHomeFingerprint(codeHome);
            if (surface == CodexDesktopUsageSurface.Native)
            {
                if (analytics.Read(fresh.Key.ProfileId, fresh.Key.LogicalThreadId, fresh.CredentialRevision) is not { Enabled: true } snapshot ||
                    GetScope(mux)?.Key != scope.Key) return null;
                var presentation = CodexDesktopBalancePresentationMapper.Create(new ActiveTarget.Api(snapshot.Profile),
                    fingerprint, fresh.CredentialRevision, now);
                var native = CodexDesktopNativeUsagePayload.FromPresentation(presentation, russian);
                var report = ApiUsageAnalyticsPresentation.Create(snapshot, now, russian,
                    fresh.Key.IsPinnedDraft, globalDefault: true);
                native ??= new CodexDesktopNativeUsagePayload(report.Title, report.Title, new(report.Status, null), new(report.Scope, null), []);
                return JsonSerializer.SerializeToElement(new
                {
                    native.Compact,
                    native.Title,
                    native.Primary,
                    native.Secondary,
                    native.Rows,
                    Analytics = report,
                }, RendererJson);
            }
            var fallbackPresentation = CodexDesktopBalancePresentationMapper.Create(new ActiveTarget.Api(fresh.Provider),
                fingerprint, fresh.CredentialRevision, now);
            var fallback = CodexDesktopBalanceRendererPayload.FromPresentation(fallbackPresentation, russian);
            return fallback is null ? null : JsonSerializer.SerializeToElement(fallback);
        }, token).ConfigureAwait(false);
        if (GetScope(mux)?.Key != scope.Key)
        {
            await DetachAsync(session.Id).ConfigureAwait(false);
            return loc.CodexDesktopBalanceStatusRouteChanged;
        }
        return Describe(result);
    }

    private ApiScope? GetScope(CodexAppServerMultiplexer mux)
    {
        if (mux.ReadDesktopApiUsageBinding() is not { } binding ||
            providerStore.GetById(binding.Scope.ProfileId) is not { Status: ApiProviderProfileStatus.Active, MultiplexerEnabled: true } provider)
            return null;

        var owner = provider.EndpointId ?? provider.Id;
        var current = apiKeyStore.GetApiKeyRevision(owner);
        if (owner != binding.CredentialReference || string.IsNullOrWhiteSpace(current) ||
            CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(current)) != binding.CredentialRevision ||
            mux.ReadDesktopApiUsageBinding() != binding)
            return null;
        return new(binding.Scope, provider, current);
    }

    private static string? Describe(CodexDesktopUsageResult result) => result switch
    {
        CodexDesktopUsageResult.Presented => null,
        CodexDesktopUsageResult.NoApiRoute => Strings.Current.CodexDesktopBalanceStatusNoApiRoute,
        CodexDesktopUsageResult.AmbiguousAnchors => Strings.Current.CodexDesktopBalanceStatusAmbiguousAnchors,
        CodexDesktopUsageResult.InstallFailed => Strings.Current.CodexDesktopBalanceStatusInstallFailed,
        CodexDesktopUsageResult.NoPresentation => Strings.Current.CodexDesktopBalanceStatusNoPresentation,
        CodexDesktopUsageResult.PlacementFailed => Strings.Current.CodexDesktopBalanceStatusPlacementFailed,
        CodexDesktopUsageResult.NativeAmbiguous => Strings.Current.CodexDesktopBalanceStatusNativeAmbiguous,
        CodexDesktopUsageResult.AssetRejected => Strings.Current.CodexDesktopBalanceStatusAssetRejected,
        CodexDesktopUsageResult.NativeUnsupported => Strings.Current.CodexDesktopBalanceStatusNativeUnsupported,
        CodexDesktopUsageResult.DesktopUnavailable => Strings.Current.CodexDesktopBalanceStatusDesktopUnavailable,
        CodexDesktopUsageResult.AnchorUnverified => Strings.Current.CodexDesktopBalanceStatusAnchorUnverified,
        _ => Strings.Current.CodexDesktopBalanceStatusUnavailable,
    };

    private Task DetachAllAsync() => Task.WhenAll(_attachments.Keys.ToArray().Select(DetachAsync));
    private Task DetachAsync(Guid id) =>
        _attachments.Remove(id, out var attachment) ? attachment.Attachment.DisposeAsync().AsTask() : Task.CompletedTask;

    private void SetStatus(string value)
    {
        if (string.Equals(Interlocked.Exchange(ref _statusText, value), value, StringComparison.Ordinal)) return;
        try { StatusChanged?.Invoke(); }
        catch { }
    }

    private sealed record ApiScope(CodexDesktopUsageScope Key, ApiProviderProfile Provider, string CredentialRevision);
    private sealed record PresentationAttachment(CodexDesktopUsageScope Scope, CodexDesktopUsageAttachment Attachment);
}
