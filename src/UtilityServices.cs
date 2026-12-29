using DarkModeForms;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using NetFwTypeLib;
using System;

namespace MinimalFirewall
{
    public static partial class AdminTaskService
    {
        public static void ResetFirewall()
        {
            INetFwMgr? fwMgr = null;
            try
            {
                var fwMgrType = Type.GetTypeFromProgID("HNetCfg.FwMgr");
                if (fwMgrType != null)
                {
                    fwMgr = (INetFwMgr?)Activator.CreateInstance(fwMgrType);
                    if (fwMgr != null)
                    {
                        fwMgr.RestoreDefaults();
                        Debug.WriteLine("[AdminTask] Firewall reset to defaults using COM interface.");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AdminTask ERROR] Firewall reset failed: {ex.Message}");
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
                    if (!string.IsNullOrWhiteSpace(errors))
                    {
                        Messenger.MessageBox($"An error occurred during an administrative task:\n\n{errors}", "Admin Task Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

                    Messenger.MessageBox("An administrative task timed out and may not have completed successfully.", "Execution Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ObjectDisposedException or InvalidOperationException)
            {
                Debug.WriteLine($"[AdminTask FATAL ERROR] {ex}");
                Messenger.MessageBox($"A critical error occurred while trying to run an administrative task:\n\n{ex.Message}", "Execution Exception", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public class StartupService
    {
        private const string TaskName = "MinimalFirewall Startup";
        private const string TrayArgument = "-tray";
        private const string RegistryKeyPath = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const int FileNotFound = unchecked((int)0x80070002);
        private const int TaskCreateOrUpdate = 6;
        private const int TaskLogonInteractiveToken = 3;
        private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        public string? SetStartup(bool isEnabled)
        {
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
                dynamic scheduler = Activator.CreateInstance(schedulerType)!;
                scheduler.Connect();
                dynamic folder = scheduler.GetFolder("\\");

                if (isEnabled)
                {
                    string appPath = Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unavailable.");
                    using var identity = WindowsIdentity.GetCurrent();
                    string userSid = identity.User?.Value ?? throw new InvalidOperationException("The current Windows user is unavailable.");
                    XElement? task = ReadTask(folder);
                    if (task == null || !MatchesStartupTask(task, appPath, userSid, identity.Name))
                    {
                        string xml = CreateStartupTask(appPath, userSid);
                        folder.RegisterTask(TaskName, xml, TaskCreateOrUpdate, userSid, null, TaskLogonInteractiveToken, null);
                    }
                }
                else
                {
                    try
                    {
                        folder.DeleteTask(TaskName, 0);
                    }
                    catch (Exception ex) when (ex.HResult == FileNotFound)
                    {
                        // The task is already removed.
                    }
                }

                RemoveLegacyRunEntry();
                return null;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or
                InvalidOperationException or System.Xml.XmlException)
            {
                Debug.WriteLine($"[Startup] Could not {(isEnabled ? "enable" : "disable")} startup: {ex}");
                return ex.Message;
            }
        }

        private static XElement? ReadTask(dynamic folder)
        {
            try
            {
                string xml = folder.GetTask(TaskName).Xml;
                return XElement.Parse(xml);
            }
            catch (Exception ex) when (ex.HResult == FileNotFound)
            {
                return null;
            }
        }

        private static bool MatchesStartupTask(XElement task, string appPath, string userSid, string userName)
        {
            XNamespace ns = TaskNamespace;
            var trigger = task.Element(ns + "Triggers")?.Element(ns + "LogonTrigger");
            var principal = task.Element(ns + "Principals")?.Element(ns + "Principal");
            var action = task.Element(ns + "Actions")?.Element(ns + "Exec");
            var settings = task.Element(ns + "Settings");

            return (bool?)settings?.Element(ns + "Enabled") != false
                && (bool?)settings?.Element(ns + "DisallowStartIfOnBatteries") == false
                && (bool?)settings?.Element(ns + "StopIfGoingOnBatteries") == false
                && (string?)settings?.Element(ns + "ExecutionTimeLimit") == "PT0S"
                && (bool?)trigger?.Element(ns + "Enabled") != false
                && IsTaskUser((string?)trigger?.Element(ns + "UserId"), userSid, userName)
                && IsTaskUser((string?)principal?.Element(ns + "UserId"), userSid, userName)
                && (string?)principal?.Element(ns + "LogonType") == "InteractiveToken"
                && (string?)principal?.Element(ns + "RunLevel") == "HighestAvailable"
                && string.Equals((string?)action?.Element(ns + "Command"), appPath, StringComparison.OrdinalIgnoreCase)
                && (string?)action?.Element(ns + "Arguments") == TrayArgument;
        }

        private static bool IsTaskUser(string? taskUser, string userSid, string userName)
        {
            return string.Equals(taskUser, userSid, StringComparison.OrdinalIgnoreCase)
                || string.Equals(taskUser, userName, StringComparison.OrdinalIgnoreCase);
        }

        private static string CreateStartupTask(string appPath, string userSid)
        {
            XNamespace ns = TaskNamespace;
            return new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "UserId", userSid))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", userSid),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "DisallowStartIfOnBatteries", false),
                    new XElement(ns + "StopIfGoingOnBatteries", false),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S")),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", appPath),
                        new XElement(ns + "Arguments", TrayArgument)))).ToString();
        }

        private static void RemoveLegacyRunEntry()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: true);
                key?.DeleteValue("MinimalFirewall", throwOnMissingValue: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Debug.WriteLine($"[Startup] Failed to remove old registry entry: {ex.Message}");
            }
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
