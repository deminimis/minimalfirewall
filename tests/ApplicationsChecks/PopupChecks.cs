using DarkModeForms;
using MinimalFirewall;
using MinimalFirewall.TypedObjects;
using System.Reflection;

internal static class PopupChecks
{
    public static void Run()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var sample = new PendingConnectionViewModel
        {
            AppPath = cmd, Direction = "Outbound", RemoteAddress = "192.0.2.1", RemotePort = "443", Protocol = "6",
            ParentProcessName = "explorer.exe", ParentProcessId = "42", ProcessOwner = @"PC\User",
            CommandLine = @"cmd.exe /c ping -n 4 example.org && C:\Tools\Very\Long\Folder\Name\script.cmd --verbose"
        };
        var details = string.Join("\n", NotifierForm.BuildConnectionDetails(sample).Select(d => $"{d.Label}: {d.Value}"));
        Check(details.StartsWith("Path: " + cmd) && details.Contains("Description: Windows Command Processor") && details.Contains("Company: Microsoft"),
            $"Popup details miss version info: {details}");
        Check(details.Contains("Remote: 192.0.2.1:443 TCP") && details.Contains("Parent: explorer.exe (PID 42)") && details.Contains("Command: cmd.exe /c ping"),
            $"Popup details miss connection context: {details}");
        Check(NotifierForm.BuildConnectionDetails(new PendingConnectionViewModel { AppPath = @"C:\Missing\app.exe" }).Single() == ("Path", @"C:\Missing\app.exe"),
            "Popup details must fall back to the path for a missing file.");
        CheckIgnoreOptions(sample);
        CheckServiceHostDestinationEditor();
        using (var system = new NotifierForm(new PendingConnectionViewModel
        {
            AppPath = "System", Direction = "Incoming", Protocol = "58", ProcessId = "4",
            RemoteAddress = "2001:db8:1111:2222:3333:4444:5555:6666", RemotePort = "0",
            LocalAddress = "2001:db8:aaaa:bbbb:cccc:dddd:eeee:ffff", LocalPort = "128"
        }, true))
        {
            system.Show();
            ValidateLayout(system);
            Check(Descendants(system).Single(c => c.Name == "allowButton").ContextMenuStrip == null,
                "The System decision must not offer to widen the address pair to the local subnet.");
            Capture(system, "notification-system-icmpv6.png", Path.Combine(Environment.CurrentDirectory, "artifacts", "applications"));
        }
        foreach (bool dark in new[] { false, true })
        {
            using var real = new NotifierForm(sample, dark);
            real.Show();
            ValidateLayout(real);
            Capture(real, $"notification-real-{(dark ? "dark" : "light")}.png", Path.Combine(Environment.CurrentDirectory, "artifacts", "applications"));
        }
        var searchUrl = NotifierForm.BuildSearchUrl(cmd, "Google");
        const string purpose = "%20what%20is%20it%20used%20for%2C%20is%20it%20safe%20or%20malware";
        Check(searchUrl == "https://www.google.com/search?q=%22cmd.exe%22%20Microsoft%20Corporation" + purpose, $"Unexpected search URL: {searchUrl}");
        Check(NotifierForm.BuildSearchUrl(@"C:\Missing\app.exe", "DuckDuckGo") == "https://duckduckgo.com/?q=%22app.exe%22" + purpose, "Search must fall back to the file name.");

