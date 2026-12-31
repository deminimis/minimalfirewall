using Microsoft.Win32;

namespace MinimalFirewall
{
    // One OpenSnitch bridge per installed WSL 2 distro. The distros share one network but not their processes,
    // so each needs its own opensnitchd to know which program connects.
    public sealed class WslBridges(Action<string> log) : IDisposable
    {
        private volatile WslOpenSnitchBridge[] _bridges = [];

        public event Action<PendingConnectionViewModel>? ConnectionAsked;

        // Raised (on any thread) when the persistent rule list of a distro changed.
        public event Action? RulesChanged;

        // Raised with the next thing to do when a prerequisite is missing; the distro is empty when none is installed.
        public event Action<string, WslSetupStep>? Failed;

        // Raised when the bridge of a distro passed every prerequisite check.
        public event Action<string>? Connected;

        public IReadOnlyList<WslOpenSnitchBridge> All => _bridges;

        public WslOpenSnitchBridge? Find(string distro) =>
            _bridges.FirstOrDefault(b => b.Distro.Equals(distro, StringComparison.OrdinalIgnoreCase));

        public WslOpenSnitchBridge? ForPath(string windowsPath) =>
            _bridges.FirstOrDefault(b => b.ToLinuxPath(windowsPath) != null);

        public void Start(IReadOnlyCollection<string> ignoredDistros)
        {
            if (_bridges.Length > 0) return;

            var installed = InstalledDistros();
            if (installed.Count == 0)
            {
                Failed?.Invoke("", WslSetupStep.For("distro", ""));
                return;
            }
            _bridges = [.. installed
                .Where(d => !ignoredDistros.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                .Select(d => Create(d.Name, d.IsDefault))];
            foreach (var bridge in _bridges) bridge.Start();
        }

        // Starts every bridge that is not running: "wsl --shutdown" stops them all at once.
        public void Retry(IReadOnlyCollection<string> ignoredDistros)
        {
            Start(ignoredDistros);
            foreach (var bridge in _bridges) bridge.Start();
        }

        public void Remove(string distro)
        {
            var bridge = Find(distro);
            if (bridge == null) return;
            _bridges = [.. _bridges.Where(b => b != bridge)];
            bridge.Dispose();
        }

        public void Stop()
        {
            var bridges = _bridges;
            _bridges = [];
            // Each bridge can take up to two seconds to exit.
            Parallel.ForEach(bridges, bridge => bridge.Dispose());
        }

        public void Dispose() => Stop();

        private WslOpenSnitchBridge Create(string distro, bool isDefault)
        {
            var bridge = new WslOpenSnitchBridge(log, distro, isDefault);
            bridge.ConnectionAsked += pending => ConnectionAsked?.Invoke(pending);
            bridge.RulesChanged += () => RulesChanged?.Invoke();
            bridge.Failed += step => Failed?.Invoke(distro, step);
            bridge.Connected += () => Connected?.Invoke(distro);
            return bridge;
        }

        // Read from the registry because wsl.exe would be one more process with localized output.
        private static List<(string Name, bool IsDefault)> InstalledDistros()
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            if (lxss == null) return [];

            string? defaultId = lxss.GetValue("DefaultDistribution") as string;
            var distros = new List<(string, bool)>();
            foreach (string id in lxss.GetSubKeyNames())
            {
                using var key = lxss.OpenSubKey(id);
                // State 1 is installed (not being installed or removed); WSL 1 has no virtual machine to filter.
                if (key?.GetValue("DistributionName") is string name && key.GetValue("State") is 1 &&
                    key.GetValue("Version") is 2 && !IsAppliance(name))
                {
                    distros.Add((name, id.Equals(defaultId, StringComparison.OrdinalIgnoreCase)));
                }
            }
            return distros;
        }

        // Internal distros of container tools: they have no package manager or systemd to run OpenSnitch.
        private static bool IsAppliance(string distro) =>
            distro.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase) ||
            distro.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase);
    }
}
