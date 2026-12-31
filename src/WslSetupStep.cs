namespace MinimalFirewall
{
    // What the user has to do next when WSL filtering cannot start. Commands is a single line, because sudo
    // would read the next pasted line as the password. docs/wsl-opensnitch.md describes the same steps.
    public sealed record WslSetupStep(string Problem, string Instructions, string Commands = "", bool RunInWsl = true)
    {
        // code comes from the bridge script ("ERROR <code> <detail>") or from the bridge classes themselves.
        public static WslSetupStep For(string code, string distro, string detail = "") => code switch
        {
            "distro" => new("No WSL 2 distro was found",
                "Run this command in PowerShell, then open Ubuntu once to create your Linux user.\n\n" +
                "If you already have a distro, \"wsl --list --verbose\" must show version 2 for it.",
                "wsl --install -d Ubuntu-24.04", RunInWsl: false),
            "systemd" => new($"systemd is not enabled in {distro}",
                $"1. Run this command in {distro}. It sets systemd=true under [boot] in /etc/wsl.conf.\n" +
                $"2. Save your work in {distro}, then run \"wsl --terminate {distro}\" in PowerShell.",
                """sudo sh -c 'f=/etc/wsl.conf; touch $f; sed -i "/^ *systemd *=/d" $f; grep -q "^\[boot\]" $f || printf "\n[boot]\n" >> $f; sed -i "/^\[boot\]/a systemd=true" $f'"""),
            "packages" => new($"OpenSnitch is not installed in {distro}",
                $"Run this command in {distro}. It installs OpenSnitch and what Minimal Firewall needs to talk to it.",
                "sudo apt update && sudo apt install opensnitch python3-grpcio iptables && sudo systemctl enable --now opensnitch"),
            "queue" => new($"OpenSnitch in {distro} must be limited to {distro}",
                "All WSL distros share one network. This command gives OpenSnitch its own packet queue, limits it to the " +
                $"programs of {distro}, makes it identify them through /proc, and restarts it.\n\nRun it in {distro}.",
                QueueCommand(QueueNumber(distro))),
            "service" => new($"The OpenSnitch service is not running in {distro}",
                $"Run this command in {distro}. If it fails, \"journalctl -u opensnitch -n 50\" shows why.",
                "sudo systemctl enable --now opensnitch"),
            "version" => new($"OpenSnitch {detail} in {distro} is not supported",
                "Minimal Firewall works with OpenSnitch 1.5 and 1.6, which Debian and Ubuntu provide."),
            "stopped" => new($"WSL filtering stopped in {distro}",
                "WSL was shut down or the connection to OpenSnitch was lost. Choose \"Check again\" to restart it."),
            _ => new($"WSL filtering could not start in {distro}", $"{code} {detail}".Trim()),
        };

        // Two daemons cannot read the same queue, and OpenSnitch also takes the next number. Derived from the name,
        // so that a copy of a distro (wsl --export, --import) does not keep the queue of the original.
        public static int QueueNumber(string distro)
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(distro.ToLowerInvariant()));
            return 1000 + 2 * (BitConverter.ToUInt16(hash) % 30000);
        }

        // opensnitchd adds its own iptables rules, which would catch the packets of every distro. The wrapper found
        // first in its PATH limits them to the distro's cgroup. It also moves them to the security table: a packet
        // skips the rest of a chain once a queue accepted it, so rules in the mangle table of another daemon would
        // hide these.
        private static string QueueCommand(int queue) => $$"""
            sudo sh -c 'd=/etc/opensnitchd/mfw; u=/etc/systemd/system/opensnitch.service.d; mkdir -p $d $u; printf "%s\n" "#!/bin/sh" "for a; do shift; [ \"\$a\" = mangle ] && a=security; set -- \"\$@\" \"\$a\"; done" "case \"\$*\" in *NFQUEUE*) set -- \"\$@\" -m cgroup --path /;; esac" "exec /usr/sbin/\${0##*/} \"\$@\"" > $d/iptables; chmod 755 $d/iptables; ln -sf iptables $d/ip6tables; printf "%s\n" "[Service]" "Environment=PATH=$d:/usr/sbin:/usr/bin" "ExecStart=" "ExecStart=/usr/bin/opensnitchd -rules-path /etc/opensnitchd/rules -queue-num {{queue}}" > $u/mfw.conf; sed -i "s/\"Firewall\": *\"nftables\"/\"Firewall\": \"iptables\"/; s/\"ProcMonitorMethod\": *\"ebpf\"/\"ProcMonitorMethod\": \"proc\"/" /etc/opensnitchd/default-config.json; systemctl daemon-reload; systemctl enable opensnitch; systemctl restart opensnitch'
            """;
    }
}