        var directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "applications");
        Directory.CreateDirectory(directory);
        foreach (bool dark in new[] { false, true })
        {
            Theme.Colors = Theme.GetSystemColors(dark ? 0 : 1);
            var previousColors = Theme.Colors;
            string message = @"Allow C:\Applications\A very long executable identity\browser.exe" + "\r\n\r\n" +
                string.Join("\r\n\r\n", Enumerable.Repeat("All profiles, protocols, ports and addresses. Existing scoped and third-party rules are replaced. " +
                new string('x', 200), 15));
            Exception? failure = null;
            using var timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Text == "Popup regression");
                if (dialog == null) return;
                timer.Stop();
                try
                {
                    using var image = new Bitmap(dialog.Width, dialog.Height);
                    dialog.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    image.Save(Path.Combine(directory, $"popup-{(dark ? "dark" : "light")}.png"));
                    var working = Screen.FromControl(dialog).WorkingArea;
                    Check(working.Contains(dialog.Bounds), "Popup must fit inside the monitor working area.");
                    var controls = Descendants(dialog).ToList();
                    foreach (var button in controls.OfType<Button>().Where(c => c.Visible))
                    {
                        Check(dialog.RectangleToScreen(dialog.ClientRectangle).Contains(button.RectangleToScreen(button.ClientRectangle)),
                            "Popup buttons must remain inside the visible client area.");
                    }
                    var prompt = controls.Single(c => c.AccessibleName == "Message" || c.Text == message);
                    Check(prompt.Parent!.ClientRectangle.Contains(prompt.Bounds), "Long popup content must scroll instead of extending beyond its container.");
                    Check(dialog.AcceptButton is Button { DialogResult: DialogResult.No }, "Button2 must be the default for a Yes/No confirmation.");
                }
                catch (Exception ex) { failure = ex; }
                finally { dialog.DialogResult = DialogResult.No; dialog.Close(); }
            };
            timer.Start();
            Messenger.MessageBox(message, "Popup regression", MsgIcon.Warning, MessageBoxButtons.YesNo,
                defaultButton: MessageBoxDefaultButton.Button2);
            if (failure != null) throw failure;
            Check(ReferenceEquals(Theme.Colors, previousColors), "Closing a popup must preserve the application's palette.");
        }
        foreach (bool dark in new[] { false, true })
        foreach (int percent in new[] { 100, 125, 150, 200 })
        {
            var settings = new AppSettings { Theme = dark ? "Dark" : "Light" };
            string warning = "Allow C:\\Applications\\Browser\\browser.exe\r\n\r\n" +
                "Direction: Outbound.\r\nAll network profiles, protocols, ports and addresses; all services using this executable.\r\n\r\n" +
                "Existing rules in this direction, including scoped and third-party rules, will be replaced.\r\n\r\n" +
                "Minimal Firewall general block rules may also be removed in either direction. Other firewall rules may still affect traffic. Continue?";
            using (var confirmation = Messenger.CreateMessageDialog(warning, "Confirm Allow", MsgIcon.Warning,
                MessageBoxButtons.YesNo, dark, MessageBoxDefaultButton.Button2))
            {
                using var font = new Font(confirmation.Font.FontFamily, confirmation.Font.SizeInPoints * percent / 100f);
                confirmation.Font = font;
                confirmation.Show();
                ValidateLayout(confirmation);
                Capture(confirmation, $"confirmation-{(dark ? "dark" : "light")}-font-{percent}.png", directory);
            }
            using (var status = new StatusForm("Scanning firewall rules and application identities, please wait...", settings))
            {
                using var font = new Font(status.Font.FontFamily, status.Font.SizeInPoints * percent / 100f);
                status.Font = font;
                status.Show();
                status.UpdateProgress(100);
                ValidateLayout(status);
                status.Complete("Application rules refreshed successfully.");
                ValidateLayout(status);
                Capture(status, $"status-{(dark ? "dark" : "light")}-font-{percent}.png", directory);
            }
            var rule = new AdvancedRuleViewModel
            {
                Name = "Scoped browser rule", ApplicationName = @"C:\Applications\Browser\browser.exe",
                Direction = Directions.Outgoing, Status = "Allow", Protocol = 6, ProtocolName = "TCP", IsEnabled = true,
                Profiles = "Private", InterfaceTypes = "All", LocalPorts = "*", RemotePorts = "443", RemoteAddresses = "192.0.2.0/24", LocalAddresses = "*"
            };
            // The editor reads groups; no action service is called unless a user saves a rule.
            using (var editor = new CreateAdvancedRuleForm(null!, rule, settings))
            {
                using var font = new Font(editor.Font.FontFamily, editor.Font.SizeInPoints * percent / 100f);
                editor.Font = font;
                editor.Show();
                ValidateLayout(editor);
                editor.MinimumSize = new Size(480, 320);
                editor.ClientSize = new Size(600, 480);
                ValidateLayout(editor);
                var protocol = Descendants(editor).OfType<ComboBox>().Single(c => c.Name == "protocolComboBox");
                foreach (var option in protocol.Items.Cast<MinimalFirewall.ProtocolTypes>().Where(p => p.Value is 1 or 6 or 256).ToArray())
                {
                    protocol.SelectedItem = option;
                    ValidateLayout(editor);
                }
                Capture(editor, $"editor-{(dark ? "dark" : "light")}-font-{percent}.png", directory);
            }
            using (var notification = new NotifierForm(new PendingConnectionViewModel
            {
                AppPath = @"C:\Applications\Browser\browser.exe", Direction = "Outbound", ServiceName = "Example service",
                RemoteAddress = "192.0.2.1", RemotePort = "443"
            }, dark))
            {
                using var font = new Font(notification.Font.FontFamily, notification.Font.SizeInPoints * percent / 100f);
                notification.Font = font;
                notification.Show();
                ValidateLayout(notification);
                var publisher = Descendants(notification).OfType<CheckBox>().Single(c => c.Name == "trustPublisherCheckBox");
                publisher.Text = "Trust: Example Publisher";
                publisher.Visible = true;
                notification.ClientSize = new Size(450, 330);
                ValidateLayout(notification);
                Capture(notification, $"notification-{(dark ? "dark" : "light")}-font-{percent}.png", directory);
            }
        }
        Console.WriteLine("Popup bounds, layout, large-font, default-button and Ignore duration checks passed.");
    }

    private static void CheckServiceHostDestinationEditor()
    {
        var pending = new PendingConnectionViewModel
        {
            AppPath = Path.Combine(Environment.SystemDirectory, "svchost.exe"),
            ServiceName = "DoSvc",
            Direction = "Outgoing",
            Protocol = "6",
            RemoteAddress = "192.0.2.1",
            RemotePort = "443",
            FilterOrigin = "Default Outbound"
        };
        using var editor = new CreateAdvancedRuleForm(null!, pending, new AppSettings());
        editor.Show();
        ValidateLayout(editor);

        var fields = Descendants(editor).OfType<TextBox>().ToDictionary(control => control.Name);
        Check(fields["programPathTextBox"].ReadOnly && fields["serviceNameTextBox"].ReadOnly,
            "Keep the program and Any service scope fixed while editing the destination.");
        ((Button)editor.AcceptButton!).PerformClick();
        Check(editor.RuleVm is { Direction: Directions.Outgoing, Protocol: 6, Status: "Allow",
            ServiceName: "", RemoteAddresses: "192.0.2.1", RemotePorts: "443" } rule &&
            rule.ApplicationName == pending.AppPath, "The editor must build an outbound rule scoped to the reviewed endpoint.");
    }

    private static void CheckIgnoreOptions(PendingConnectionViewModel sample)
    {
        using var connection = new NotifierForm(sample, false);
        using var ruleAlert = new NotifierForm(new FirewallRuleChange
        {
            Rule = new AdvancedRuleViewModel { Name = "Third-party rule", Status = "Allow" }
        }, false);

        foreach (var popup in new[] { connection, ruleAlert })
        {
            popup.Show();
            popup.AcceptButton!.PerformClick();
            var menu = (ContextMenuStrip)typeof(NotifierForm).GetField("_ignoreMenu",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(popup)!;
            Check(menu.Visible, "The Ignore button must open the duration menu.");
            string[] durations = ["For 2 minutes", "For 10 minutes", "For 1 hour", "For 4 hours", "For 24 hours"];
            foreach (string duration in durations)
            {
                Check(menu.Items.Cast<ToolStripItem>().Any(item => item.Text == duration), $"Missing Ignore option: {duration}");
            }
            menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "For 10 minutes").PerformClick();
            Check(popup.Result == NotifierForm.NotifierResult.Ignore && popup.TemporaryDuration == TimeSpan.FromMinutes(10),
                "The Ignore menu must return the chosen duration.");
        }

        using var wildcard = new WildcardCreatorForm(null!, new AppSettings { Theme = "Light" });
        wildcard.Show();
        var controls = Descendants(wildcard).ToList();
        CheckWildcardButtons(wildcard, "collapsed");
        var advanced = controls.OfType<Button>().Single(control => control.Name == "advancedButton");
        advanced.PerformClick();
        CheckWildcardButtons(wildcard, "expanded");
        advanced.PerformClick();
        CheckWildcardButtons(wildcard, "collapsed again");
        controls.OfType<TextBox>().Single(control => control.Name == "folderPathTextBox").Text = Path.GetTempPath();
        controls.OfType<RadioButton>().Single(control => control.Name == "ignoreRadio").Checked = true;
        var combo = controls.OfType<ComboBox>().Single(control => control.Name == "ignoreDurationCombo");
        Check(combo.Visible, "Wildcard Ignore must show the duration selector.");
        combo.SelectedItem = "For 4 hours";
        DateTimeOffset before = DateTimeOffset.UtcNow;
        controls.OfType<Button>().Single(control => control.Name == "okButton").PerformClick();
        Check(wildcard.DialogResult == DialogResult.OK && wildcard.NewRule.Action == "Ignore" &&
            wildcard.NewRule.IgnoreUntil >= before.AddHours(4) && wildcard.NewRule.IgnoreUntil <= DateTimeOffset.UtcNow.AddHours(4),
            "Saving a wildcard Ignore must keep the selected deadline.");
    }

    private static void CheckWildcardButtons(Form form, string state)
    {
        Application.DoEvents();
        Capture(form, $"wildcard-{state.Replace(' ', '-')}.png",
            Path.Combine(Environment.CurrentDirectory, "artifacts", "applications"));
        Control ok = form.Controls["okButton"]!;
        Control cancel = form.Controls["cancelButton"]!;
        int contentBottom = form.Controls.Cast<Control>()
            .Where(control => control.Visible && control != ok && control != cancel).Max(control => control.Bottom);
        Check(ok.Top == cancel.Top && ok.Height == cancel.Height && ok.Right < cancel.Left,
            $"Wildcard dialog, {state}: OK {ok.Bounds} and Cancel {cancel.Bounds} must share one line.");
        Check(ok.Top >= contentBottom && ok.Top - contentBottom <= ok.Height,
            $"Wildcard dialog, {state}: the buttons must follow the content, gap {ok.Top - contentBottom}.");
        Check(form.ClientRectangle.Contains(cancel.Bounds), $"Wildcard dialog, {state}: Cancel must stay inside the dialog.");
    }

    private static void Capture(Form form, string filename, string directory)
    {
        using var image = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
        Directory.CreateDirectory(directory);
        image.Save(Path.Combine(directory, filename));
    }

    private static void ValidateLayout(Form form)
    {
        form.PerformLayout();
        Application.DoEvents();
        Capture(form, $"layout-{form.GetType().Name}-{form.Font.SizeInPoints:0.00}.png",
            Path.Combine(Environment.CurrentDirectory, "artifacts", "applications"));
        Check(Screen.FromControl(form).WorkingArea.Contains(form.Bounds), $"{form.Text}: dialog must remain inside the working area.");
        foreach (var parent in Descendants(form).Prepend(form))
        {
            var children = parent.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (parent is not ScrollableControl { AutoScroll: true })
                    Check(parent.ClientRectangle.Contains(child.Bounds), $"{form.Text}: {child.Name} ({child.GetType().Name}) {child.Bounds} exceeds {parent.GetType().Name} {parent.ClientRectangle}.");
                for (int j = i + 1; j < children.Count; j++)
                    Check(!child.Bounds.IntersectsWith(children[j].Bounds), $"{form.Text}: {child.Name} overlaps {children[j].Name}.");
                if (child is Label label && label.Text.Length > 0)
                    Check(label.Height >= label.GetPreferredSize(new Size(label.Width, 0)).Height,
                        $"{form.Text}: label '{label.Text}' is clipped.");
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
