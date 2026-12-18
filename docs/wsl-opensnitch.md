# Filter WSL programs with OpenSnitch

Windows Firewall sees a WSL 2 virtual machine as a whole, not the programs inside it. Minimal Firewall can ask for a decision per Linux program by acting as the user interface for [OpenSnitch](https://github.com/evilsocket/opensnitch), which runs inside your default WSL distro.

Minimal Firewall does not install OpenSnitch. When something is missing, it shows the next step and can copy the command and open a WSL terminal for you. The steps below are the same ones.

## Requirements

- WSL 2. Check with `wsl --list --verbose` in PowerShell: the line marked `*` is your default distro, and `VERSION` must be `2`.
- OpenSnitch **1.5.x**. Later versions use a different protocol and are refused. Ubuntu 24.04 provides 1.5.8, the version this was tested with.

If you have no distro yet, run this in PowerShell, then open Ubuntu once to create your Linux user:

```powershell
wsl --install -d Ubuntu-24.04
```

To make another installed distro the default, run `wsl --set-default <name>`.

## Setup

1. **Enable systemd.** In the WSL terminal, `ps -p 1 -o comm=` must print `systemd`. If it does not, open `/etc/wsl.conf` with `sudo nano /etc/wsl.conf` and add:

   ```ini
   [boot]
   systemd=true
   ```

   Save your work in WSL, then run `wsl --shutdown` in PowerShell. This stops every running distro. WSL starts again the next time you use it.

2. **Install OpenSnitch and start it.** In the WSL terminal:

   ```bash
   sudo apt update && sudo apt install opensnitch python3-grpcio && sudo systemctl enable --now opensnitch
   ```

3. **Turn the filter on.** In Minimal Firewall, open Settings and tick **Filter WSL programs (OpenSnitch)**.

4. **Check that it works.** Turn Lockdown Mode on, then run `curl https://example.com` in WSL. Unless a rule already covers `curl`, Minimal Firewall asks what to do. While Lockdown Mode is off, programs without a Block rule connect without a question.

## Troubleshooting

| Symptom | What to do |
|---|---|
| "The OpenSnitch service is not running" | Run `sudo systemctl enable --now opensnitch`. If it fails, `journalctl -u opensnitch -n 50` shows why. |
| "OpenSnitch ... is not supported" | `opensnitchd -version` must print 1.5.x. Use a distro that packages it, such as Ubuntu 24.04. |
| The filter is on but nothing is ever asked | Check that Lockdown Mode is on, that `Server.Address` in `/etc/opensnitchd/default-config.json` is `unix:///tmp/osui.sock`, and that OpenSnitch's own window (`opensnitch-ui`) is not running, because it uses the same socket. |
| Filtering stopped after `wsl --shutdown` | Choose **Check again** in the message, or turn the setting off and on. |

## Remove it

Turn the setting off, then run `sudo apt remove opensnitch` in WSL. If you only want to pause OpenSnitch, run `sudo systemctl disable --now opensnitch`.
