using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace MinimalFirewall;

internal static class TemporaryRuleExpiryTask
{
    private const string SystemSid = "S-1-5-18";
    private const string TaskPrefix = "Minimal Firewall Temporary Rule ";

    internal static void ArmAndWrite(Guid grantId, DateTime expiryUtc, Action writeRules)
    {
        // Keep the task registered while a native write is still in flight.
        string taskName = TaskPrefix + grantId.ToString("N");
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(SystemSid),
            MutexRights.FullControl, AccessControlType.Allow));
        using var user = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new MutexAccessRule(user.User!, MutexRights.FullControl, AccessControlType.Allow));
        using var creation = MutexAcl.Create(true, @"Global\" + taskName, out bool created, security);
        if (!created)
            throw new InvalidOperationException("Could not reserve temporary firewall rule cleanup.");

        try
        {
            Register(taskName, BuildTaskXml(taskName, grantId, expiryUtc));
            writeRules();
        }
        finally
        {
            creation.ReleaseMutex();
        }
    }

    private static void Register(string taskName, string xml)
    {
        const int taskCreate = 2;
        const int serviceAccount = 5;
        const string taskSecurity = "O:BAD:P(A;;GA;;;SY)(A;;GA;;;BA)";
        var schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic scheduler = Activator.CreateInstance(schedulerType)!;
        try
        {
            scheduler.Connect();
            dynamic folder = scheduler.GetFolder(@"\");
            try
            {
                object task = folder.RegisterTask(taskName, xml, taskCreate, SystemSid, null, serviceAccount, taskSecurity);
                Marshal.ReleaseComObject(task);
            }
            finally
            {
                Marshal.ReleaseComObject(folder);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(scheduler);
        }
    }

    private static string BuildTaskXml(string taskName, Guid grantId, DateTime expiryUtc)
    {
        string script = BuildCleanupScript(taskName, grantId, expiryUtc);
        string arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        string powerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        // Round up so the first run never checks the deadline a fraction of a
        // second early and defers cleanup until the first retry.
        long fractionalSecond = expiryUtc.Ticks % TimeSpan.TicksPerSecond;
        DateTime triggerUtc = fractionalSecond == 0
            ? expiryUtc : expiryUtc.AddTicks(TimeSpan.TicksPerSecond - fractionalSecond);
        string boundary = triggerUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <TimeTrigger>
                  <Repetition><Interval>PT1M</Interval></Repetition>
                  <StartBoundary>{boundary}</StartBoundary>
                </TimeTrigger>
                <BootTrigger />
              </Triggers>
              <Principals>
                <Principal id="System"><UserId>{SystemSid}</UserId><RunLevel>HighestAvailable</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT1M</ExecutionTimeLimit>
              </Settings>
              <Actions Context="System">
                <Exec>
                  <Command>{new XText(powerShell)}</Command>
                  <Arguments>{arguments}</Arguments>
                  <WorkingDirectory>{new XText(Environment.SystemDirectory)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static string BuildCleanupScript(string taskName, Guid grantId, DateTime expiryUtc)
    {
        // Only fixed strings, a generated GUID and a timestamp go into this
        // SYSTEM task. It does not run the app or read a user-writable file.
        return $$"""
            $ErrorActionPreference = 'Stop'
            if ([DateTime]::UtcNow.Ticks -lt {{expiryUtc.Ticks.ToString(CultureInfo.InvariantCulture)}}) { exit 0 }
            $mutex = $null
            $locked = $false
            try {
                try { $mutex = [Threading.Mutex]::OpenExisting('Global\{{taskName}}') }
                catch [Threading.WaitHandleCannotBeOpenedException] {}
                if ($null -ne $mutex) {
                    try { $locked = $mutex.WaitOne(0) }
                    catch [Threading.AbandonedMutexException] { $locked = $true }
                }
                Import-Module "$PSHOME\Modules\NetSecurity\NetSecurity.psd1"
                $rules = @(Get-NetFirewallRule -PolicyStore PersistentStore -All | Where-Object {
                    $_.Description -eq '{{TemporaryFirewallRule.GetExpiryMarker(grantId)}}'
                })
                if ($rules.Count -gt 0) {
                    Remove-NetFirewallRule -InputObject $rules -Confirm:$false
                }
                # Keep checking briefly after expiry in case a native write
                # submitted before an abrupt process exit is still settling.
                # A stalled UI must not block expiry or cause us to stop retrying.
                if ($null -ne $mutex -and !$locked) { exit 0 }
                if ([DateTime]::UtcNow.Ticks -lt ({{expiryUtc.Ticks.ToString(CultureInfo.InvariantCulture)}} + [TimeSpan]::FromMinutes(5).Ticks)) { exit 0 }
                # Leave the task registered on any failure so it runs again.
                $scheduler = New-Object -ComObject 'Schedule.Service'
                $scheduler.Connect()
                $scheduler.GetFolder('\').DeleteTask('{{taskName}}', 0)
            }
            finally {
                if ($locked) { $mutex.ReleaseMutex() }
                if ($null -ne $mutex) { $mutex.Dispose() }
            }
            """;
    }
}
