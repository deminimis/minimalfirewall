The Applications view implements the first iteration proposed in [issue #176](https://github.com/deminimis/minimalfirewall/issues/176).

## Implementation map

- `ApplicationEntry.cs` groups normalized executable paths using case-insensitive identity. It keeps every individual rule, including disabled rules, and separates rule summaries from observations.
- `ApplicationsControl.cs` provides search, filters, executable details, scoped rule inspection, reported blocked attempts, and existing rule actions. It preserves the selected executable, focused column, and scroll position when the list updates.
- `MainViewModel.cs` reuses the data service's unaggregated rule snapshot and retains the last 500 reported blocked attempts for the session. `DataModels.cs` adds the report timestamp.
- `MainForm.cs` and its designer add navigation and reuse existing refresh, theme, icon, and background-operation services. The Rules view's delayed unload cannot clear a visible Applications snapshot.
- `ThemedTabControl.cs` draws keyboard focus for the application details tabs and the main navigation.
- `tests/ApplicationsChecks` exercises identity, filtering, scope preservation, observation semantics, and UI refresh state. The Windows workflow builds the application and runs these checks without invoking firewall mutation actions.
- `Messenger.cs` bounds confirmations to the monitor working area, scrolls long messages, uses the requested default button, and preserves the application's palette. The rule editor, status dialog, and connection notifications use content-driven layouts instead of overlapping pixel positions.
- Table widths and order use the existing settings serializer. Applications, its two detail grids, Groups, and Wildcards gain persistent column preferences. The shared restore helper disables Fill sizing for Dashboard, Rules, Live Connections, and Audit as well. Rules applies compact defaults before restoring saved widths and no longer caps manual resizing.

## Behavior and scope

Search matches the executable name or full path. Different executable paths remain separate even when their filenames or rule names match. Paths arrive normalized from the existing data service and event listener.

The explicit allow/block filters include disabled rules; each rule's enabled state remains visible. A summary describes explicit executable rules, never an effective global Allowed/Blocked state. Global rules, package identities, policies, and other firewall constraints can also affect traffic. Advanced Rules, auditing, and live monitoring remain accessible through their existing tabs.

Reported blocked attempts include pending notifications, outbound blocks despite an apparent allow, and outbound `svchost.exe` blocks seen while another alert for that executable is pending. Repeated reports for the same endpoint and filter are grouped. The list holds up to 500 reports for the current session.

Publisher names appear only when existing auto-allow rule metadata supplies them. This metadata does not establish the current file's signature status. No new signature checks or trust decisions run in this view.

Allow/Block uses the existing application-rule operation. The direction selector defaults to outbound. Before queuing an action, confirmation identifies the full executable path and explains that all profiles, protocols, ports, addresses, and services using that executable are covered. Existing rules in the selected direction, including scoped and third-party rules, are replaced. Allow can also remove Minimal Firewall general block rules in either direction. These are existing operation semantics, disclosed explicitly by the new view.

Edit opens the existing advanced rule editor for the individual selected rule. It replaces that rule only, using the existing queue. Existing firewall rule creation, persistence, and enforcement implementations are unchanged.

## Troubleshoot a blocked connection

1. Reproduce the problem with Minimal Firewall running and Lockdown Mode on. Note the time and any error code.
2. Open **Applications**, select the executable, and open **Reported blocked attempts (session)**. For Windows Update or BITS, start with `svchost.exe` and check the **Service** column. Compare the time, remote address, port, and **Filter origin**. For a pending alert, you can also right-click it on the **Dashboard** and choose **Show Blocking Rule Info**.
3. If **Filter origin** is a rule ID, look it up in PowerShell. Replace `<filter origin>` with the value from the report:

   ```powershell
   Get-NetFirewallRule -PolicyStore ActiveStore -Name '<filter origin>'
   ```

   An explicit block rule takes priority over an allow rule. If the origin is a default filter name, see Microsoft's [Filter Origin Audit Log](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/filter-origin-documentation).

If nothing shows up in Minimal Firewall, check **Event Viewer → Windows Logs → Security** for [event 5157](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-5157) near the time of the failure. Older events may only have a **Filter Run-Time ID**; you can look for it in `netsh wfp show filters` output, but the ID can change. If you're reporting a bug, include the timestamp, error code, executable, service, remote endpoint, and filter origin or runtime ID.

### Service Host downloads in Lockdown

`svchost.exe` hosts Windows services such as Delivery Optimization (`DoSvc`) and BITS. The **Service** column may identify which services were running in that process. Event 5157 doesn't tell Minimal Firewall which service SID was in the connection's token, or which app requested a download. A user-owned transfer can therefore fall through to Lockdown's default block even with a service-scoped allow rule enabled. An allow for one hosted service also doesn't cover other services.

For an outbound TCP or UDP attempt blocked by **Default Outbound**, select the attempt under **Applications → Reported blocked attempts (session)** and choose **Create destination rule…**. This is also available on older audits without a filter origin. The editor starts with the observed IP address and port. Keep those values or enter a known exact hostname such as `downloads.claude.ai` and the required port. The rule applies to any service using that `svchost.exe` path for the specified destination and ports. Minimal Firewall resolves hostnames to IP addresses, which can change or be shared. Enter exact hostnames; wildcard domains aren't supported.

## Validation

The Windows workflow runs `mise run build` to compile Release/x64, then checks the model, UI refresh state, search/filter/direction mnemonics, popup layout, and saved column preferences. It opens the actual confirmation, progress, rule-editor, and notification forms; long messages must scroll, buttons must remain visible, and sibling controls must not overlap.

Committed captures show standalone controls from that run, using an empty baseline and synthetic application data, at the default font size:

- [Before: existing Rules control, empty](screenshots/issue-176/before-rules-empty.png)
- [After: Applications, light](screenshots/issue-176/applications-light.png)
- [After: Applications, dark](screenshots/issue-176/applications-dark.png)
- [After: reported blocks, dark](screenshots/issue-176/reported-blocks-dark.png)
- [Confirmation with scrollable message](screenshots/issue-176/confirmation-light.png)
- [Notification, dark, 200% font size](screenshots/issue-176/notification-dark-font-200.png)

Use Windows with the .NET 10 SDK and Visual Studio MSBuild, which supports COM reference generation:

```powershell
msbuild tests/ApplicationsChecks/ApplicationsChecks.csproj /restore /p:Configuration=Release /p:Platform=x64 /verbosity:minimal
./tests/ApplicationsChecks/bin/x64/Release/net10.0-windows8.0/win-x64/ApplicationsChecks.exe
```

The checks produce captures using synthetic data in both themes with fonts at 100%, 125%, 150%, and 200% of their default size. Unlike enlarging control bounds alone, this exercises text wrapping and layout at a fixed viewport. They also resize the rule editor and toggle its protocol sections. GitHub Actions uploads the captures as `applications-screenshots`. Font-size checks do not replace a real Windows display-DPI check.

Run the generated test executable directly. The harness creates portable settings beside that executable, inside the disposable test output directory, to avoid using an installed application's preferences. Column tests use the production settings serializer to verify widths and order after reopening each view.

Manual acceptance checks on a disposable Windows installation:

1. Open Applications and search by executable name and path. Confirm two paths sharing a filename remain distinct.
2. Inspect multiple allow/block rules with different directions, profiles, ports, addresses, and enabled states. Confirm every scope remains visible.
3. Trigger a reported blocked connection. Confirm its timestamp and endpoint appear separately from explicit block rules. Process its dashboard notification and confirm the report remains in Applications.
4. Select an executable, scroll vertically and horizontally, and refresh. Confirm selection, focused column, and viewport persist. Switch from Rules to Applications and wait more than 30 seconds; confirm the list remains populated.
5. Use Tab, Shift+Tab, arrow keys, Ctrl+Tab, and label mnemonics to search, filter, inspect rules, choose direction, and open/cancel action confirmations. Confirm visible focus and readable selection in both themes.
6. At real Windows display scales of 100%, 125%, 150%, and 200%, resize the window and columns. Confirm paths are readable or horizontally scrollable, details remain reachable, and action controls do not clip.
7. Inspect and cancel Allow/Block confirmations. On a disposable rule fixture, apply each direction and verify the resulting individual rules in Applications and Rules. Edit one scoped rule and confirm sibling rules remain intact.
8. Restart and confirm existing rule persistence and firewall enforcement behave as before.

Linux builds stop at the project's existing `ResolveComReference` step (`MSB4803`). The Windows workflow is the compilation and UI-check gate; real display-DPI, full keyboard navigation, and firewall integration require the manual checks above.
