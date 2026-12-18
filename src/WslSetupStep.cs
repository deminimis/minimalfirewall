namespace MinimalFirewall
{
    // What the user has to do next when WSL filtering cannot start. Commands is a single line, because sudo
    // would read the next pasted line as the password. docs/wsl-opensnitch.md describes the same steps.
    public sealed record WslSetupStep(string Problem, string Instructions, string Commands = "", bool RunInWsl = true)
    {
        // code comes from the bridge script ("ERROR <code> <detail>") or from WslOpenSnitchBridge itself.
        public static WslSetupStep For(string code, string detail = "") => code switch
        {
            "distro" => new("No usable WSL 2 distro was found",
                "Run this command in PowerShell, then open Ubuntu once to create your Linux user.\n\n" +
                "If you already have a distro, check with \"wsl --list --verbose\" that the default one (*) uses version 2 and has python3.",
                "wsl --install -d Ubuntu-24.04", RunInWsl: false),
            "systemd" => new("systemd is not enabled in WSL",
                "1. Run this command in WSL. It sets systemd=true under [boot] in /etc/wsl.conf.\n" +
                "2. Save your work in WSL, then run \"wsl --shutdown\" in PowerShell. This stops every running distro.",
                """sudo sh -c 'f=/etc/wsl.conf; touch $f; sed -i "/^ *systemd *=/d" $f; grep -q "^\[boot\]" $f || printf "\n[boot]\n" >> $f; sed -i "/^\[boot\]/a systemd=true" $f'"""),
            "packages" => new("OpenSnitch is not installed in WSL",
                "Run this command in WSL. It installs OpenSnitch and starts its service.",
                "sudo apt update && sudo apt install opensnitch python3-grpcio && sudo systemctl enable --now opensnitch"),
            "service" => new("The OpenSnitch service is not running",
                "Run this command in WSL. If it fails, \"journalctl -u opensnitch -n 50\" shows why.",
                "sudo systemctl enable --now opensnitch"),
            "version" => new($"OpenSnitch {detail} is not supported",
                "Only OpenSnitch 1.5.x works. Ubuntu 24.04 provides it. Use a default distro that has this version."),
            "stopped" => new("The WSL connection stopped",
                "WSL was shut down or restarted. Choose \"Check again\" to reconnect."),
            _ => new("WSL filtering could not start", detail),
        };
    }
}
