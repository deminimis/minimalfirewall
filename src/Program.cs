using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace MinimalFirewall;

internal static class Program
{
    internal static bool IsLegacyInstanceRunning
    {
        get
        {
            try
            {
                using var legacy = MutexAcl.OpenExisting(@"Global\6326C497-403B-F991-2F6A-A5FBA67C364C", MutexRights.Synchronize);
                return true;
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
        }
    }
    private const string SessionMutexName = @"Local\6326C497-403B-F991-2F6A-A5FBA67C364C";
    private static Mutex? _writer;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Contains("--service"))
            {
                using var identity = WindowsIdentity.GetCurrent();
                using var process = Process.GetCurrentProcess();
                if (!identity.IsSystem || process.SessionId != 0)
                    throw new UnauthorizedAccessException("The service must be started by Windows as LocalSystem in session zero.");
                FirewallRuntime.Initialize(service: true);
                ServiceBase.Run(new FirewallService());
                return 0;
            }
            if (args.Length == 3 && args[0] == "--elevated-command")
            {
                ServiceElevation.RunHelperAsync(args[1], int.Parse(args[2], CultureInfo.InvariantCulture)).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Length >= 1 && args[0] == "--install-service")
            {
                string legacy = args.Length > 1 ? args[1] : ConfigPathManager.GetLegacyConfigDirectory();
                ConfigPathManager.MigrateUserPreferences(legacy);
                ServiceInstallation.Install(legacy);
                return 0;
            }
            if (args.Length == 1 && args[0] == "--uninstall-service")
            {
                ServiceInstallation.Uninstall();
                return 0;
            }
            using var mutex = CreateMutex(SessionMutexName, interactive: true);
            if (IsLegacyInstanceRunning)
                throw new InvalidOperationException("Close the older Minimal Firewall instance before starting this version.");
            bool acquired;
            try { acquired = mutex.WaitOne(args.Contains("--replace-ui") ? TimeSpan.FromSeconds(15) : TimeSpan.Zero); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                MessageBox.Show("Minimal Firewall is already running in this session.", "Application Already Running", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            try
            {
                bool ownsPolicy = false;
                if (!ServiceInstallation.IsInstalled && FirewallRuntime.IsElevated)
                {
                    _writer = CreateMutex(FirewallRuntime.WriterMutexName, interactive: false);
                    try { ownsPolicy = _writer.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsPolicy = true; }
                    if (!ownsPolicy) { _writer.Dispose(); _writer = null; }
                }
                FirewallRuntime.Initialize(service: false, portableOwner: ownsPolicy);
                Application.ThreadException += (_, e) => HandleException(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (_, e) => HandleException(e.ExceptionObject as Exception);
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetDefaultFont(new Font("Roboto Mono", 9F, FontStyle.Regular, GraphicsUnit.Point));
                CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
                CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
                using var form = new MainForm(args.Contains("-tray", StringComparer.OrdinalIgnoreCase));
                Application.Run(form);
                return 0;
            }
            finally
            {
                ReleasePolicyOwnership();
                FirewallRuntime.Client?.Dispose();
                mutex.ReleaseMutex();
            }
        }
        catch (Exception ex)
        {
            if (args.Any(a => a is "--install-service" or "--uninstall-service" or "--elevated-command")) Console.Error.WriteLine(ex);
            else if (!args.Contains("--service")) HandleException(ex);
            return 1;
        }
    }

    private static Mutex CreateMutex(string name, bool interactive)
    {
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
        if (interactive)
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
        try { return MutexAcl.Create(false, name, out _, security); }
        catch (UnauthorizedAccessException) when (interactive)
        {
            return MutexAcl.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify);
        }
    }

    internal static void ReleasePolicyOwnership()
    {
        FirewallRuntime.RelinquishPolicyOwnership();
        if (_writer == null) return;
        _writer.ReleaseMutex();
        _writer.Dispose();
        _writer = null;
    }

    internal static void Relaunch(bool elevated, bool tray)
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, tray ? "--replace-ui -tray" : "--replace-ui")
        {
            UseShellExecute = true,
            Verb = elevated ? "runas" : "open"
        });
    }

    private static void HandleException(Exception? ex) => MessageBox.Show(
        $"An unexpected error occurred: {ex?.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
}
