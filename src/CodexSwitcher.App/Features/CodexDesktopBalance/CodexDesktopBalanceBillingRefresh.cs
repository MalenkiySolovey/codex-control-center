using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;

namespace CodexSwitcher.App.Features.CodexDesktopBalance;

/// <summary>Tracks the controller's bounded billing work, independently of renderer polling.</summary>
public sealed class CodexDesktopBalanceBillingRefresh(IProviderInspectionService inspectionService)
{
    private const int MaxConcurrentRefreshes = 4;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly Dictionary<Guid, Attempt> _attempts = [];
    private readonly object _gate = new();

    public Task Schedule(ApiProviderProfile profile, string credentialRevision, CancellationToken cancellationToken)
    {
        if (!profile.MultiplexerEnabled || profile.Status != ApiProviderProfileStatus.Active) return Task.CompletedTask;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_attempts.TryGetValue(profile.Id, out var attempt) &&
                (!attempt.Work.IsCompleted ||
                 (attempt.CredentialRevision == credentialRevision && IsRecent(now, attempt.StartedAt))))
            {
                return attempt.Work;
            }

            var snapshot = profile.LastBillingSnapshot;
            if ((snapshot?.AppliesTo(profile, credentialRevision) == true && IsRecent(now, snapshot.LastAttemptAt)) ||
                _attempts.Values.Count(value => !value.Work.IsCompleted) >= MaxConcurrentRefreshes)
            {
                return Task.CompletedTask;
            }

            var work = RefreshAsync(profile.Id, cancellationToken);
            _attempts[profile.Id] = new(now, credentialRevision, work);
            return work;
        }
    }

    public void Retain(IReadOnlyCollection<Guid> profileIds)
    {
        lock (_gate)
        {
            foreach (var (id, _) in _attempts.Where(member => member.Value.Work.IsCompleted && !profileIds.Contains(member.Key)).ToArray())
            {
                _attempts.Remove(id);
            }
        }
    }

    public async Task DrainAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Task work;
        lock (_gate) work = Task.WhenAll(_attempts.Values.Select(attempt => attempt.Work));
        try { await work.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(Guid profileId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try { await inspectionService.InspectForAnalyticsAsync(profileId, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (Exception)
        {
            // Inspection owns diagnostics and cache writes. Retain the last verified observation.
        }
    }

    private static bool IsRecent(DateTimeOffset now, DateTimeOffset observation)
    {
        var age = now - observation;
        return age >= TimeSpan.Zero && age < RefreshInterval;
    }

    private sealed record Attempt(DateTimeOffset StartedAt, string CredentialRevision, Task Work);
}
