using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace MinimalFirewall;

internal static class ServiceInstallation
{
    internal const string ServiceName = "MinimalFirewallService";
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "MinimalFirewall";
    private const string LegacyTask = "MinimalFirewall Startup";
    private const int TaskNotFound = unchecked((int)0x80070002);
    private static readonly string BinaryRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MinimalFirewall", "Service");
    private static readonly string DataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MinimalFirewall");
    private static readonly string[] PolicyFiles = ["settings.json", "wildcard_rules.json", "foreign_rules_baseline.json", "known_state.json", "temporary_rules.json", "trusted_publishers.json", "rule_timestamps.json"];

    internal static bool IsInstalled
    {
        get { using var key = OpenServiceKey(); return key != null; }
    }

    internal static bool IsRunning => GetServiceProcessId() != 0;

    internal static string InstalledExecutablePath
    {
        get
        {
            using var key = OpenServiceKey() ?? throw new InvalidOperationException("Minimal Firewall Service is not installed.");
            if (!string.Equals(key.GetValue("ObjectName") as string, "LocalSystem", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Minimal Firewall Service must run as LocalSystem.");
            string command = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            if (!command.StartsWith('"') || !command.EndsWith("\" --service", StringComparison.Ordinal))
                throw new InvalidOperationException("Minimal Firewall Service has an unexpected command line.");
            string path = Path.GetFullPath(command[1..^11]);
            if (!path.StartsWith(BinaryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(path), "MinimalFirewall.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The service executable must be inside the protected installation directory.");
            RejectReparsePoints(path);
            if (!File.Exists(path)) throw new InvalidOperationException("The installed service executable is missing.");
            VerifyProtection(new FileInfo(path).GetAccessControl(), path);
            for (string? directory = Path.GetDirectoryName(path); directory != null &&
                (directory.Equals(Path.GetDirectoryName(BinaryRoot), StringComparison.OrdinalIgnoreCase) ||
                 directory.StartsWith(BinaryRoot, StringComparison.OrdinalIgnoreCase)); directory = Path.GetDirectoryName(directory))
                VerifyProtection(new DirectoryInfo(directory).GetAccessControl(), directory);
            return path;
        }
    }

    internal static int GetServiceProcessId()
    {
        if (!IsInstalled) return 0;
        try { _ = InstalledExecutablePath; }
        catch (InvalidOperationException) { return 0; }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
        catch (ArgumentException) { return 0; }
        using var manager = OpenSCManager(null, null, 1);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenService(manager, ServiceName, 4);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 1060 or 1072) return 0;
            throw new Win32Exception(error);
        }
        if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return status.State == 4 && status.ProcessId <= int.MaxValue ? (int)status.ProcessId : 0;
    }

    internal static void Install(string legacyConfigDirectory)
    {
        RequireAdministrator();
        if (Program.IsLegacyInstanceRunning)
            throw new InvalidOperationException("Close the older Minimal Firewall instance before installing the service.");
        string executable = StageRuntime();
        EnsureProtectedDirectory(DataRoot);
        MigratePolicy(legacyConfigDirectory);
        BackupLegacyTask();

        bool existed = IsInstalled;
        string? oldExecutable = existed ? InstalledExecutablePath : null;
        bool wasRunning = existed && IsRunning;
        using var oldServiceKey = OpenServiceKey();
        string oldStart = oldServiceKey?.GetValue("Start") is int start ? start switch
        {
            2 when oldServiceKey.GetValue("DelayedAutostart") is int delayed && delayed != 0 => "delayed-auto",
            2 => "auto",
            3 => "demand",
            4 => "disabled",
            _ => throw new InvalidOperationException("The service has an unsupported start mode.")
        } : "auto";
        using var run = Registry.LocalMachine.CreateSubKey(RunKey, true);
        string? oldStartup = run.GetValue(RunValue) as string;
        try
        {
            if (existed) StopService();
            RunTool("sc.exe", existed ? "config" : "create", ServiceName,
                "binPath=", $"\"{executable}\" --service", "start=", "auto", "obj=", "LocalSystem",
                "DisplayName=", "Minimal Firewall Service");
            using (var controller = new ServiceController(ServiceName))
            {
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            ServiceClient.CheckReadyAsync().GetAwaiter().GetResult();
            SetSessionStartup(!existed || oldStartup != null);
            // Keep the old startup task until both replacement paths have succeeded.
            DeleteLegacyTask();
        }
        catch (Exception installationError)
        {
            try
            {
                if (IsInstalled) StopService();
                if (existed)
                {
                    RunTool("sc.exe", "config", ServiceName, "binPath=", $"\"{oldExecutable}\" --service", "start=", oldStart);
                    if (wasRunning)
                    {
                        using var controller = new ServiceController(ServiceName);
                        controller.Start();
                        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                    }
                }
                else if (IsInstalled) RunTool("sc.exe", "delete", ServiceName);
                if (oldStartup == null) run.DeleteValue(RunValue, false);
                else run.SetValue(RunValue, oldStartup, RegistryValueKind.String);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException("Service installation failed and rollback was incomplete. Policy data and the startup-task backup were retained.", installationError, rollbackError);
            }
            throw;
        }
    }

    internal static void Uninstall()
    {
        RequireAdministrator();
        if (IsInstalled)
        {
            _ = InstalledExecutablePath;
            StopService();
            RunTool("sc.exe", "delete", ServiceName);
        }
        SetSessionStartup(false);
        // Policy and deployed versions remain available for recovery or reinstallation.
    }

    internal static void SetSessionStartup(bool enabled)
    {
        RequireAdministrator();
        using var key = Registry.LocalMachine.CreateSubKey(RunKey, true);
        if (enabled) key.SetValue(RunValue, $"\"{InstalledExecutablePath}\" -tray", RegistryValueKind.String);
        else key.DeleteValue(RunValue, false);
    }

    private static RegistryKey? OpenServiceKey() => Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);

    private static void RequireAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Service installation and startup changes require an elevated administrator.");
    }

