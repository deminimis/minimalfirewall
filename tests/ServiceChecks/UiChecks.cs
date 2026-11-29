using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using DarkModeForms;
using MinimalFirewall;

internal static class UiChecks
{
    internal static void Run()
    {
        Assert(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "Settings rendering must run on the STA entry thread.");
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "service-ui");
        Directory.CreateDirectory(directory);
        var previousColors = Theme.Colors;
        try
        {
            foreach (bool dark in new[] { false, true })
            foreach (int percent in new[] { 100, 150 })
            foreach (int width in new[] { 520, 960 })
            {
                Theme.Colors = Theme.GetSystemColors(dark ? 0 : 1);
                using var settings = new SettingsControl { Dock = DockStyle.Fill };
                using var form = new Form
                {
                    Text = $"Service settings check ({(dark ? "dark" : "light")}, {percent}%)",
                    ClientSize = new Size(width, 720),
                    StartPosition = FormStartPosition.Manual,
                    Location = Screen.PrimaryScreen?.WorkingArea.Location ?? Point.Empty,
                    ShowInTaskbar = false,
                    BackColor = Theme.Colors.Background,
                    ForeColor = Theme.Colors.TextActive
                };
                form.Controls.Add(settings);
                var fonts = ScaleFonts(settings, percent / 100f);
                try
                {
                    MainForm.RefreshAllThemedControls(settings);
                    settings.ApplyTheme(dark);
                    settings.ApplyThemeFixes();
                    form.Show();
                    form.PerformLayout();
                    Application.DoEvents();

                    var card = Find(settings, "serviceCard");
                    var install = (Button)Find(card, "installServiceButton");
                    var uninstall = (Button)Find(card, "uninstallServiceButton");
                    var status = (Label)Find(card, "serviceStatusLabel");
                    var help = (Label)Find(card, "serviceHelpLabel");
                    var scroll = Ancestors(card).OfType<ScrollableControl>().First(c => c.AutoScroll);
                    scroll.ScrollControlIntoView(card);
                    install.Select();
                    Application.DoEvents();

                    bool installed;
                    try { installed = ServiceInstallation.IsInstalled; }
                    catch { installed = false; }
                    Assert(install.Text == (installed ? "Start or repair service" : "Install service"), "Service action must match the current installation state.");
                    Assert(install.Enabled && install.CanSelect && install.TabStop, "Install/start must remain keyboard accessible.");
                    Assert(uninstall.Enabled == installed && uninstall.TabStop, "Uninstall must remain present and be disabled only when service is absent.");
                    Assert(!string.IsNullOrWhiteSpace(status.Text) && !string.IsNullOrWhiteSpace(help.Text), "Service status and explanation must be populated.");
                    Assert(card.BackColor == Theme.Colors.Surface && status.ForeColor == Theme.Colors.TextActive,
                        "The service card must use the active theme.");
                    var sections = scroll.Controls.Cast<Control>().ToArray();
                    Assert(sections[0] == card && card.Width >= sections[1].Width,
                        $"The service must occupy the first row across the settings columns ({width}px: {sections[0].Name}, {card.Width} vs {sections[1].Width}).");
                    Assert(width == 520 ? sections[1].Top < sections[2].Top : sections[1].Top == sections[2].Top,
                        "Settings must switch between one and two columns as room allows.");
                    Assert(sections[^1].Bottom <= scroll.DisplayRectangle.Bottom, "The last section must be reachable by scrolling.");
                    foreach (var section in sections) ValidateCard(section);
                    foreach (var control in new Control[] { status, help, install, uninstall })
                    {
                        Assert(control.Visible, $"{control.Name} must remain visible in the service card.");
                        scroll.ScrollControlIntoView(control);
                        Application.DoEvents();
                        Assert(scroll.RectangleToScreen(scroll.ClientRectangle).Contains(control.RectangleToScreen(control.ClientRectangle)),
                            $"{control.Name} must be reachable by scrolling at {percent}% font size.");
                    }
                    // Capture the service card after keyboard navigation, not the first settings row.
                    scroll.ScrollControlIntoView(card);
                    install.Select();
                    Application.DoEvents();
                    using var image = new Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    image.Save(Path.Combine(directory, $"settings-{(dark ? "dark" : "light")}-{percent}-{width}.png"), ImageFormat.Png);
                    form.Close();
                }
                finally
                {
                    settings.Dispose();
                    foreach (var font in fonts) font.Dispose();
                }
            }
        }
        finally { Theme.Colors = previousColors; }
        Console.WriteLine("Settings render checks passed in light/dark themes at 100% and 150% fonts, at widths 520 and 960.");
    }

    private static List<Font> ScaleFonts(Control root, float scale)
    {
        // Snapshot inherited fonts first so parent changes cannot compound child scaling.
        var original = Descendants(root).Prepend(root).Select(c => (Control: c, Font: c.Font)).ToArray();
        var fonts = new List<Font>();
        foreach (var item in original)
        {
            var font = new Font(item.Font.FontFamily, item.Font.SizeInPoints * scale, item.Font.Style, GraphicsUnit.Point);
            fonts.Add(font);
            item.Control.Font = font;
        }
        return fonts;
    }

    private static void ValidateCard(Control card)
    {
        foreach (Control parent in Descendants(card).Prepend(card))
        {
            var children = parent.Controls.Cast<Control>().Where(c => c.Visible).ToArray();
            for (int i = 0; i < children.Length; i++)
            {
                var child = children[i];
                Assert(parent.ClientRectangle.Contains(child.Bounds), $"{child.Name} exceeds its service-card container.");
                for (int j = i + 1; j < children.Length; j++)
                    Assert(!child.Bounds.IntersectsWith(children[j].Bounds), $"{child.Name} overlaps {children[j].Name}.");
                if (child is Label label && label.Text.Length > 0)
                    Assert(label.Height >= label.GetPreferredSize(new Size(label.Width, 0)).Height, $"Service label {label.Name} is clipped.");
                if (child is Button button)
                {
                    var preferred = button.GetPreferredSize(Size.Empty);
                    Assert(button.Width >= preferred.Width && button.Height >= preferred.Height, $"Service button {button.Name} is clipped.");
                }
            }
        }
    }

    private static Control Find(Control root, string name) => Descendants(root).Single(c => c.Name == name);
    private static IEnumerable<Control> Ancestors(Control control)
    {
        for (var parent = control.Parent; parent != null; parent = parent.Parent) yield return parent;
    }
    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (Control descendant in Descendants(child)) yield return descendant;
        }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
