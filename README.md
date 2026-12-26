<h1>
  Minimal Firewall
  <a href="https://github.com/deminimis/minimalfirewall">
    <img src="https://github.com/deminimis/minimalfirewall/blob/main/assets/logo1.png" alt="Logo" width="100" height="100">
  </a>
</h1>


Minimal Firewall enhances the built-in Windows Firewall to block all unknown network connections by default, giving you complete control. It prompts you for action when an application tries to connect, allowing you to mitigate malware, stop unwanted telemetry, and prevent data leaks. With Minimal Firewall, no application "phones home" without your explicit permission.

Unlike most other Firewall programs, Minimal Firewall acts as a frontend, avoiding enlarging your computer's attack surface by playing around with lower levels of the WFP. Minimal Firewall also has an audit feature to examine new rules added to Windows Firewall. When you use a WFP app, it acts as a filter on top of Windows Firewall. The problem is that Microsoft sets varying levels of importance to its firewall rules (e.g. those changed in group  policy editor or related to Windows Defender may have higher importance). So if the filter and Windows Firewall rules conflict, it's not clear which one supercedes the other. Minimal Firewall avoids this by working directly with Windows Firewall without having to shut off this key part of your Windows security. 

### 💾 Download the latest version [here](https://github.com/deminimis/minimalfirewall/releases)
<br>
or install with <b>Winget</b> (<i>may be a version behind while waiting to be approved</i>: <pre><code>winget install Deminimis.MinimalFirewall</code></pre>
</br>

#### Prerequisites
Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) that matches your build: x64 for the standard download, or Arm64 for a native ARM64 build. The runtime is also available via Winget: `winget install Microsoft.DotNet.DesktopRuntime.10`.

## User Guide

