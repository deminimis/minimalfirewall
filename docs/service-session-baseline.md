# Service and session UI: baseline before extraction

This is the first slice of [issue #230](https://github.com/deminimis/minimalfirewall/issues/230). It adds an external resource capture and inventories mutation paths. It does not change the manifest, mutex, firewall policy, or application lifecycle.

## Capture protocol

Use the same Release build configuration, Windows version, machine, firewall rule set, and application settings for each comparison. Record the commit, executable version, session count, elevation, lockdown state, selected tab, refresh intervals, logging, and popup settings alongside each CSV. Do not include secrets or export firewall rules in benchmark reports.

Start the app normally, allow startup work to settle for 60 seconds, and select explicit PIDs. Use an elevated PowerShell when reading elevated, SYSTEM, or other-session processes. The capture fails if a selected process exits or counters are inaccessible; earlier samples remain available, but the run is incomplete. PID selection stays fixed: repeat discovery after a restart or session change.

```powershell
Get-Process MinimalFirewall,MinimalFirewallService,WmiPrvSE -ErrorAction SilentlyContinue |
    Select-Object Id,ProcessName,SessionId

# Replace the example PIDs with the UI, service, and WMI host PIDs discovered above.
./scripts/Measure-FirewallResources.ps1 -ProcessId 1234,5678 -DurationSeconds 300 `
    -OutputPath artifacts/performance/before-idle-tray.csv
```

Run separate captures for idle tray, visible Rules/Applications, and a reproducible burst of blocked connections. Record the burst generator, target, count, rate, popup settings, and timestamps; use the same workload before and after extraction. Repeat each scenario three times. Start new files for each run; the script refuses to overwrite an existing capture.

The current `Global\` mutex permits only one UI across sessions. Record that limitation for the baseline; do not simulate two current instances by changing the mutex. Test the prototype with one session, then two sessions including a standard user, and finally without a connected UI. Also test disconnect/reconnect, service restart, and a slow pipe client.

## Reading the CSV

Each `Sample` contains one row per distinct selected PID. `StartedUtc` identifies the process instance. Byte counters are unrounded; divide by 1,048,576 for MiB. Decimal fields use an invariant decimal point. CPU uses actual elapsed time between observations, including sampling delays; its first value is empty, not zero. The interval is approximate, and total capture time includes counter reads and file writes.

Sum `PrivateBytes` across UI and service rows within each sample to compare private committed memory. Keep WMI hosts separate: they serve other applications, so their entire cost cannot be attributed to Minimal Firewall. CPU seconds are cumulative since process startup; compare deltas between the first and last rows per PID. `CPUPercentOneCore` is 100% for one occupied logical processor and can exceed 100%; divide by the logical processor count for machine-wide utilization.

`WorkingSetBytes` includes shared resident pages. **Do not sum working sets and call the result physical RAM usage.** Use a separate shared-page-aware tool such as RAMMap for physical memory attribution. Also report system commit when assessing the whole-machine impact. The sampler's PowerShell process has its own overhead; run it consistently and do not include its PID in application totals.

The CSV measures resource counters, not queue depth or event-to-popup latency. Before accepting service extraction, add bounded queue telemetry and timestamps at event ingestion and popup display. Compare p95 latency under the same burst, and measure UAC interaction separately. Resource counters alone do not establish absence of leaks or notification loss.

## Mutation inventory

The following paths must acquire a single privileged owner before non-elevated, concurrent session UIs are enabled. Source links identify entry points, not security boundaries; process-local locks and atomic file replacement do not serialize policy decisions across processes.

| Entry point | Current mutation path | Future owner |
| --- | --- | --- |
| [`BackgroundFirewallTaskService.RegisterHandlers`](../src/BackgroundFirewallTaskService.cs) | Queued application/service/UWP/advanced/group rules, decisions, wildcard definitions, imports, audit acknowledgements, and deletion | Service for policy and shared state; validate every external command |
| [`CreateProgramRuleForm.OkButton_Click`](../src/CreateProgramRuleForm.cs) | Calls `ApplyApplicationRuleChange` directly | Service |
| [`MainForm.OnShown`](../src/MainForm.cs) | Temporary-rule cleanup, scheduled-task path repair, WFP audit changes, WSL rules, lockdown guard, rule re-enabling | Service; installation owns startup registration |
| [`MainViewModel.ToggleLockdownMode`](../src/MainViewModel.cs), [`MainForm`](../src/MainForm.cs) tray actions | Direct profile changes, audit lifecycle, temporary allow-all, and cleanup on exit | Service; UI exit must not stop machine protection |
| [`LockdownGuard.Check`](../src/LockdownGuard.cs) | Restores enabled profiles and default outbound policy outside the queue | Service |
| [`MainViewModel.RunDnsRefreshAsync`](../src/MainViewModel.cs) | Timer updates domain-rule remote addresses directly | Service, with one DNS refresh schedule |
| [`FirewallActionsService.SetupRuleTimer`](../src/FirewallActionService.cs), `TemporaryRuleManager` | Timer deletes expired rules and writes expiration state; startup restores timers | Service |
| [`FirewallEventListenerService`](../src/FirewallEventListenerService.cs) | Security subscription, direct `ApplyWildcardMatch`, queued trusted-publisher auto-allow, `auditpol.exe` on start/stop/disposal | Service; non-elevated UIs receive session-scoped notifications |
| [`SettingsControl`](../src/SettingsControl.cs), [`MainViewModel.CleanUpOrphanedRulesAsync`](../src/MainViewModel.cs) | Delete-all and orphan/duplicate cleanup bypass the queue; import dispatches queued tasks | Service; export stays a user-requested UI file operation |
| [`StartupService`](../src/UtilityServices.cs), `AdminTaskService` | HKCU cleanup, `schtasks.exe`, and audit policy helpers | Installer/service for privileged changes |
| [`AppSettings.SetField`, `Load`, `Save`](../src/AppSettings.cs) | Debounced saves, migration-on-load, explicit saves from controls; combines UI preferences and automatic policy settings | Split user preferences from service-owned machine policy |
| [`ConfigPathManager`](../src/Appdata.cs) | Storage selection and directory creation; portable files or per-user LocalAppData | Define service-owned storage and ACLs; preserve portable behavior explicitly |
| [`PublisherWhitelistService`](../src/PublisherWhitelistService.cs), [`ManagePublishersForm`](../src/ManagePublishersForm.cs), [`WildCardRuleService`](../src/WildCardRuleService.cs) | Trust and wildcard JSON writes; publisher removal bypasses the queue | Service for shared trust and policy |
| [`FirewallSnapshotService`](../src/FirewallSnapshotService.cs), [`RuleTimestampService`](../src/RuleTimestampService.cs), [`TemporaryRuleManager`](../src/TemporaryRuleManager.cs) | Snapshot, timestamps, and temporary-rule persistence | Service for authoritative machine state |
| [`UserActivityLogger`](../src/UserActivityLogger.cs), [`UwpService`](../src/UwpService.cs), [`DashboardControl`](../src/DashboardControl.cs), [`NotifierForm`](../src/NotifierForm.cs) | Logs, UWP discovery cache, and layout files also write outside `EnqueueTask` | Separate service logs/cache from per-user UI data |

Do not apply `asInvoker` or `Local\` as an isolated security fix. A guard in `EnqueueTask` misses the paths above, and non-elevated UIs cannot replace the privileged event listener. Notification reads and mutation authorization require different pipe permissions. Session routing must also cover SYSTEM processes without exposing another user's connection details.

## Verification

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests/PerformanceChecks/Run.ps1
pwsh -NoProfile -File tests/PerformanceChecks/Run.ps1
```

These checks capture a synthetic busy child and the test host, verify PID deduplication, interval CPU arithmetic, memory/handle counters, invariant CSV parsing under a French culture, and refusal to overwrite output or accept an impossible interval. A child exiting after the first CSV write verifies that incomplete captures fail and preserve earlier samples. The checks never launch Minimal Firewall or modify firewall rules. The Windows workflow runs both PowerShell editions. No representative five-minute application baseline is claimed by these checks.