    private static string StageRuntime()
    {
        string sourceExecutable = Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unavailable.");
        if (!string.Equals(Path.GetFileName(sourceExecutable), "MinimalFirewall.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run installation from MinimalFirewall.exe.");
        string sourceDirectory = ResolveDirectory(Path.GetDirectoryName(sourceExecutable)!);
        sourceExecutable = Path.Combine(sourceDirectory, Path.GetFileName(sourceExecutable));
        RejectReparsePoints(sourceDirectory);
#pragma warning disable IL3000 // An empty assembly location intentionally identifies a single-file bundle.
        bool bundled = string.IsNullOrEmpty(Assembly.GetExecutingAssembly().Location);
#pragma warning restore IL3000
        var files = SelectRuntimeFiles(sourceExecutable, bundled);
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            RejectReparsePoints(file);
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = SHA256.HashData(input);
            hashes.Add(file, hash);
            fingerprint.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(sourceDirectory, file) + "\0"));
            fingerprint.AppendData(hash);
        }
        EnsureProtectedDirectory(Path.GetDirectoryName(BinaryRoot)!);
        EnsureProtectedDirectory(BinaryRoot);
        string destination = Path.Combine(BinaryRoot, Convert.ToHexString(fingerprint.GetHashAndReset()).ToLowerInvariant());
        EnsureProtectedDirectory(destination);
        foreach (string source in files)
        {
            string target = Path.Combine(destination, Path.GetRelativePath(sourceDirectory, source));
            EnsureProtectedDirectory(Path.GetDirectoryName(target)!);
            RejectReparsePoints(target);
            if (!File.Exists(target)) File.Copy(source, target);
            else VerifyProtection(new FileInfo(target).GetAccessControl(), target);
            using var deployed = File.OpenRead(target);
            if (!CryptographicOperations.FixedTimeEquals(hashes[source], SHA256.HashData(deployed)))
                throw new IOException($"Runtime file changed during installation or the deployed copy is corrupt: {Path.GetFileName(source)}");
            ProtectFile(target);
        }
        return Path.Combine(destination, "MinimalFirewall.exe");
    }

    internal static string[] SelectRuntimeFiles(string executablePath, bool bundled)
    {
        executablePath = Path.GetFullPath(executablePath);
        string directory = Path.GetDirectoryName(executablePath)!;
        string prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFile(string path)
        {
            path = Path.GetFullPath(path);
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A runtime asset escapes the application directory.");
            RejectReparsePoints(path);
            if (!File.Exists(path)) throw new FileNotFoundException("Incomplete application deployment. Publish Minimal Firewall as a single file before installing its service.", path);
            files.Add(path);
        }
        AddFile(executablePath);
        if (bundled) return [executablePath];
        string stem = Path.Combine(directory, Path.GetFileNameWithoutExtension(executablePath));
        AddFile(stem + ".dll");
        AddFile(stem + ".deps.json");
        AddFile(stem + ".runtimeconfig.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(stem + ".deps.json"));
        string targetName = manifest.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()
            ?? throw new InvalidDataException("The application dependency manifest has no active runtime target.");
        var target = manifest.RootElement.GetProperty("targets").GetProperty(targetName);
        string rid = targetName.Contains('/') ? targetName[(targetName.LastIndexOf('/') + 1)..] : RuntimeInformation.RuntimeIdentifier;
        string[] compatibleRids = [rid, "win", "any"];
        foreach (var library in target.EnumerateObject())
        {
            var assets = new Dictionary<string, (string Path, int Rank)>(StringComparer.OrdinalIgnoreCase);
            void Select(string asset, string type, int rank)
            {
                if (!asset.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return;
                string relative = asset.Replace('/', Path.DirectorySeparatorChar);
                string full = Path.GetFullPath(Path.Combine(directory, relative));
                if (Path.IsPathRooted(relative) || !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A runtime asset escapes the application directory.");
                string key = type + "|" + Path.GetFileName(relative);
                if (!assets.TryGetValue(key, out var existing) || rank < existing.Rank)
                    assets[key] = (relative, rank);
            }
            foreach (string type in new[] { "runtime", "native" })
                if (library.Value.TryGetProperty(type, out var entries))
                    foreach (var asset in entries.EnumerateObject()) Select(asset.Name, type, int.MaxValue);
            if (library.Value.TryGetProperty("runtimeTargets", out var runtimeTargets))
                foreach (var asset in runtimeTargets.EnumerateObject())
                {
                    string? type = asset.Value.GetProperty("assetType").GetString();
                    int rank = Array.FindIndex(compatibleRids, candidate => string.Equals(candidate, asset.Value.GetProperty("rid").GetString(), StringComparison.OrdinalIgnoreCase));
                    if (rank >= 0 && type is "runtime" or "native") Select(asset.Name, type, rank);
                }
            foreach (var asset in assets.Values)
            {
                // SDK output normally flattens package assets; preserve a nested layout when supplied instead.
                string flat = Path.Combine(directory, Path.GetFileName(asset.Path));
                AddFile(File.Exists(flat) ? flat : Path.Combine(directory, asset.Path));
            }
        }
        return files.OrderBy(path => Path.GetRelativePath(directory, path), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void MigratePolicy(string sourceDirectory)
    {
        sourceDirectory = ResolveDirectory(sourceDirectory);
        RejectReparsePoints(sourceDirectory);
        foreach (string name in PolicyFiles)
        {
            string source = Path.Combine(sourceDirectory, name);
            string target = Path.Combine(DataRoot, name);
            RejectReparsePoints(target);
            if (!File.Exists(source) || File.Exists(target)) continue;
            RejectReparsePoints(source);
            File.Copy(source, target);
            ProtectFile(target);
        }
    }

    private static void EnsureProtectedDirectory(string path)
    {
        RejectReparsePoints(path);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var directory = new DirectoryInfo(path);
        if (directory.Exists)
        {
            VerifyProtection(directory.GetAccessControl(), path);
        }
        else directory.Create();
        var security = new DirectorySecurity();
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(true, false);
        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void ProtectFile(string path)
    {
        var security = new FileSecurity();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void VerifyProtection(FileSystemSecurity security, string path)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner == null || (!owner.Equals(administrators) && !owner.Equals(system)))
            throw new UnauthorizedAccessException($"Installation path has an untrusted owner: {path}");
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            const FileSystemRights write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            if (rule.AccessControlType == AccessControlType.Allow &&
                !rule.IdentityReference.Equals(administrators) && !rule.IdentityReference.Equals(system) &&
                (rule.FileSystemRights & write) != 0)
                throw new UnauthorizedAccessException($"Installation path allows untrusted writes: {path}");
        }
    }

    // mise starts the app through a "latest" junction. The checks then apply to the real directory.
    internal static string ResolveDirectory(string path) =>
        Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);

    private static void RejectReparsePoints(string path)
    {
        for (string? part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
        {
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Reparse points are not permitted in installation paths: {part}");
        }
    }

    private static void StopService()
    {
        using var controller = new ServiceController(ServiceName);
        controller.Refresh();
        if (controller.Status == ServiceControllerStatus.Stopped) return;
        if (controller.Status != ServiceControllerStatus.StopPending) controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
    }

    internal static bool HasLegacyStartupTask
    {
        get
        {
            bool exists = false;
            WithTaskScheduler(folder =>
            {
                object? task = null;
                try { task = FindLegacyTask(folder); exists = task != null; }
                finally { if (task != null) Marshal.ReleaseComObject(task); }
            });
            return exists;
        }
    }

    internal static void MigratePortableStartup(Action updateRun)
    {
        RequireAdministrator();
        EnsureProtectedDirectory(DataRoot);
        BackupLegacyTask();
        updateRun();
        DeleteLegacyTask();
    }

    private static void BackupLegacyTask()
    {
        WithTaskScheduler(folder =>
        {
            object? task = null;
            try
            {
                task = FindLegacyTask(folder);
                if (task == null) return;
                string target = Path.Combine(DataRoot, "legacy-startup-task.xml");
                RejectReparsePoints(target);
                if (!File.Exists(target))
                {
                    string xml = ((dynamic)task).Xml;
                    System.Xml.Linq.XDocument.Parse(xml).Save(target);
                }
            }
            finally { if (task != null) Marshal.ReleaseComObject(task); }
        });
    }

    private static void DeleteLegacyTask() => WithTaskScheduler(folder =>
    {
        try { folder.DeleteTask(LegacyTask, 0); }
        catch (Exception ex) when (ex.HResult == TaskNotFound) { }
    });

    private static object? FindLegacyTask(dynamic folder)
    {
        // COM interop maps this HRESULT to FileNotFoundException on .NET.
        try { return folder.GetTask(LegacyTask); }
        catch (Exception ex) when (ex.HResult == TaskNotFound) { return null; }
    }

    private static void WithTaskScheduler(Action<dynamic> action)
    {
        object? scheduler = null;
        object? folder = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Windows Task Scheduler is unavailable.");
            scheduler = Activator.CreateInstance(type)!;
            ((dynamic)scheduler).Connect();
            folder = ((dynamic)scheduler).GetFolder(@"\");
            action(folder);
        }
        finally
        {
            if (folder != null) Marshal.ReleaseComObject(folder);
            if (scheduler != null) Marshal.ReleaseComObject(scheduler);
        }
    }

    private static void RunTool(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, executable))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {executable}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(true);
            throw new System.TimeoutException($"{executable} did not finish within 30 seconds.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed ({process.ExitCode}): {output.GetAwaiter().GetResult()} {error.GetAwaiter().GetResult()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint Type, State, Accepted, Win32ExitCode, ServiceExitCode, CheckPoint, WaitHint, ProcessId, Flags;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