The program is designed to be intuitive. For a concise user guide, see the [wiki](https://github.com/deminimis/minimalfirewall/wiki/Minimal-Firewall-User-Guide).

If Windows Update stalls or an app can't connect in Lockdown Mode, check **Applications → Reported blocked attempts (session)** even if you saw no popup. See [Troubleshoot a blocked connection](docs/applications-view.md#troubleshoot-a-blocked-connection) to find the Windows rule or filter that blocked it.

## Core Features

- **Lockdown Mode:** The heart of Minimal Firewall. When enabled, it configures the Windows Firewall to block all outbound connections that don't have an explicit "Allow" rule. 
    
- **Real-Time Connection Alerts:** Get instant notifications when a blocked program attempts network access. Choose between interactive pop-ups for immediate action or silent, in-app alerts on the dashboard to review later.
    
- **Simple & Advanced Rule Creation:**
    
    - **Program Rules:** Allow or block applications with a single click.
        
    - **Advanced Rules:** Create detailed rules based on protocol (TCP/UDP/ICMP), local/remote ports, IP addresses, services, and network profiles (Domain, Private, Public).

- **Firewall Auditing & History Log:** The Audit tab serves as an active ledger of all firewall changes on your system. 
    - **Active Interception:** Minimal Firewall tracks exactly how new rules are handled with a dedicated "Intervention" column. 
    - **Smart OS Handling:** Windows "Allow" rules are automatically disabled to prevent unauthorized bypasses, while explicit OS "Block" rules are safely retained (this behavior is customizable in settings).
    - **Visual Ledger:** Rules are intuitively color-coded based on the action taken: Gray for auto-handled Microsoft rules, Green for allowed connections, and Red for blocked rules.
    - **Batch Management:** Select multiple entries to allow, disable, or delete rules in bulk.
    
- **Live Traffic Monitoring:** The "Live Connections" tab displays all active TCP connections on your system in real-time with optimized polling, showing which process is connected to which remote address.
    
- **File-Path Wildcard Rules:** Easily manage applications that update frequently, such as web browsers, by creating rules that apply to executables within a specific folder. These wildcards apply only to executable file paths, not to domain names. Updates to the wildcard list are reflected immediately.

- **Domain Name Filtering:** Block or allow specific, fully qualified hostnames, such as example.com or api.example.com. Since Windows Firewall only understands IP addresses, Minimal Firewall resolves each hostname to its current IP addresses and creates the corresponding Windows Firewall rules. A lightweight, configurable background timer checks for DNS changes and updates the underlying IP rules when necessary. Domain wildcards such as *.example.com are not currently supported; each hostname must be added separately.

- **Rule Import & Export**: Save your entire rule configuration (including advanced and wildcard rules) to a single JSON file. This is perfect for backups or migrating your setup to a new computer. Paths are made portable using environment variables (%LOCALAPPDATA%, etc.) for easy sharing. You can choose to either add imported rules to your existing set or completely replace them.

- **Trust Publishers/Digital Certificates**: Automatically allow applications signed with a trusted digital certificate. You can also manage your own list of trusted publishers to automatically allow any software they create.
    
- **Light & Dark Themes:** A clean, modern user interface that's easy on the eyes, day or night, with DPI scaling support for multi-monitor setups.
    
- **100% Local and Private:** Minimal Firewall contains no telemetry, does not connect to the internet (unless you enable auto-trust publishers/Windows to check certificates), and stores all rules and logs locally in your `%LocalAppData%` folder.
    
- **Portable:** Minimal Firewall is a single executable that requires no installation. All rules are native to Windows Firewall, so no custom drivers or services are left behind.
    



## Why Use Minimal Firewall?

Minimal Firewall offers a secure and integrated approach by managing the native Windows Firewall, eliminating the need for custom drivers or risky system modifications.

|Feature|Minimal Firewall|TinyWall|SimpleWall|Fort Firewall|
|---|---|---|---|---|
|**Size**|~2MB|~2MB|~1MB|~6MB|
|**Portability**|✅|❌|✅|✅|
|**Requires Core Isolation Off?**|No|No|No|Yes|
|**Connection Alerts**|✅|❌|✅|✅|
|**Advanced Rule Editor**|✅|❌|✅|✅|
|**Domain Name Blocking**|✅|✅|✅|❌| 
|**Firewall Change Auditing**|✅|❌|❌|❌|
|**Open Source**|✅|✅|✅|✅|
|**Avoids low-level filters**|✅|✅|❌|❌|



## Screenshots

![dashboard](https://github.com/deminimis/minimalfirewall/blob/main/assets/dashboard1.png)
![rulees](https://github.com/deminimis/minimalfirewall/blob/main/assets/rules.png)
![lighttheme](https://github.com/deminimis/minimalfirewall/blob/main/assets/lighttheme.png)
![dashboard and poup](https://github.com/deminimis/minimalfirewall/blob/main/assets/dashboard2.png)




## FAQ

1. **Do I need to keep the app running?**
    
    - You do not need to keep the app running to ensure the firewall rules are hardened. These are persistent changes until you unlock it in the app. You only need to run the app when you want to authorize a new program, change a rule, or review the historical ledger in the Audit tab. File-path wildcard rules are processed only while the app is running, including when it is minimized to the system tray. If the app is completely closed, new executables added to wildcard folders will not receive rules until Minimal Firewall is opened again. Domain-name rules do not support wildcards.
  
2. **How do I completely uninstall Minimal Firewall?**

    - Because the application is portable, you can simply delete the executable file. To remove the configuration files, delete the `MinimalFirewall` folder located in `%LocalAppData%` (you can open this folder quickly via the Settings tab). To clean up the rules it has created, you have two options on the Settings tab: "Delete all Minimal Firewall rules" (removes only app-created rules) or "Revert Windows Firewall" (resets the entire firewall configuration to factory defaults).
  
3. **Does this work with other antivirus or security software?**

   - Yes. Minimal Firewall is designed to be compatible with other security products. It does not install any kernel drivers or low-level services. It exclusively uses the official `NetFwTypeLib` COM library, which is the standard Microsoft API for managing the built-in Windows Firewall. This prevents the types of conflicts that can occur with firewalls that use their own filtering drivers.

4. **Can I filter programs running inside WSL?**

   - Windows Firewall cannot see processes inside a WSL 2 virtual machine, so allowing WSL allows every Linux program. Minimal Firewall can instead act as the user interface for [OpenSnitch](https://github.com/evilsocket/opensnitch) running in your default WSL distro. Minimal Firewall does not install OpenSnitch, but guides you through each missing step; see the [setup guide](docs/wsl-opensnitch.md).

     Then enable "Filter WSL programs (OpenSnitch)" in Settings. If a prerequisite is missing, Minimal Firewall says which one. Wildcard rules work too, with folders such as `\\wsl.localhost\Ubuntu\home\me\*`; their protocol, remote port and remote address limits are checked for each connection. While Lockdown Mode is on, each new Linux program that connects out then appears in the normal popup and dashboard list; while it is off, programs without a saved Block rule connect without a prompt; Allow and Block save an OpenSnitch rule in `/etc/opensnitchd/rules`. Nothing listens on a Windows port: the bridge talks to Minimal Firewall through `wsl.exe`. While the setting is on, the WSL VM stays running. When Minimal Firewall is closed, OpenSnitch applies its own `DefaultAction` (allow by default). Anyone with root inside the distro can stop OpenSnitch, so this is not a security boundary.

     Only the default distro is bridged. All WSL 2 distros run in one virtual machine and share its network, so OpenSnitch in the default distro also sees connections from other running distros but cannot identify their programs; with the default `InterceptUnknown: false` those connections are allowed without a prompt. Run `opensnitchd` in one distro only, because a second daemon cannot take the same NFQUEUE.

## Security by Default

By leveraging the battle-tested Windows Defender Firewall, Minimal Firewall avoids reinventing the wheel. It uses documented Microsoft APIs to ensure stability and security.

- **No Service Required:** Creates persistent Windows Firewall rules, eliminating the need for its own background service.
    
- **No Network Activity:** The application itself makes no network connections. No telemetry, no update checks, no "phoning home."
    
- **Auditing:** Allows you to see if other applications silently add or change rules in the Windows Firewall.
    

### Secure Rule Creation

- Follows Microsoft's [best practices](https://support.microsoft.com/en-us/windows/risks-of-allowing-apps-through-windows-firewall-654559af-3f54-3dcf-349f-71ccd90bcc5c) for firewall management by favoring application-based rules over risky port-based rules.
    
- Rules are program-specific, tied to an executable's path or a UWP app's Package Family Name, preventing malicious programs from impersonating an allowed app on the same port.
    

## Technical Architecture

Minimal Firewall is a **Windows Forms** application written in **C#** on the **.NET 10** platform. It serves as a user-friendly management layer for the native **Windows Firewall with Advanced Security**.

- **Core Interaction:** It uses the `NetFwTypeLib` COM Interop library to interact with the `INetFwPolicy2` interface, which is the standard API for managing Windows Firewall rules and policies.
    
- **Connection Alerting:** It listens for Event ID `5157` ("The Windows Filtering Platform has blocked a connection") in the Windows Security event log. This is a native, efficient way to detect blocked connection attempts without a custom driver.
    
- **Auditing:** It uses a `ManagementEventWatcher` (WMI) to monitor for real-time changes to the `MSFT_NetFirewallRule` class, allowing it to detect when other processes modify the firewall ruleset. It maintains a complete local cache to accurately track rule history and changes.
    
- **Live Traffic:** The live connection monitor uses the `GetExtendedTcpTable` function from `iphlpapi.dll` to retrieve a list of active TCP connections and their associated Process IDs.

- - **Domain Resolution:** For domain-based rules, the application resolves each configured hostname to its current IP addresses. A thread-safe background timer checks for DNS changes at user-defined intervals and translates the results into standard IP-based Windows Firewall rules. Only exact hostnames can be resolved; wildcard domain patterns such as *.example.com are not supported.
    
- **Performance:** The UI utilizes double buffering for smooth data grid rendering and optimized polling for live connections to minimize CPU usage.
    
- **No Drivers:** It does not use any custom kernel drivers, relying entirely on documented Windows APIs for maximum stability and security.


## Special Thanks
For dark theme, Minimal Firewall uses a modified version of [Dark-Mode-Forms](https://github.com/BlueMystical/Dark-Mode-Forms). 
    

## Contributing

Contributions are welcome! Please submit an issue, a discussion, or a pull request. Feel free to drop a question or discussion in the discussions tab. 


## Build Instructions

#### Prerequisites
* Visual Studio Community 2026
  * When installing Visual Studio, make sure you select the ".NET desktop development" workload (which includes Windows Forms).

#### Build with mise (Windows)
Install [mise](https://mise.jdx.dev/) and Visual Studio 2026 or Build Tools with the .NET desktop development workload. From the repository root, run:

```powershell
mise trust
mise install
mise run build
```

This installs the .NET 10 SDK and builds Release/x64. The task finds Visual Studio MSBuild on PATH or through `vswhere`. Full-framework MSBuild is required to generate the Windows Firewall COM reference; `dotnet build` cannot perform that step.

To publish a native Windows ARM64 build, run `mise run publish-arm64`. The single-file executable is written to `artifacts/publish-arm64/MinimalFirewall.exe` and requires the ARM64 .NET 10 Desktop Runtime.

#### Step 1: Clone this repo
* When you open up Visual Studio, click clone the repo if you haven't already.

#### Step 2: Open the .sln
* Open the `.sln`. It should now build correctly. If not, go to the next steps.

_____

#### Step 3: Install Dependencies
* Once the project is open, right-click on the "Solution 'MinimalFirewall'" in the Solution Explorer and select "Restore NuGet Packages".
  * If that doesn't work, go to Tools > NuGet Package Manager > Manage NuGet Packages for Solution.... Install the following two packages:
    * Microsoft.Extensions.Caching.Memory
    * System.Management

#### Step 4: Check the COM Reference
* In Solution Explorer, expand the MinimalFirewall project, then expand Dependencies > COM. You should see NetFwTypeLib. If it has a yellow warning icon, right-click it and select "Remove". Then, right-click on Dependencies and select Add COM Reference....In the list, find and check the box for "NetFwTypeLib". 

#### Step 5: Build
* In Configuration Manager, select x64 or ARM64 and build.




### Thanks to
@shewolf56
@Hanatarou

## License

Minimal Firewall is licensed under the GNU Affero General Public License v3 (AGPL v3). For commercial or proprietary licensing, please contact me.
