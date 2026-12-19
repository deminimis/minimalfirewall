# Service and session UI

Minimal Firewall starts without elevation and permits one UI per Windows session. With the service installed, each UI reads machine policy and receives only its session's blocked connections. Mutations require an elevated administrator token, verified by the service for every command. An unelevated UI launches a temporary UAC helper for a decision; cancelling UAC leaves the pending connection available in the dashboard. The tray's Unlock action replaces the current session UI with an elevated UI.

Without a service, an unelevated UI is read-only. An elevated portable UI can own policy only while it holds the machine-wide writer mutex. A second portable session cannot also become a policy writer. Install the service for simultaneous sessions and monitoring without an open UI.

## Installation and recovery

Use Settings → Background service → Install service. The operation requests UAC, stops and drains portable background work, stages a protected runtime, migrates policy files without overwriting existing destination files, installs the LocalSystem service, verifies its pipe readiness, and registers the UI in HKLM Run. The legacy scheduled task is backed up before it is removed. Installation failure restores the previous service registration and startup entry; policy files and deployed runtime versions remain available for recovery.

An elevated terminal can perform the same operations:

```powershell
.\MinimalFirewall.exe --install-service 'C:\Path\To\Existing\Configuration'
.\MinimalFirewall.exe --uninstall-service
```

The service executable runs from a versioned directory beneath `%ProgramFiles%\MinimalFirewall\Service`. Ordinary users cannot write or replace its files. Shared policy, trust, snapshots, timestamps, and temporary-rule state live in `%ProgramData%\MinimalFirewall`; UI preferences, layouts, discovery caches, and UI logs are per-user. Existing portable policy is copied only when the shared destination file does not exist. Service operation never depends on a user's writable executable directory.

Settings → Uninstall service stops background monitoring and removes the service and its startup entry. It preserves Windows Firewall rules, shared policy data, and deployed binaries. After uninstalling, an elevated portable UI reuses the retained shared machine policy rather than reverting to an older portable trust list. Deleting retained data or resetting Windows Firewall remains a separate, explicit action.

The service uses the existing listener, actions, sentry, temporary-rule timers, and DNS refresh code. Closing or logging off a UI does not stop them. Wildcard/regexp matching belongs to the service and applies across sessions, including sessions that have never opened the UI. During lockdown, WFP auditing reports blocked attempts before an allow rule exists. A process-start monitor also handles matching executables outside lockdown; this asynchronous mechanism cannot guarantee a rule is installed before the process's first packet when the default outbound policy allows traffic. Use lockdown when that guarantee is required.

## IPC and notification ownership

The named pipe accepts authenticated local interactive clients. Clients verify the server PID against the protected LocalSystem service registration. The service derives client SID, session, and elevation from the kernel pipe and token; request payloads cannot choose their identity. The UAC helper uses identification-level impersonation so the UI cannot obtain a reusable elevated impersonation token.

Mutations use a fixed command and payload allowlist. Frames are limited to 1 MiB and JSON depth 32. Event and work queues are bounded; notification snapshots are limited to 128 entries and 512 KiB. Overflow is observable. Slow clients receive coalesced authoritative snapshots and are disconnected if writes time out. Reconnection restores current pending entries without repeated popups for entries already displayed by that UI.

Notifications use the process instance's Security event time, SID, and source session. PID reuse after that event cannot assign it to a different session. SYSTEM or unresolved events are assigned to one connected administrator session; they are not broadcast to standard users. A pending decision references a service-owned event ID, and the service checks that the caller belongs to its target session. Machine-wide allow/block decisions release matching pending entries in all affected sessions.

## Validation

Build with Visual Studio MSBuild because firewall COM references require full-framework MSBuild:

```powershell
./scripts/msbuild.ps1 tests/ServiceChecks/ServiceChecks.csproj /restore /p:Configuration=Release /p:Platform=x64 /verbosity:minimal
./tests/ServiceChecks/bin/x64/Release/net10.0-windows8.0/win-x64/ServiceChecks.exe
```

Checks exercise framed transport, real pipe identity, command authorization, task payloads, session isolation, bounded notification state, read-only guards, policy settings, and the Settings layout. They do not install a service or mutate Windows Firewall. Run the real-pipe checks outside a restricted-token sandbox; session-zero CI checks rejection of noninteractive clients instead.

After installation, an elevated terminal can run `ServiceChecks.exe --live-wildcard-probe` with every UI closed. This opt-in check temporarily adds a wildcard definition scoped to a disposable test directory, starts a harmless sleeping executable, verifies that the service creates its native Block rule, and removes the definition, rules, process, and files in `finally`. It tests the running service rather than the synthetic callbacks used by the default checks.

Before release, exercise installation, repair, rollback, uninstall, UAC cancellation, two interactive sessions, logoff/reconnect, service restart, and wildcard application while no UI is connected. Compare resource usage with the [baseline protocol](service-session-baseline.md). A short capture or synthetic transport test does not establish production memory, latency, or zero notification loss.
