using System.Text;
using System.Text.Json;
using Codex.RuntimeKit.Configuration;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Routing.Contracts;
using CodexSwitcher.Infra.Common.Paths;

namespace CodexSwitcher.Infra.Codex.Routing;

public sealed class ApiProfileRoutingProjection(AppPaths paths, IFileSystem fs, IApiKeySecretStore keys) : IApiProfileRoutingProjection
{
    public (string Model, CodexModelOverrides Overrides, CodexProviderBlock Provider) Prepare(
        ApiProviderProfile profile, string fallbackModel, string catalogPath, CodexProviderBlock trustedProvider)
    {
        var files = paths.GetCodexProfileFiles(profile.Id, api: true);
        files.EnsureConfiguration(trustedProvider.ProviderId);
        CodexLegacyModelDefaults.Import(files, profile.ModelOverrides);
        if (profile.TransportOverrides is { } transport)
            CodexLegacyModelDefaults.ImportTransport(files, trustedProvider.ProviderId, transport.RequestMaxRetries,
                transport.StreamMaxRetries, transport.StreamIdleTimeoutMs, transport.WebSocketConnectTimeoutMs);

        var owner = profile.EndpointId ?? profile.Id;
        var credentialRevision = keys.GetApiKeyRevision(owner);
        if (string.IsNullOrWhiteSpace(credentialRevision))
            throw new InvalidDataException("The API credential is unavailable.");
        var provider = new CodexIsolatedProviderRoute(trustedProvider.ProviderId, trustedProvider.Name,
            trustedProvider.BaseUrl, trustedProvider.WireApi, string.Empty,
            trustedProvider.ToolPolicy?.AllowHostedWebSearch,
            trustedProvider.SupportsStandaloneWebSearch == true,
            SupportsWebSockets: trustedProvider.SupportsWebSockets,
            SupportsStandaloneWebSearch: trustedProvider.SupportsStandaloneWebSearch,
            QueryParams: trustedProvider.QueryParams, HttpHeaders: trustedProvider.HttpHeaders,
            EnvHttpHeaders: trustedProvider.EnvHttpHeaders)
        {
            CredentialCommand = new(trustedProvider.BrokerCommand, trustedProvider.BrokerArgs, trustedProvider.TimeoutMs),
        };
        var store = new CodexProfileRevisionStore(paths.ManagedProfileRevisionsDir, paths.CatalogsDir, fs);
        var snapshot = store.Prepare(files, new(fallbackModel, provider, CatalogPath: catalogPath), owner,
            CodexProfileRevisionStore.Hash(Encoding.UTF8.GetBytes(credentialRevision)),
            CodexProfileRevisionStore.Hash(JsonSerializer.SerializeToUtf8Bytes(provider)),
            CodexProfileRevisionStore.Hash("global-routing-projection"u8));
        return CodexProfileConfiguration.ReadApiRoutingProjection(store.ReadEffectiveConfiguration(snapshot), trustedProvider);
    }
}
