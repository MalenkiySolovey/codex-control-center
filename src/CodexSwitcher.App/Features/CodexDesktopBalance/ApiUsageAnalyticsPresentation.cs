using System.Globalization;
using CodexSwitcher.Core.Providers.Models;
using CodexSwitcher.Core.Providers.Services;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.App.Features.CodexDesktopBalance;

internal sealed record ApiUsageAnalyticsReport(string Title, string Scope, string Status, string OpenLabel,
    string CloseLabel, string PeriodLabel, IReadOnlyList<ApiUsageAnalyticsSection> Summary, IReadOnlyList<ApiUsageAnalyticsPeriod> Periods);

internal sealed record ApiUsageAnalyticsPeriod(string Label, IReadOnlyList<ApiUsageAnalyticsSection> Sections);

internal sealed record ApiUsageAnalyticsSection(string Title, string? Note, IReadOnlyList<CodexDesktopNativeUsageRow> Rows,
    IReadOnlyList<ApiUsageActivityPoint>? Activity = null);

internal sealed record ApiUsageActivityPoint(string Label, string Value, decimal Percent);

internal static class ApiUsageAnalyticsPresentation
{
    internal static readonly int[] PeriodDays = [1, 7, 30];

    public static ApiUsageAnalyticsReport Create(ApiUsageAnalyticsSnapshot snapshot, DateTimeOffset now,
        bool russian, bool pinnedDraft = false, bool globalDefault = false)
    {
        string Text(string en, string ru) => russian ? ru : en;
        var culture = CultureInfo.GetCultureInfo(russian ? "ru-RU" : "en-US");
        string Number(decimal value) => value.ToString("0.############################", culture);
        string Date(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", culture);
        var unavailable = Text("Unavailable", "Недоступно");
        var unknown = Text("Unknown", "Неизвестно");
        var name = Safe(snapshot.Profile.DisplayName, 76) ?? Text("API connection", "API-подключение");
        var scope = snapshot.LogicalThreadId.HasValue ? Text("Chat connection", "Подключение чата") :
            pinnedDraft ? Text("Draft connection", "Подключение черновика") :
            globalDefault ? Text("Default connection", "Подключение по умолчанию") : Text("API profile", "Профиль API");
        var billing = snapshot.Billing;
        var observed = billing?.ObservedAt;
        var status = !snapshot.Enabled ? Text("Disabled · saved observations", "Отключено · сохранённые наблюдения") :
            snapshot.CredentialRevision is null ? Text("API key unavailable", "Ключ API недоступен") :
            billing is null ? Text("No billing observations", "Нет наблюдений по оплате и квоте") : MetricState(billing.Availability);
        var metrics = billing?.Metrics ?? [];
        if (metrics.Any(metric => metric.Value.HasValue || metric.IsUnlimited) && observed is { } at && at != default)
        {
            var stale = now - at > CodexDesktopBalancePresentationMapper.StaleAfter ||
                metrics.Any(metric => metric.Availability == ProviderMetricAvailability.Stale);
            if (stale) status += " · " + Text("Saved values are stale", "Сохранённые значения устарели");
            status += $" · {Text("Observed", "Данные на")} {Date(at)}";
        }
        if (billing is { LastAttemptAt: var attemptedAt } && attemptedAt != default)
            status += $" · {Text("Last refresh attempt", "Последняя попытка обновления")} {Date(attemptedAt)}";

        var key = metrics.Where(metric => metric.Scope == ProviderMetricScope.ApiKey && metric.Period is null)
            .Select(MetricRow).Where(row => row is not null).Cast<CodexDesktopNativeUsageRow>().Take(9).ToList();
        if (metrics.FirstOrDefault(metric => metric.Scope == ProviderMetricScope.ApiKey && metric.ExpiresAt.HasValue)?.ExpiresAt is { } expiry)
            key.Add(new(Text("Key expiry", "Срок ключа"), Date(expiry)));
        if (key.Count == 0) key.Add(new(Text("Key quota and spend", "Квота и расход ключа"), StateOrUnknown(snapshot.Billing?.UsageAvailability)));

        var wallet = metrics.Where(metric => metric.Scope == ProviderMetricScope.Account && metric.Kind == ProviderMetricKind.AvailableBalance)
            .Select(MetricRow).Where(row => row is not null).Cast<CodexDesktopNativeUsageRow>().Take(6).ToList();
        if (wallet.Count == 0) wallet.Add(new(Text("Account balance", "Баланс аккаунта"), StateOrUnknown(snapshot.Billing?.BalanceAvailability)));
        var summary = new List<ApiUsageAnalyticsSection>
        {
            new(Text("API key", "Ключ API"), Text("Current quota and totals", "Текущая квота и итоги"), key),
            new(Text("Account wallet", "Баланс аккаунта"), Text("Current balance", "Текущий баланс"), wallet),
        };
        var other = metrics.Where(metric => metric.Scope == ProviderMetricScope.Unknown ||
                metric.Scope == ProviderMetricScope.Account && metric.Kind == ProviderMetricKind.Spending)
            .Select(MetricRow).Where(row => row is not null).Cast<CodexDesktopNativeUsageRow>().Take(6).ToArray();
        if (other.Length > 0) summary.Add(new(Text("Other provider totals", "Другие итоги провайдера"), null, other));

        var periods = PeriodDays.Select(days => new ApiUsageAnalyticsPeriod(days switch
        {
            1 => Text("24 hours", "24 часа"),
            7 => Text("7 days", "7 дней"),
            _ => Text("30 days", "30 дней"),
        }, ReadPeriod(days))).ToArray();
        return new(Text("API usage", "Использование API"), $"{scope} · {name}", status,
            Text("Usage details", "Подробности использования"), Text("Hide details", "Скрыть подробности"),
            Text("Period", "Период"), summary, periods);

        IReadOnlyList<ApiUsageAnalyticsSection> ReadPeriod(int days)
        {
            var history = snapshot.AccountHistory.History;
            var sections = new List<ApiUsageAnalyticsSection>();
            var spendingWindow = days switch
            {
                1 => ProviderMetricPeriodSemantics.CalendarDay,
                7 => ProviderMetricPeriodSemantics.CalendarWeek,
                _ => ProviderMetricPeriodSemantics.CalendarMonth,
            };
            var windowRows = metrics.Where(metric => metric.Scope == ProviderMetricScope.ApiKey && metric.PeriodSemantics == spendingWindow)
                .Select(MetricRow).Where(row => row is not null).Cast<CodexDesktopNativeUsageRow>().Take(6).ToArray();
            if (windowRows.Length > 0)
                sections.Add(new(Text("Provider's calendar window", "Календарный период провайдера"),
                    Text("Reported for the API key", "Данные по ключу API"), windowRows));

            if (history is null)
            {
                var note = snapshot.AccountHistory.IsConfigured
                    ? HistoryIssue(snapshot.AccountHistory.LastIssue) ?? Text("No history observations", "Нет наблюдений по истории")
                    : Text("No authorized provider history for this connection", "История провайдера для подключения недоступна");
                sections.Add(new(Text("Provider account history", "История аккаунта у провайдера"), note, []));
            }
            else
            {
                var start = history.Period.End.AddDays(-days);
                var coverage = history.Period.Start > start || history.Availability != ProviderMetricAvailability.Live
                    ? Text("Partial", "Неполные данные") : Text("Reported", "Данные провайдера");
                if (snapshot.AccountHistory.IsStale) coverage += " · " + Text("Saved · stale", "Сохранено · устарело");
                if (HistoryIssue(snapshot.AccountHistory.LastIssue) is { } issue) coverage += " · " + issue;
                var records = history.Records.Where(record => record.OccurredAt >= start).ToArray();
                var totals = ProviderUsageAggregation.Sum(records);
                var rows = new List<CodexDesktopNativeUsageRow>();
                if (records.Length > 0 || history.Availability == ProviderMetricAvailability.Live)
                {
                    rows.Add(new(Text("Usage records", "Записи расхода"), Number(totals.UsageRecords)));
                    rows.Add(new(Text("Refund records", "Записи возврата"), Number(totals.RefundRecords)));
                    rows.AddRange(totals.Amounts.Select(amount => new CodexDesktopNativeUsageRow(
                        Text("Net reported spend", "Расход с учётом возвратов"), FormatAmount(amount.NetAmount, amount.Unit))));
                    AddTokens(rows, Text("Input tokens", "Входные токены"), totals.InputTokens);
                    AddTokens(rows, Text("Output tokens", "Выходные токены"), totals.OutputTokens);
                    foreach (var group in records.GroupBy(record => record.ModelId, StringComparer.Ordinal).OrderByDescending(group => group.Count()).Take(6))
                        rows.Add(new(Text("Model", "Модель") + " · " + (Safe(group.Key, 110) ?? unknown), DescribeTotals(ProviderUsageAggregation.Sum(group))));
                    foreach (var group in records.GroupBy(record => record.ProviderKeyId).OrderByDescending(group => group.Count()).Take(6))
                        rows.Add(new(Text("Provider key", "Ключ у провайдера") + " · " + (group.Key?.ToString(culture) ?? unknown),
                            DescribeTotals(ProviderUsageAggregation.Sum(group))));
                }

                var since = history.Period.Start > start ? history.Period.Start : start;
                sections.Add(new(Text("Provider account history", "История аккаунта у провайдера"),
                    $"{coverage} · {Date(since)} – {Date(history.Period.End)} · {history.Source}", rows,
                    Activity(records.GroupBy(record => record.OccurredAt.UtcDateTime.Date)
                        .Select(group => (group.Key, (decimal)group.Count(record => !record.IsRefund))))));
            }

            var local = snapshot.LocalUsage.Where(record => record.ObservedAt >= now.AddDays(-days)).ToArray();
            var localRows = new List<CodexDesktopNativeUsageRow>();
            if (local.Length > 0)
            {
                AddTokens(localRows, Text("Input tokens", "Входные токены"), local.Sum(record => (decimal)record.Measured.Input));
                AddTokens(localRows, Text("Output tokens", "Выходные токены"), local.Sum(record => (decimal)record.Measured.Output));
                AddTokens(localRows, Text("Cached input tokens", "Входные токены из кеша"), local.Sum(record => (decimal)record.Measured.CachedInput));
                AddTokens(localRows, Text("Cache-write tokens", "Токены записи в кеш"), local.All(record => record.Measured.CacheWriteInput.HasValue)
                    ? local.Sum(record => (decimal)record.Measured.CacheWriteInput!.Value) : null);
                AddTokens(localRows, Text("Reasoning output tokens", "Выходные токены рассуждения"), local.Sum(record => (decimal)record.Measured.ReasoningOutput));
                localRows.Add(new(Text("Model", "Модель"), Text("Unreported by Codex", "Codex не передал модель")));
            }
            else
            {
                localRows.Add(new(Text("Tokens", "Токены"), Text("No observations for this period", "Нет наблюдений за этот период")));
            }

            var localNote = snapshot.Collection is { } collection
                ? (collection.Enabled ? Text("Collecting", "Сбор включён") : Text("Collection off", "Сбор выключен")) +
                    $" · {Text("Partial coverage since", "Неполное покрытие с")} {Date(collection.StartedAt)}"
                : Text("Local collection is off", "Локальный сбор выключен");
            sections.Add(new(Text("Locally observed Codex tokens", "Токены по наблюдениям Codex"), localNote, localRows,
                Activity(local.GroupBy(record => record.ObservedAt.UtcDateTime.Date)
                    .Select(group => (group.Key, group.Sum(record => (decimal)record.Measured.Total))))));
            return sections;
        }

        IReadOnlyList<ApiUsageActivityPoint> Activity(IEnumerable<(DateTime Day, decimal Value)> series)
        {
            var values = series.OrderBy(point => point.Day).TakeLast(31).ToArray();
            var maximum = values.Length == 0 ? 1m : Math.Max(1m, values.Max(point => point.Value));
            return values.Select(point => new ApiUsageActivityPoint(point.Day.ToString("MMM d", culture), Number(point.Value),
                point.Value / maximum * 100m)).ToArray();
        }

        string DescribeTotals(ProviderUsageTotals total) => total.Amounts.Count == 0
            ? Number(total.UsageRecords) + " " + Text("records", "зап.")
            : string.Join(" · ", total.Amounts.Select(amount => FormatAmount(amount.NetAmount, amount.Unit)));

        void AddTokens(List<CodexDesktopNativeUsageRow> rows, string label, decimal? value) =>
            rows.Add(new(label, value.HasValue ? Number(value.Value) : unknown));

        CodexDesktopNativeUsageRow? MetricRow(ProviderMetric metric)
        {
            if (!metric.Value.HasValue && !metric.IsUnlimited) return null;
            var label = metric.Kind switch
            {
                ProviderMetricKind.AvailableBalance => Text("Available balance", "Доступный баланс"),
                ProviderMetricKind.QuotaLimit => Text("Key limit", "Лимит ключа"),
                ProviderMetricKind.QuotaRemaining => Text("Key remaining", "Остаток ключа"),
                ProviderMetricKind.Spending => Text("Reported spend", "Расход по данным провайдера"),
                ProviderMetricKind.ProviderSpecificUsage when metric.Scope == ProviderMetricScope.ApiKey => Text("Quota used", "Использовано квоты"),
                ProviderMetricKind.RequestCount => Text("Requests", "Запросы"),
                ProviderMetricKind.TokenCount => Text("Tokens", "Токены"),
                _ => Text("Provider usage", "Использование по данным провайдера"),
            };
            if (metric.Scope == ProviderMetricScope.Unknown) label += " · " + Text("unknown scope", "неизвестная область");
            var value = metric.IsUnlimited ? Text("Unlimited", "Без лимита") : FormatAmount(metric.Value!.Value, metric.Unit);
            if (metric.Display is { IsValid: true } display)
                value += $" ({display.Symbol}{Number(display.Value)} {Text("provider display", "вид у провайдера")})";
            if (metric.Availability is ProviderMetricAvailability.Cached or ProviderMetricAvailability.Stale)
                value += " · " + Text("Saved", "Сохранено");
            return new(label, value);
        }

        string FormatAmount(decimal value, ProviderMetricUnit unit) => Safe(Number(value) + " " + unit.Code, 170) ?? Number(value);

        string StateOrUnknown(ProviderMetricAvailability? state) => state is null ? unknown : MetricState(state.Value);
        string MetricState(ProviderMetricAvailability state) => state switch
        {
            ProviderMetricAvailability.Live => Text("Reported by provider", "Данные провайдера"),
            ProviderMetricAvailability.Partial => Text("Partial", "Неполные данные"),
            ProviderMetricAvailability.Stale or ProviderMetricAvailability.Cached => Text("Saved", "Сохранено"),
            ProviderMetricAvailability.Unsupported => Text("Unsupported", "Не поддерживается"),
            ProviderMetricAvailability.Unauthorized => Text("Authorization unavailable", "Авторизация недоступна"),
            ProviderMetricAvailability.InvalidResponse => Text("Invalid provider response", "Некорректный ответ провайдера"),
            ProviderMetricAvailability.Unavailable => unavailable,
            _ => unknown,
        };

        string? HistoryIssue(ProviderUsageHistoryIssue issue) => issue switch
        {
            ProviderUsageHistoryIssue.None => null,
            ProviderUsageHistoryIssue.Unsupported => Text("Not supported", "Не поддерживается"),
            ProviderUsageHistoryIssue.Unauthorized => Text("Authorization unavailable", "Авторизация недоступна"),
            ProviderUsageHistoryIssue.Throttled => Text("Refresh throttled", "Провайдер ограничил частоту обновления"),
            ProviderUsageHistoryIssue.InvalidResponse => Text("Invalid provider response", "Некорректный ответ провайдера"),
            ProviderUsageHistoryIssue.Unavailable => unavailable,
            _ => Text("Incomplete provider history", "Неполная история провайдера"),
        };
    }

    private static string? Safe(string? value, int maximum) =>
        string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl) ||
        value.TrimStart().StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
        value.TrimStart().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? null : value.Trim();
}
