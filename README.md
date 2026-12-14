# Codex Control Center

**English** | [Русский](./README_RU.md)

> A Windows app for managing Codex connections, launching isolated Codex sessions, and viewing usage by profile. Codex Control Center is an independent project.

The repository preserves history from Codex Switchboard. The inherited `v0.3.0` tag records that lineage. Control Center retains the executable and local data-root names for compatibility. [Codex Switchboard](https://github.com/MalenkiySolovey/codex-switchboard)

![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078D6?logo=windows)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)
![UI](https://img.shields.io/badge/UI-WinUI%203%20Fluent-2E9BFF)
![Architecture](https://img.shields.io/badge/architecture-x64-blue)

---

## Overview

**Launch Profiles** starts additional Codex CLI and Desktop instances only. In a supported managed Desktop session, use **Chat** under the editor to choose an enabled ChatGPT account or API connection for an individual chat. An idle transfer preserves accessible history and the paused Goal when the destination is compatible. The launch profile sets the starting connection for new chats, not the native global sign-in.

Control Center stores credentials and optional per-account TOTP secrets locally with Windows DPAPI. Its cards display account limits and any API balance and usage data available for the selected connection.

---

## Key Features

### Profile-Bound Encrypted 2FA / TOTP Management
- **Per-Account 2FA Secrets:** Securely associate RFC 6238 TOTP secrets with individual accounts.
- **DPAPI Encryption at Rest:** Secrets are encrypted using Windows DPAPI (`CurrentUser` scope) and isolated in per-profile storage. Keys are never included in profile export bundles or application logs.
- **Inline Masked Presentation:** Codes are hidden by default (`2FA ••• ••• [Reveal]`) and automatically re-masked after 10 seconds or when the window loses focus.
- **Native Windows Verification Gate:** Optional protection requiring Windows Hello (biometrics/PIN) or native Windows account password verification before revealing codes.
- **Current-User Enforcement:** Authentication strictly validates against the current Windows user SID, preventing unauthorized accounts from unlocking codes.
- **Zero Plaintext Persistence:** Windows credentials are never stored, cached, or logged, and transient memory buffers are securely zeroed immediately after use.

### Per-chat switching, not global sign-in

The **Switch** buttons on eligible Control Center account/API cards change the global route. Automatic restart is unavailable when Control Center cannot verify primary-window ownership and idleness. The hot global switch inside Codex and the separate **Continue chat…** actions remain deferred. Native Codex sign-in and sign-out are unchanged.

### Live Rate-Limit Quota Monitoring
- **Dynamic Quota Windows:** Supports arbitrary server-reported rate-limit windows, including standard 5-hour and 7-day quota windows, as well as single-window and custom duration limits.
- **Color-Coded Status Thresholds:**
  - **Normal ($\ge 60\%$ remaining):** Green indicator representing ample quota headroom.
  - **Warning ($20\% - 59\%$ remaining):** Amber indicator warning of impending rate limits.
  - **Critical ($< 20\%$ remaining):** Red indicator signaling near-exhaustion.
- **Precision Reset Countdowns:** Displays human-readable remaining time countdowns (e.g., `2h 15m` or `3d 18h`) until window restoration.
- **Reset Credits Display:** Surfaces server-provided reset credits when available, indicating fast quota recovery opportunities.
- **Cache-First Startup:** Cached quota snapshots are rendered instantaneously upon launch and refreshed asynchronously in the background.
- **Granular Controls:** Supports individual account refresh as well as a global **Refresh All** action.

### Plan & Subscription Intelligence
- **Automatic Tier Detection:** Identifies account subscription tiers (Plus, Team, Enterprise, Free) directly from credential claims and app-server responses.
- **Best-Effort Subscription Period Detection:** Automatically surfaces subscription period information (e.g. `period until Oct 2`) from local Codex OAuth metadata without contacting private billing APIs.
- **Manual Tracking Override:** Preserves user-configured renewal or expiration tracking with complete authority over detected claims.
- **Visual Plan Badges:** Clearly displays plan type and subscription details on each account card for quick context when choosing which account to activate.

### Account Activity Telemetry (Compatible Runtimes)
- **Activity & Streak Metrics:** Displays server-reported lifetime token consumption, peak daily usage, longest turn duration, current streak, and longest streak days.
- **Daily Usage Breakdown:** Visual representation of token usage distributions over recent days.
- **Runtime Capability Detection:** Probes the installed Codex app-server for RPC method support (`account/rateLimits/read`, `account/usage/read`). If running on an older runtime lacking activity methods, Control Center displays clean diagnostic badges while keeping quota monitoring fully functional.

### Isolated Multi-Account Sandboxes
- **Zero-Write Invariant:** Background quota polling and telemetry queries never modify or lock `%USERPROFILE%\.codex\auth.json`.
- **Sandbox Isolation:** Spawns headless `codex app-server --listen stdio://` child processes within dedicated, isolated working directories (`CODEX_HOME`), completely decoupled from your primary coding environment.
- **Process Lifecycle Management.** Timeouts bound shutdown of Control Center's headless app-server processes.

### Profile-Scoped API Providers & Model Inventories
- **Custom Provider Profiles:** Add and manage OpenAI Responses-compatible API providers with credentials encrypted at rest via Windows DPAPI (`CurrentUser`).
- **Dynamic Model Discovery:** Automatically query provider `/v1/models` endpoints to discover supported models using the profile's encrypted bearer credentials.
- **Granular Model Management:** Enable or disable individual models, register custom model identifiers, and select a persistent default model for inference.
- **Per-Model Context & Reasoning Controls:** Configure per-model context window limits (up to 1,000,000 tokens), reasoning effort (`none`, `low`, `medium`, `high`, `xhigh`), and thinking parameters.
- **Content-Addressed Dynamic Catalogs:** Automatically compiles immutable, collision-resistant provider catalogs with 16-hex `SHA-256` fingerprints.
- **Dual-Layer Compatibility Engine:** Validates third-party Responses tool-calling and enforces model-specific tool exclusion policies (e.g. Modelflare Grok routing).

### Connections and chat transfers

- The checkbox on an account or API card controls availability for new managed work. An accepted run can finish on the connection that started it.
- In a managed multi-provider window, the default connection affects new drafts. The chat selector changes the connection of the current draft or offers to transfer an idle chat. Each profile has its own `config.toml`. API profiles also have a `models.json` catalog.
- Confirm an idle transfer to preserve one logical chat and its accessible history, project, name, and paused Goal. The original is archived after a compatible transfer. Provider-bound resources and opaque context checkpoints may prevent transfer. If a transfer cannot preserve the required context or state, the current chat stays on its original connection.
- Launch Profiles do not live-link a second process to the primary Codex SQLite/history store. Profiles with the legacy option are preserved but cannot be relaunched in that mode. Chat transfer inside a managed window does not copy the primary workspace, its projects, or its Desktop metadata.

### Catalog-Driven API Providers
- **HeJu API / JuAPI:** Registered OpenAI-compatible provider support with separate **Global** and **Hong Kong** routes.
- **Read-Only Model Discovery:** Both routes expose model discovery through their qualified `/v1/models` endpoints using the profile's encrypted bearer key.
- **HeJu Global key quota.** The signed catalog declares the key-quota endpoint and its USD display conversion. ProviderKit calculates the display amounts and retains the raw quota. The API key card shows finite remaining and maximum amounts or an explicit unlimited status. The account wallet stays unknown when the provider has supplied no wallet value.
- **API usage in a managed Desktop.** The indicator and report follow the active API connection. Key quota and account wallet are separate values and can be unknown. Local Codex token observations remain attached to the profile that handled the request. Provider billing has its own scope, units, and currency. OpenRouter and New API history or limits depend on the provider response and authorized access.
- **Managed Desktop shutdown.** Use **Stop** in Launch Profiles to stop a session started by Control Center. The launch record and isolated profile remain available until shutdown is confirmed.

### Safe Legacy Data Migration
- For an older `%LOCALAPPDATA%\CodexSwitcher` layout, use the data migration action in Settings. It copies supported profiles and DPAPI ciphertext to an empty destination and preserves the source. Keep a backup and use the same Windows account for DPAPI-protected data.

### Runtime Settings & Diagnostics
- **Custom Executable Override:** Target a custom `codex.exe` binary without altering system `PATH` or restarting the application.
- **Capability Inspector:** In-app diagnostics display detected executable path, runtime version, and supported RPC features.

---

## Runtime Compatibility Matrix

CLI account and quota features use App Server capability detection. Managed Desktop checks the Store build, bundled CLI, and renderer. Opening the stock Store app through its original shortcut is not yet verified as a managed session.

Reasoning levels depend on the model, provider, and native picker. Max has been exercised with synthetic profiles. Ultra is available only on eligible native combinations. Provider history and key quota coverage vary by route.

---

## Architecture Overview

Codex Control Center follows a clean layered architecture with clear separation of concerns:

```
┌────────────────────────────────────────────────────────┐
│                   CodexSwitcher.App                    │
│      (WinUI 3 / XAML / MVVM / Windows App SDK)         │
│   • Views & Dialogs (Accounts, Settings, Login, Usage) │
│   • ViewModels & Observable State                      │
│   • WinUI Dispatcher & Theme Adapters                  │
└───────────────────────────┬────────────────────────────┘
                            │ depends on
┌───────────────────────────▼────────────────────────────┐
│                  CodexSwitcher.Core                    │
│             (Domain Logic & Abstractions)              │
│   • Profile & Switch Coordinator (10-step transaction) │
│   • Usage & Polling Coordinators                       │
│   • Capability Detection & Caching                     │
│   • Domain Models, DTOs, Formatters                    │
└───────────────────────────┬────────────────────────────┘
                            │ depends on
┌───────────────────────────▼────────────────────────────┐
│                  CodexSwitcher.Infra                   │
│        (Operating System & Process Integration)        │
│   • Windows DPAPI CurrentUser Vault Storage            │
│   • RuntimeKit Adapters & Product Process Tracking    │
│   • Profile Sandboxing & Ephemeral CODEX_HOME          │
│   • Atomic File Operations & Locks                    │
└────────────────────────────────────────────────────────┘
```

- **`CodexSwitcher.App`:** WinUI 3 presentation layer utilizing Windows 11 Fluent Design, Mica backdrop, custom converters, and `CommunityToolkit.Mvvm`.
- **`CodexSwitcher.Core`:** Pure business logic and orchestration services, fully testable without UI or Windows SDK dependencies.
- **`CodexSwitcher.Infra`** connects product profiles, storage, and process tracking to the runtime APIs.

Codex.RuntimeKit owns Codex discovery, configuration, process lifecycle, app-server stdio, and Desktop usage rendering. Credential.VaultKit owns local encrypted storage, TOTP, and the Windows credential broker. ChatGpt.Accounts interprets account identity and subscription data. Llm.ProviderKit supplies provider observations. Control Center selects profiles, binds their credential revisions to launches, and formats data for its UI. Exact source commits and package versions are pinned in `eng/packages/external-kits.json`. [Codex RuntimeKit](https://github.com/MalenkiySolovey/codex-runtime-kit)

**Native Codex First.** Control Center manages connections and verified third-party model metadata. RuntimeKit provides the minimum integration needed for routing, credential and worker isolation, ownership, and version compatibility. The installed Codex owns normal preferences, the composer, pickers, attachments, context, tools, and updates. Managed launches must not create a second user settings system or modify the installed Store package. Ordinary preferences are logically shared across routes; authentication and provider configuration are not. Unverified Store builds must not inherit a managed compatibility recipe.

---

## Storage & File Layout

All configuration, credentials, and cache files reside strictly on your local computer:

| Storage Path | Purpose | Environment Variable |
| :--- | :--- | :--- |
| `%LOCALAPPDATA%\CodexSwitchboard\` | Compatibility-preserved application data root (vault, profiles, cache, logs) | `CODEXSWITCHBOARD_HOME` |
| `%LOCALAPPDATA%\CodexSwitcher\` | Legacy switcher root (read-only migration source only) | `CODEXSWITCHER_HOME` |
| `%USERPROFILE%\.codex\` | Active Codex CLI directory (`auth.json`, `config.toml`) | `CODEX_HOME` |

### Internal Data Structure
```
%LOCALAPPDATA%\CodexSwitchboard├── profiles.json          # Account metadata (emails, nicknames, display order, plan types)
├── settings.json          # Preferences and custom executable override paths
├── usage-cache.json       # Cached rate limit and activity snapshots for instant UI render
├── audit.log              # Local log of switching transactions (no credentials logged)
├── vault\                 # DPAPI CurrentUser encrypted account credentials (<guid>.bin)
├── backups\               # Encrypted rotational backups of active slot before swaps
└── work\                  # Ephemeral isolated sandbox directories for quota polling
```

---

## Security & Privacy Model

- **Local DPAPI Vault:** Credentials (`auth.json`) are encrypted at rest using the Windows Data Protection API (`DPAPI`) with `DataProtectionScope.CurrentUser`. Keys are derived from the logged-in Windows session; no master passwords are ever stored or transmitted.
- **Zero Developer Telemetry:** Codex Control Center contains **no telemetry libraries, no analytics trackers, no advertising SDKs, and no cloud server dependencies**.
- **Network Boundaries:**
  - **OAuth Additions:** The embedded WebView2 browser connects directly to OpenAI's official authentication servers (`auth.openai.com`). Session cookies are stored in a disposable sandbox folder.
  - **Quota Inquiries:** The locally spawned official `codex.exe` executable connects directly to OpenAI API endpoints to retrieve quota and telemetry data according to OpenAI's privacy policy.
  - **API connections.** Requests and applicable usage lookups go directly to the selected provider with that profile's authorization.
- **Single-Instance Enforcement:** Uses Windows App SDK `AppInstance` registration (`CodexSwitchboard.SingleInstance`) to safely redirect activation arguments to the primary instance and avoid concurrent write races.
- **Least Privilege:** Does not require administrative privileges.

---

## System Requirements

- **Operating System:** Windows x64. Current Desktop qualification uses the Windows 11 build listed in the compatibility section.
- **Codex CLI:** OpenAI Codex installed and available on `PATH` (or configured via Custom Executable Path in Settings).
- **WebView2 Evergreen Runtime:** Required only for browser-based OAuth account additions (pre-installed on Windows 11; if missing on Windows 10/Server, Control Center displays a direct Microsoft download link while manual account imports remain available).
- **.NET 10 SDK:** Required only for building from source.

---

## Install, upgrade, and roll back

The repository's Windows package is a self-contained ZIP. For a published release, verify its SHA-256 against `SHA256SUMS.txt`, extract the entire archive to a dedicated folder, and launch `CodexSwitchboard.exe` alongside its companion files. Install the supported Store Codex separately for managed Desktop. [Control Center releases](https://github.com/MalenkiySolovey/codex-control-center/releases)

Before an upgrade, stop managed sessions and use the tray's **Exit** command. Back up the application data directory and retain the prior extracted version. Launch the new version from a separate program directory. For rollback, exit the new version. If the data format changed, restore the backup to the original data directory before launching the previous executable. Give concurrently running Control Center and legacy Switchboard instances distinct `CODEXSWITCHBOARD_HOME` directories. The Storage section lists both data layouts.

### Main Codex

The original `Codex.lnk` remains the Native entry point for the installed Store app. Settings can create or update one owned `Codex (CCC).lnk` to open Managed mode with the same installed Store app, Electron user-data directory, and `%USERPROFILE%\.codex`. It does not create a Launch Profile or copy user data. Finish active work before changing modes. **Open Native** can request a normal Quit only for an owned, verified idle Managed session; otherwise it refuses. Quit Native normally before opening Managed. The original shortcut is never modified. CCC refuses to proceed when ownership is unverified; its activation gate does not serialize independent Store launches. Global connection Switch requires the main session to be closed in this build. Automatic restart into the previous mode is not yet supported.

The current Store qualification is still incomplete for the physical native Send, PNG round-trip, and real-provider acceptance gates. The local candidate must not be treated as the stable `1.0.0` release until those gates pass.

---

## Read-only CLI (preview)

The repository includes a small Windows command-line client for inspecting local Control Center state. From a source checkout, run:

```powershell
dotnet run --project src/CodexSwitcher.Cli -- list
dotnet run --project src/CodexSwitcher.Cli -- current --json
dotnet run --project src/CodexSwitcher.Cli -- status --json
dotnet run --project src/CodexSwitcher.Cli -- export
dotnet run --project src/CodexSwitcher.Cli -- fleet --json
dotnet run --project src/CodexSwitcher.Cli -- schema
dotnet run --project src/CodexSwitcher.Cli -- schema fleet
dotnet run --project src/CodexSwitcher.Cli -- completion powershell
```

`export` writes a redacted JSON snapshot to standard output; it does not create a file. Its versioned contract is [CLI export JSON Schema v1](schemas/codex-switchboard-cli-export-v1.schema.json), also available from the packaged CLI via `codex-switchboard schema`. `fleet` reports saved ChatGPT accounts' cached quota/status only; it never refreshes the cache or makes network requests. Its contract is [CLI fleet JSON Schema v1](schemas/codex-switchboard-cli-fleet-v1.schema.json), emitted by `codex-switchboard schema fleet`. Both commands omit emails, internal identifiers, and secrets. The CLI reads local profile metadata and the non-sensitive usage cache, never credential storage, and does not change routing. Shell completion scripts are available with `codex-switchboard completion powershell`, `codex-switchboard completion bash`, or `codex-switchboard completion zsh`; they are included in release archives. In PowerShell, load the current-session completion with `Invoke-Expression (codex-switchboard completion powershell | Out-String)`. The archive also includes `codex-switchboard.exe` and both schemas.

An optional read-only VS Code companion preview is in [`integrations/vscode`](integrations/vscode). It invokes the same CLI contract to show the active target or cached account fleet; it does not switch accounts or access credentials.

---

## Building from Source

### Prerequisites
- .NET SDK as pinned in `global.json`. [.NET downloads](https://dotnet.microsoft.com/download/dotnet/10.0)
- Git read access to the private Credential VaultKit repository for the pinned package bootstrap. The repository's trusted CI uses a VaultKit-only read-only deploy key.

### 1. Developer Verification (Single Command)
Run the repository quality gates for locked restore, formatting, dependency audit, Release build, tests, and packaging.
```powershell
powershell -ExecutionPolicy Bypass -File eng/quality/verify.ps1
```

### 2. Manual Clone, Locked Restore & Build
```powershell
# Clone the Control Center repository
git clone https://github.com/MalenkiySolovey/codex-control-center.git
cd codex-control-center

# Prepare the pinned catalog and package feed, then restore with locked mode
pwsh -NoProfile -File eng/catalog/sync-provider-catalog.ps1
powershell -ExecutionPolicy Bypass -File eng/packages/bootstrap-external-kits.ps1
dotnet restore CodexSwitcher.slnx --configfile artifacts/external-kits/NuGet.Config --locked-mode -p:Configuration=Release

# Build solution in Release configuration
dotnet build CodexSwitcher.slnx -c Release --no-restore

# Run the offline test suite
dotnet test CodexSwitcher.slnx -c Release --no-build --no-restore
```

### 3. Windows packaging

`scripts/build-release.ps1` builds the Windows x64 archive with the app, KeyBroker, read-only CLI, notices, and checksums. Use an explicit `-Version` for a qualification build. See the release notes for the signing status and qualified compatibility of each published package.

---

## Upstream Attribution & Acknowledgments

Codex Control Center is built upon foundations established by open-source and community projects:

- **[codex-switcher](https://github.com/unkdevv/codex-switcher)** by [unkdevv](https://github.com/unkdevv) (MIT License):
  - Provided the foundational WinUI 3 application architecture, DPAPI vault storage model, 10-step atomic switching transaction, and OAuth session concepts.
- **[codex-monitor](https://github.com/NeMoSova19)** by [NeMoSova19](https://github.com/NeMoSova19):
  - Provided foundational research into multi-account process sandboxing, stdio JSON-RPC 2.0 transport lifecycle, rate-limit quota parsing, and threshold visualization models, adapted with permission of the author.

---

## License & Legal Notice

- **License:** Distributed under the terms of the [MIT License](./LICENSE).
- **Trademarks:** "OpenAI", "ChatGPT", and "Codex" are registered trademarks of OpenAI, Inc. "Windows", "WinUI", and "Microsoft" are registered trademarks of Microsoft Corporation.
- **Disclaimer:** Codex Control Center is an independent open-source project and is not affiliated with, endorsed by, or sponsored by OpenAI or Microsoft.
