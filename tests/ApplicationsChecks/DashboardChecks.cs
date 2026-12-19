using MinimalFirewall;
using System.Reflection;
using System.Runtime.CompilerServices;

internal static class DashboardChecks
{
    public static void Run()
    {
        // DoEvents removes the automatic context, and awaited code would then touch controls from another thread.
        var previous = SynchronizationContext.Current;
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try { RunChecks(); }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            WindowsFormsSynchronizationContext.AutoInstall = true;
        }
    }

    private static void RunChecks()
    {
        // Only the lists are used here, so the firewall services behind the view model are never started.
        var model = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var actions = (FirewallActionsService)RuntimeHelpers.GetUninitializedObject(typeof(FirewallActionsService));
        foreach (string list in new[] { nameof(MainViewModel.PendingConnections), nameof(MainViewModel.SystemChanges) })
        {
            var field = typeof(MainViewModel).GetField($"<{list}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(model, Activator.CreateInstance(field.FieldType));
        }
        var pending = model.PendingConnections;
        using var wildcards = new WildcardRuleService(Path.Combine(AppContext.BaseDirectory, "dashboard-fixture-wildcards.json"));

        using var form = new Form { Size = new Size(1000, 600), ShowInTaskbar = false };
        var view = new DashboardControl { Dock = DockStyle.Fill };
        form.Controls.Add(view);
        view.Initialize(model, new AppSettings { ShowAppIcons = false }, null!, wildcards, actions, null!);
        form.Show();

        var grid = Find<DataGridView>(view, "dashboardDataGridView");
        var details = Find<RichTextBox>(view, "detailsRichTextBox");
        foreach (string name in new[] { "a", "b", "c" }) pending.Add(Connection(name));
        Check(grid.Rows.Count == 3, "Alerts must appear while the Dashboard is visible.");

        grid.ClearSelection();
        grid.CurrentCell = grid.Rows[1].Cells.Cast<DataGridViewCell>().First(c => c.Visible);
        grid.Rows[1].Selected = true;
        WaitFor(() => details.Text.Contains("b.exe"), "The details must show the selected connection.");

        int redraws = 0;
        details.TextChanged += (_, _) => redraws++;
        for (int i = 0; i < 20; i++) pending.Add(Connection("new" + i));
        pending.RemoveAt(0);
        Application.DoEvents();
        Check(Selected() == "b.exe", "The selected connection must stay selected when others arrive or leave, not " + Selected());
        Check(redraws == 0, $"The details were redrawn {redraws} times for an unchanged selection.");

        pending.RemoveAt(0);
        WaitFor(() => Selected() != "b.exe" && details.Text.Contains(Selected()), "The details must follow when the selected connection leaves.");

        int shown = grid.Rows.Count;
        form.Hide();
        for (int i = 0; i < 5; i++) pending.Add(Connection("hidden" + i));
        Check(grid.Rows.Count == shown, "A hidden Dashboard must not be refreshed for each alert.");
        while (pending.Count > 2) pending.RemoveAt(0);
        form.Show();
        Application.DoEvents();
        Check(grid.Rows.Count == 2, "The Dashboard must be current when it is shown again.");
        WaitFor(() => details.Text.Contains(Selected()), "The details must be current when the Dashboard is shown again.");

        pending.Clear();
        Application.DoEvents();
        Check(grid.Rows.Count == 0 && details.TextLength == 0, "An empty Dashboard must have no details.");
        Console.WriteLine("Dashboard refresh, selection and hidden-window checks passed.");

        string Selected() => ((PendingConnectionViewModel)grid.SelectedRows[0].DataBoundItem!).FileName;
    }

    private static PendingConnectionViewModel Connection(string name) =>
        new() { AppPath = $@"C:\Missing\{name}.exe", Direction = "Outgoing", Protocol = "6", RemoteAddress = "192.0.2.1", RemotePort = "443" };

    private static T Find<T>(Control root, string name) where T : Control => (T)root.Controls.Find(name, true).Single();

    private static void WaitFor(Func<bool> condition, string message)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Check(clock.Elapsed.TotalSeconds < 10, message);
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
