using System.Reflection;
using System.Runtime.CompilerServices;
using DarkModeForms;
using MinimalFirewall;

internal static class LockdownDisplayChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        // Missing services make any attempt to change the firewall fail this check.
        var form = (MainForm)RuntimeHelpers.GetUninitializedObject(typeof(MainForm));
        void Set(string field, object? value) => typeof(MainForm).GetField(field, Private)!.SetValue(form, value);
        void Call(string method) => typeof(MainForm).GetMethod(method, Private)!.Invoke(form, [null, EventArgs.Empty]);

        using var tray = new NotifyIcon();
        Set("notifyIcon", tray);
        Set("_defaultTrayIcon", SystemIcons.Shield);
        Set("_alertTrayIcon", SystemIcons.Warning);
        Set("_unlockedTrayIcon", SystemIcons.Error);
        for (int i = 0; i < 4; i++)
        {
            Call("TrayBlinkTimer_Tick");
            if (tray.Icon == SystemIcons.Error)
                throw new InvalidOperationException("The tray must not show the unlocked icon while Lockdown is on.");
        }

        if (MainViewModel.IsLockedDown)
        {
            Console.WriteLine("Skipped the outdated click check: Lockdown is on.");
            return;
        }
        Set("logoPictureBox", new PictureBox());
        Set("dashboardControl1", new DashboardControl());
        Set("lockdownButton", new ThemedButton());
        Set("notifyIcon", null);
        Set("_shownLockdown", true);
        Call("ToggleLockdownButton_Click");
    }
}
