using DarkModeForms;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NetFwTypeLib;
using System;

namespace MinimalFirewall
{
    public static partial class AdminTaskService
    {
        public static void ResetFirewall()
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(new ServiceRequest { Operation = ServiceOperation.ResetFirewall });
                return;
            }
            FirewallRuntime.EnsurePolicyWriter();
            INetFwMgr? fwMgr = null;
            try
            {
                var fwMgrType = Type.GetTypeFromProgID("HNetCfg.FwMgr")
                    ?? throw new InvalidOperationException("The Windows Firewall COM interface is unavailable.");
                fwMgr = (INetFwMgr?)Activator.CreateInstance(fwMgrType)
                    ?? throw new InvalidOperationException("Could not create the Windows Firewall COM interface.");
                fwMgr.RestoreDefaults();
                Debug.WriteLine("[AdminTask] Firewall reset to defaults using COM interface.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AdminTask ERROR] Firewall reset failed: {ex.Message}");
                if (FirewallRuntime.IsService) throw;
                Messenger.MessageBox($"Could not reset Windows Firewall.\n\nError: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (fwMgr != null && Marshal.IsComObject(fwMgr))
                {
                    Marshal.ReleaseComObject(fwMgr);
                }
            }
        }

        public static void SetAuditPolicy(bool enable)
        {
            FirewallRuntime.EnsurePolicyWriter();
            string[] guids =
            [
                "{0CCE9225-69AE-11D9-BED3-505054503030}",
                "{0CCE9226-69AE-11D9-BED3-505054503030}"
            ];
            foreach (var guid in guids)
            {
                string arguments = $"/set /subcategory:{guid} /failure:{(enable ? "enable" : "disable")}";
                Execute(arguments, Path.Combine(Environment.SystemDirectory, "auditpol.exe"), out _);
            }
        }

        public static bool IsAuditPolicyEnabled()
        {
            var packetDropGuid = new Guid("{0CCE9225-69AE-11D9-BED3-505054503030}");
            var connectionGuid = new Guid("{0CCE9226-69AE-11D9-BED3-505054503030}");

            return IsAuditingEnabledForSubcategory(packetDropGuid) && IsAuditingEnabledForSubcategory(connectionGuid);
        }

        public static bool IsWfpConnectionAuditPolicyEnabled()
        {
            var connectionGuid = new Guid("{0CCE9226-69AE-11D9-BED3-505054503030}");
            return IsAuditingEnabledForSubcategory(connectionGuid);
        }

        private const uint AUDIT_FAILURE = 0x00000002;

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AuditQuerySystemPolicy(
            ref Guid pSubCategoryGuids,
            uint PolicyCount,
            out IntPtr ppPolicy
        );

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AuditFree(
            IntPtr pBuffer
        );

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIT_POLICY_INFORMATION
        {
            public Guid AuditSubCategoryGuid;
            public uint AuditingInformation;
        }

        private static bool IsAuditingEnabledForSubcategory(Guid subcategoryGuid)
        {
            if (!AuditQuerySystemPolicy(ref subcategoryGuid, 1, out IntPtr pPolicy))
            {
                int error = Marshal.GetLastWin32Error();
                Debug.WriteLine($"[AdminTask ERROR] AuditQuerySystemPolicy failed for GUID {subcategoryGuid}, Win32 Error: {error}");
                return false;
            }

            try
            {
                var policyInfo = Marshal.PtrToStructure<AUDIT_POLICY_INFORMATION>(pPolicy);
                return (policyInfo.AuditingInformation & AUDIT_FAILURE) == AUDIT_FAILURE;
            }
            finally
            {
                if (pPolicy != IntPtr.Zero)
                {
                    AuditFree(pPolicy);
                }
            }
        }

