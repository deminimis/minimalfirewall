# Filter WSL programs with OpenSnitch

Windows Firewall sees the WSL 2 virtual machine as a whole, not the programs inside it. Minimal Firewall can ask for a decision per Linux program by acting as the user interface for [OpenSnitch](https://github.com/evilsocket/opensnitch), which runs inside each WSL distro you want to filter.

Minimal Firewall does not install OpenSnitch. When something is missing in a distro, it shows the next step and can copy the command and open a terminal in that distro. The steps below are the same ones. Choose **Do not filter** in that message to leave a distro out; turning the setting off and on again brings it back. Do the same after installing a new distro.

## Requirements

- WSL 2. Check with `wsl --list --verbose` in PowerShell: `VERSION` must be `2`. Every WSL 2 distro is filtered, except the internal ones of Docker Desktop and Rancher Desktop.
- OpenSnitch **1.5.x** or **1.6.x**. Other versions are refused. Tested with 1.5.8 (Ubuntu 24.04) and 1.6.9 (Debian 13).

If you have no distro yet, run this in PowerShell, then open Ubuntu once to create your Linux user:

```powershell
wsl --install -d Ubuntu-24.04
```

## Setup

Repeat steps 1 to 3 in each distro.

1. **Enable systemd.** In the WSL terminal, `ps -p 1 -o comm=` must print `systemd`. If it does not, open `/etc/wsl.conf` with `sudo nano /etc/wsl.conf` and add:

   ```ini
   [boot]
   systemd=true
   ```

   Save your work in the distro, then run `wsl --terminate <name>` in PowerShell. The distro starts again the next time you use it.

2. **Install OpenSnitch and start it.** In the WSL terminal:

   ```bash
   sudo apt update && sudo apt install opensnitch python3-grpcio iptables && sudo systemctl enable --now opensnitch
   ```

3. **Give OpenSnitch its own queue.** Minimal Firewall shows this command when it is needed, because it contains a number that depends on the distro. Only a default distro with OpenSnitch 1.5 can do without it. See [Several distros](#several-distros) for what it changes.

4. **Turn the filter on.** In Minimal Firewall, open Settings and tick **Filter WSL programs (OpenSnitch)**.

5. **Check that it works.** Turn Lockdown Mode on, then run `curl https://example.com` in each distro. Unless a rule already covers `curl`, Minimal Firewall asks what to do. While Lockdown Mode is off, programs without a Block rule connect without a question.

## Several distros

All WSL 2 distros run in one virtual machine and share its network, but not their processes. OpenSnitch can only name the programs of its own distro, so each distro runs its own OpenSnitch. The command of step 3 keeps them apart:

- `/etc/systemd/system/opensnitch.service.d/mfw.conf` starts `opensnitchd` with its own `-queue-num`. Two daemons cannot read the same queue.
- `/etc/opensnitchd/mfw/iptables` is a small wrapper that only `opensnitchd` uses. It limits the rules OpenSnitch adds to the programs of the distro (`-m cgroup --path /`) and puts them in the `security` table, where the rules of another daemon do not hide them.
- In `/etc/opensnitchd/default-config.json`, `Firewall` becomes `iptables` and `ProcMonitorMethod` becomes `proc`. The eBPF monitor of 1.6 sees the process ids of the whole virtual machine and would name the wrong program.

Each distro has its own rules: blocking `curl` in Ubuntu does not block it in Debian. The **Attributes** column of the Rules tab shows the distro.

Every filtered distro stays running while the setting is on.

## Limits

- OpenSnitch asks one question at a time per distro. While a question waits for your answer, other programs without a rule get the `DefaultAction` of `/etc/opensnitchd/default-config.json`, which is `allow`. Set it to `deny` to block them instead; they are then also blocked while Minimal Firewall is closed.
- Rules with several conditions, a description or a precedence can be deleted here, but only edited in OpenSnitch.

## Troubleshooting

| Symptom | What to do |
|---|---|
| "The OpenSnitch service is not running in ..." | Run `sudo systemctl enable --now opensnitch` in the distro named in the message. If it fails, `journalctl -u opensnitch -n 50` shows why. |
| "OpenSnitch ... must be limited to ..." comes back after the command | Paste the command in a terminal of the distro: PowerShell removes its quotes. `systemctl cat opensnitch` must show `mfw.conf`, and `/etc/opensnitchd/default-config.json` must contain neither `nftables` nor `ebpf`. The queue number depends on the distro name, so a copied or renamed distro needs the command again. |
| "OpenSnitch ... is not supported" | `opensnitchd -version` must print 1.5.x or 1.6.x. Debian and Ubuntu package them. |
| The filter is on but nothing is ever asked | Check that Lockdown Mode is on, that `Server.Address` in `/etc/opensnitchd/default-config.json` is `unix:///tmp/osui.sock`, and that OpenSnitch's own window (`opensnitch-ui`) is not running, because it uses the same socket. |
| Filtering stopped after `wsl --shutdown` | Choose **Check again** in the message, which restarts the filter of every distro, or turn the setting off and on. |

## Remove it

Turn the setting off, then run `sudo apt remove opensnitch && sudo rm -r /etc/opensnitchd/mfw /etc/systemd/system/opensnitch.service.d/mfw.conf` in each distro (leave out the `rm` part if you skipped step 3). If you only want to pause OpenSnitch, run `sudo systemctl disable --now opensnitch`.
