using System.Diagnostics;
using System.Reflection;
using MinimalFirewall;

internal static class AuditChecks
{
    internal static void Run()
    {
        FirewallRuntime.Initialize(service: false);
        using var client = FirewallRuntime.Client ?? throw new InvalidOperationException("The audit probe requires an installed service.");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.EnableVisualStyles();
        var failures = new List<Exception>();
        Application.ThreadException += (_, e) => failures.Add(e.Exception);
        using var form = new MainForm();
        var tabs = Field<TabControl>(form, "mainTabControl");
        var audit = Field<AuditControl>(form, "auditControl1");
        var grid = Field<DataGridView>(audit, "systemChangesDataGridView");
        var status = Field<ToolStripStatusLabel>(audit, "statusLabel");
        var scan = typeof(MainForm).GetMethod("ScanForSystemChangesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Refresh() => (Task)scan.Invoke(form, new object?[] { true, null, CancellationToken.None })!;

        form.Show();
        tabs.SelectedTab = Field<TabPage>(form, "systemChangesTabPage");
        var first = Refresh();
        var second = Refresh();
        WaitFor(() => first.IsCompleted && second.IsCompleted && grid.Rows.Count > 0);
        first.GetAwaiter().GetResult();
        second.GetAwaiter().GetResult();
        int rows = grid.Rows.Count;
        if (failures.Count != 0) throw new AggregateException(failures);

        // Break only the probe client's connection. The installed service stays running.
        client.Dispose();
        var failed = Refresh();
        WaitFor(() => failed.IsCompleted);
        failed.GetAwaiter().GetResult();
        if (status.Text?.StartsWith("Audit refresh failed: ", StringComparison.Ordinal) != true ||
            grid.Rows.Count != rows || failures.Count != 0)
            throw new InvalidOperationException("A failed refresh must preserve Audit rows and stay inside the UI error handler.");
        Console.WriteLine($"Audit probe passed: {rows} rows, overlapping refreshes, and a handled client disconnect.");
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static void WaitFor(Func<bool> complete)
    {
        var timer = Stopwatch.StartNew();
        while (!complete())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Audit UI did not reach the expected state.");
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }
}