        private static void Execute(string arguments, string fileName, out string? output)
        {
            Debug.WriteLine($"[AdminTask] Preparing to execute: {fileName} {arguments}");
            output = null;
            var startInfo = new ProcessStartInfo()
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            try
            {
                using var process = new Process { StartInfo = startInfo };
                var outputBuilder = new StringBuilder();
                var errorBuilder = new StringBuilder();

                using var outputWaitHandle = new AutoResetEvent(false);
                using var errorWaitHandle = new AutoResetEvent(false);
                process.OutputDataReceived += (sender, e) =>
                {
                    if (e.Data == null)
                    {
                        outputWaitHandle.Set();
                    }
                    else
                    {
                        outputBuilder.AppendLine(e.Data);
                    }
                };
                process.ErrorDataReceived += (sender, e) =>
                {
                    if (e.Data == null)
                    {
                        errorWaitHandle.Set();
                    }
                    else
                    {
                        errorBuilder.AppendLine(e.Data);
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (process.WaitForExit(5000) && outputWaitHandle.WaitOne(5000) && errorWaitHandle.WaitOne(5000))
                {
                    output = outputBuilder.ToString();
                    string errors = errorBuilder.ToString();

                    Debug.WriteLine($"[AdminTask] Exit Code: {process.ExitCode}");
                    if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(errors))
                    {
                        string message = $"An administrative task failed (exit code {process.ExitCode}):\n\n{errors}";
                        if (FirewallRuntime.IsService) throw new InvalidOperationException(message);
                        Messenger.MessageBox(message, "Admin Task Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                else
                {
                    Debug.WriteLine("[AdminTask ERROR] Process timed out or streams did not close.");
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill();
                        }
                    }
                    catch { /* Ignore errors if process already died */ }

                    if (FirewallRuntime.IsService) throw new TimeoutException("An administrative task timed out.");
                    Messenger.MessageBox("An administrative task timed out and may not have completed successfully.", "Execution Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException or InvalidOperationException)
            {
                Debug.WriteLine($"[AdminTask FATAL ERROR] {ex}");
                if (FirewallRuntime.IsService) throw;
                Messenger.MessageBox($"A critical error occurred while trying to run an administrative task:\n\n{ex.Message}", "Execution Exception", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public class StartupService
    {
        private const string RegistryKeyPath = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const string AppName = "MinimalFirewall";

        public bool IsStartupEnabled
        {
            get
            {
                var hive = FirewallRuntime.UsesService || FirewallRuntime.IsService
                    ? Microsoft.Win32.Registry.LocalMachine : Microsoft.Win32.Registry.CurrentUser;
                using var key = hive.OpenSubKey(RegistryKeyPath);
                return (key?.GetValue(AppName) is string value && !string.IsNullOrWhiteSpace(value)) ||
                    (!FirewallRuntime.UsesService && !FirewallRuntime.IsService && ServiceInstallation.HasLegacyStartupTask);
            }
        }

        public void SetStartup(bool isEnabled)
        {
            if (FirewallRuntime.UsesService)
            {
                FirewallRuntime.Client!.Execute(new ServiceRequest { Operation = ServiceOperation.SetStartup, Flag = isEnabled });
                return;
            }
            FirewallRuntime.EnsurePolicyWriter();
            if (FirewallRuntime.IsService)
            {
                ServiceInstallation.SetSessionStartup(isEnabled);
                return;
            }
            ServiceInstallation.MigratePortableStartup(() =>
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryKeyPath, true);
                string? command = isEnabled
                    ? $"\"{Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path is unavailable.")}\" -tray"
                    : null;
                if (command != null) key.SetValue(AppName, command, Microsoft.Win32.RegistryValueKind.String);
                else key.DeleteValue(AppName, false);
                if (!Equals(key.GetValue(AppName), command))
                    throw new IOException("Could not verify the per-user startup registration.");
            });
        }

        public void VerifyAndCorrectStartupTaskPath()
        {
            if (FirewallRuntime.UsesService || !FirewallRuntime.IsPolicyOwner || FirewallRuntime.IsService) return;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            string? command = key?.GetValue(AppName) as string;
            if (ServiceInstallation.HasLegacyStartupTask ||
                (command != null && command != $"\"{Environment.ProcessPath}\" -tray")) SetStartup(true);
        }
    }

    public static class ProcessHelper
    {
        internal static string WindowsPowerShellPath { get; } = Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        // Both PowerShell helpers use inbox modules. Keep autoloading out of user-writable folders.
        internal const string UseBuiltInPowerShellModules = "$env:PSModulePath = $PSHOME + '\\Modules'; ";

        internal static void ShowInExplorer(string path)
        {
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(explorer, $"/select, \"{path}\"");
        }

        public static void RunHiddenCommand(string fileName, string arguments, out string output, out string error)
        {
            string safePath = Path.IsPathRooted(fileName) ? fileName : Path.Combine(Environment.SystemDirectory, fileName);
            Debug.WriteLine($"[ProcessHelper] Executing: {safePath} {arguments}");

            var startInfo = new ProcessStartInfo
            {
                FileName = safePath,
                Arguments = arguments,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            try
            {
                using var process = Process.Start(startInfo);
                if (process != null)
                {
                    output = process.StandardOutput.ReadToEnd();
                    error = process.StandardError.ReadToEnd();
                    process.WaitForExit(5000);
                }
                else
                {
                    output = string.Empty;
                    error = "Failed to start process.";
                }
            }
            catch (Exception ex)
            {
                output = string.Empty;
                error = ex.Message;
                Debug.WriteLine($"[ProcessHelper FATAL ERROR] {ex.Message}");
            }
        }
    }
}
