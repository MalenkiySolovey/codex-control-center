using System.Globalization;
using System.Text.Json;
using CodexSwitcher.App.Dialogs.Shared;
using CodexSwitcher.App.Features.CodexDesktopBalance;
using CodexSwitcher.App.Localization;
using CodexSwitcher.Infra.Providers.Inspection;
using CodexSwitcher.Infra.Providers.Storage;
using Llm.ProviderKit.Inspection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CodexSwitcher.App.Dialogs.Providers;

/// <summary>Control Center's API activity view and the explicit authorization and retention controls.</summary>
public sealed class ApiUsageAnalyticsDialog(IDialogHost host, ApiUsageAnalyticsReader reader, ApiUsageAnalyticsStore store,
    ApiUsageHistoryService history, CodexDesktopBalanceBillingRefresh billing)
{
    public async Task ShowAsync(Guid profileId)
    {
        var russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        string Text(string en, string ru) => russian ? ru : en;
        ApiUsageAnalyticsSnapshot? initial;
        try { initial = reader.Read(profileId); }
        catch (Exception exception) when (CanReport(exception))
        {
            var failure = new ContentDialog
            {
                Title = Strings.Current.ApiUsageLabel,
                Content = Text("API usage is temporarily unavailable", "Статистика API временно недоступна"),
                CloseButtonText = Text("Close", "Закрыть"),
                XamlRoot = host.XamlRoot,
            };
            await failure.ShowAsync();
            return;
        }
        if (initial is null) return;
        var report = ApiUsageAnalyticsPresentation.Create(initial, DateTimeOffset.UtcNow, russian);
        using var lifetime = new CancellationTokenSource();
        var status = Line(string.Empty);
        var content = new StackPanel { Spacing = 10, MaxWidth = 540 };
        var period = new ComboBox { Header = report.PeriodLabel, SelectedIndex = 1 };
        foreach (var choice in report.Periods) period.Items.Add(choice.Label);
        period.SelectedIndex = 1;
        var body = new StackPanel { Spacing = 14 };
        var local = new ToggleSwitch
        {
            Header = Text("Collect Codex token usage for this API profile", "Собирать токены Codex для этого профиля API"),
            IsOn = initial.Collection?.Enabled == true,
        };
        var erase = new Button { Content = Text("Clear local usage", "Удалить локальную статистику") };
        var confirmErase = new Button { Content = Text("Clear", "Удалить") };
        var cancelErase = new Button { Content = Text("Cancel", "Отмена") };
        var eraseConfirmation = new StackPanel
        {
            Spacing = 8,
            Visibility = Visibility.Collapsed,
            Children =
            {
                Line(Text("Clear local usage for this profile? Chats and provider history will not be changed.",
                    "Удалить локальную статистику этого профиля? Чаты и история провайдера не изменятся.")),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { confirmErase, cancelErase } },
            },
        };
        var disconnect = new Button { Content = Text("Disconnect account history", "Отключить историю аккаунта") };
        var origin = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var user = new TextBox { Header = Text("New API user ID", "ID пользователя New API") };
        var credential = new PasswordBox { Header = Text("User access token", "Пользовательский токен доступа") };
        var authorize = new Button { Content = Text("Authorize provider logs", "Разрешить чтение истории") };
        var historyOptions = new StackPanel { Spacing = 8, Children = { origin, user, credential, authorize } };
        var connect = new Expander
        {
            Header = Text("New API account history", "История аккаунта New API"),
            Content = historyOptions,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        content.Children.Add(status);
        content.Children.Add(period);
        content.Children.Add(body);
        content.Children.Add(connect);
        content.Children.Add(disconnect);
        content.Children.Add(local);
        content.Children.Add(erase);
        content.Children.Add(eraseConfirmation);
        var root = host.XamlRoot;
        var scroller = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
        };
        void FitBody() => scroller.MaxHeight = Math.Max(48, Math.Min(560, root.Size.Height - 160));
        FitBody();
        void OnRootChanged(XamlRoot _, XamlRootChangedEventArgs __) => FitBody();
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = report.Title,
            Content = scroller,
            PrimaryButtonText = Text("Refresh", "Обновить"),
            CloseButtonText = Text("Close", "Закрыть"),
        };
        var busy = false;
        var refreshAvailable = initial.Enabled;
        var providerOrigin = string.Empty;
        Render(initial);

        period.SelectionChanged += (_, _) => ReadAndRender();
        local.Toggled += (_, _) => Change(() => store.SetLocalCollection(profileId, local.IsOn));
        erase.Click += (_, _) =>
        {
            eraseConfirmation.Visibility = Visibility.Visible;
            confirmErase.Focus(FocusState.Programmatic);
        };
        cancelErase.Click += (_, _) => DismissErase();
        confirmErase.Click += (_, _) =>
        {
            Change(() => store.ClearLocalHistory(profileId));
            DismissErase();
        };
        disconnect.Click += (_, _) => Change(() => history.Clear(profileId, disconnect: true));
        authorize.Click += (_, _) => Change(() =>
        {
            var token = credential.Password.Trim();
            credential.Password = string.Empty;
            if (!long.TryParse(user.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) ||
                !history.ConfigureNewApiAccount(profileId, providerOrigin, userId, token))
            {
                status.Text = Text("Enter the user ID and a token for the displayed origin.", "Введите ID и токен пользователя для указанного адреса.");
                return;
            }
            user.Text = string.Empty;
            connect.IsExpanded = false;
            ReadAndRender();
        }, refreshView: false);
        dialog.Opened += async (_, _) => await RefreshAsync();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await RefreshAsync();
        };

        async Task RefreshAsync()
        {
            if (busy || lifetime.IsCancellationRequested) return;
            busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            status.Text = Text("Refreshing API usage…", "Обновляется статистика API…");
            try
            {
                if (reader.Read(profileId) is not { } current) { ShowUnavailable(); return; }
                if (!current.Enabled) { Render(current); return; }
                var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var days = ApiUsageAnalyticsPresentation.PeriodDays[Math.Max(0, period.SelectedIndex)];
                var quota = current.CredentialRevision is { } revision
                    ? billing.Schedule(current.Profile, revision, lifetime.Token) : Task.CompletedTask;
                await Task.WhenAll(quota, history.RefreshAsync(profileId, new ProviderUsagePeriod(now.AddDays(-days), now), lifetime.Token));
                if (!lifetime.IsCancellationRequested) ReadAndRender();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception exception) when (CanReport(exception)) { ShowUnavailable(); }
            finally
            {
                busy = false;
                if (!lifetime.IsCancellationRequested) dialog.IsPrimaryButtonEnabled = refreshAvailable;
            }
        }

        root.Changed += OnRootChanged;
        try { await dialog.ShowAsync(); }
        finally
        {
            root.Changed -= OnRootChanged;
            credential.Password = string.Empty;
            await lifetime.CancelAsync();
        }

        void DismissErase()
        {
            eraseConfirmation.Visibility = Visibility.Collapsed;
            erase.Focus(FocusState.Programmatic);
        }

        void Change(Action change, bool refreshView = true)
        {
            try
            {
                change();
                if (refreshView) ReadAndRender();
            }
            catch (Exception exception) when (CanReport(exception)) { ShowUnavailable(); }
        }

        void ReadAndRender()
        {
            try
            {
                if (reader.Read(profileId) is { } snapshot) Render(snapshot);
                else ShowUnavailable();
            }
            catch (Exception exception) when (CanReport(exception)) { ShowUnavailable(); }
        }

        void ShowUnavailable() => status.Text = Text("API usage is temporarily unavailable", "Статистика API временно недоступна");

        void Render(ApiUsageAnalyticsSnapshot snapshot)
        {
            var presentation = ApiUsageAnalyticsPresentation.Create(snapshot, DateTimeOffset.UtcNow, russian);
            status.Text = $"{presentation.Scope}\n{presentation.Status}";
            refreshAvailable = snapshot.Enabled;
            dialog.IsPrimaryButtonEnabled = refreshAvailable && !busy;
            var hasOrigin = ApiUsageHistoryService.TryGetHttpsOrigin(snapshot.Profile.BaseUrl, out providerOrigin);
            origin.Text = Text($"Read this account's logs from {providerOrigin}", $"Читать историю аккаунта с {providerOrigin}");
            connect.Visibility = hasOrigin && snapshot.Enabled && !snapshot.AccountHistory.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
            disconnect.Visibility = snapshot.AccountHistory.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
            body.Children.Clear();
            var selected = presentation.Periods[Math.Max(0, period.SelectedIndex)];
            foreach (var section in presentation.Summary.Concat(selected.Sections))
            {
                var title = Line(section.Title);
                title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                var rows = new StackPanel { Spacing = 5, Children = { title } };
                if (section.Note is { } note) rows.Children.Add(Line(note));
                foreach (var row in section.Rows) rows.Children.Add(Line($"{row.Label} · {row.Value}"));
                if (section.Activity is { } activity)
                {
                    foreach (var point in activity)
                    {
                        rows.Children.Add(Line($"{point.Label} · {point.Value}"));
                        rows.Children.Add(new ProgressBar { IsHitTestVisible = false, Maximum = 100, Value = (double)point.Percent });
                    }
                }
                body.Children.Add(rows);
            }
        }
    }

    private static bool CanReport(Exception exception) => exception is IOException or UnauthorizedAccessException or JsonException or
        InvalidOperationException or System.Security.Cryptography.CryptographicException;

    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
