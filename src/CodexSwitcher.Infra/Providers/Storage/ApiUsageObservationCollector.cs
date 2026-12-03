using System.Text.Json;
using System.Threading.Channels;
using Codex.RuntimeKit.AppServer.Usage;

namespace CodexSwitcher.Infra.Providers.Storage;

/// <summary>Queues only opt-in numeric observations and keeps disk work off the native app-server receiver.</summary>
public sealed class ApiUsageObservationCollector : IAsyncDisposable, IDisposable
{
    private readonly ApiUsageAnalyticsStore _store;
    private readonly Channel<CodexApiTokenObservation> _channel = Channel.CreateBounded<CodexApiTokenObservation>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _consumer;

    public ApiUsageObservationCollector(ApiUsageAnalyticsStore store)
    {
        _store = store;
        try { _store.LoadLocalCollectionSettings(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing consent read cannot opt a profile in or prevent a managed launch.
        }
        _consumer = Task.Run(ConsumeAsync);
    }

    public void Observe(CodexApiTokenObservation observation)
    {
        if (_store.IsCollecting(observation)) _channel.Writer.TryWrite(observation);
    }

    private async Task ConsumeAsync()
    {
        await foreach (var observation in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { _store.RecordLocalUsage(observation); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // Local coverage remains incomplete if a sample cannot be persisted.
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await _consumer.ConfigureAwait(false);
    }
}
