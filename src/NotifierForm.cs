using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarkModeForms;


namespace MinimalFirewall
{
    public partial class NotifierForm : Form
    {
        // Enums and Properties
        public enum NotifierResult { Ignore, Allow, Block, TemporaryAllow, CreateWildcard, AllowLocalNetwork, Dismiss }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public NotifierResult Result { get; set; } = NotifierResult.Ignore;
        public PendingConnectionViewModel? PendingConnection { get; private set; }
        public FirewallRuleChange? RuleChange { get; private set; }
        public TimeSpan TemporaryDuration { get; private set; }
        public bool TrustPublisher { get; private set; } = false;

        // Every alert carries the app name and icon so users can tell it apart from a look-alike window.
        private const string AppTitlePrefix = "Minimal Firewall - ";
        private static readonly Icon? AppIcon = LoadAppIcon();
        private ContextMenuStrip _ignoreMenu = null!;


        // Settings file > window position
        private readonly string _layoutSettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "notifier_layout.json");
        private bool _fittingLayout;
        private bool _grewToDetails;
        private bool _isDarkMode;
        private System.Windows.Forms.Timer? _allowDelayTimer;

        private static Icon? LoadAppIcon()
        {
            try
            {
                using var stream = Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("MinimalFirewall.logo.ico");
                return stream == null ? null : new Icon(stream);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] Failed to load the alert icon: {ex.Message}");
                return null;
            }
        }

        private void ApplyAppIdentity()
        {
            ShowIcon = AppIcon != null;
            if (AppIcon != null)
            {
                Icon = AppIcon;
            }
        }

        private void ApplyThemeStyles(bool isDarkMode)
        {
            _isDarkMode = isDarkMode;
            Theme.Colors = Theme.GetSystemColors(isDarkMode ? 0 : 1);
            Theme.ApplyTitleBarTheme(this.Handle, isDarkMode ? Theme.DisplayMode.DarkMode : Theme.DisplayMode.ClearMode);
            this.BackColor = Theme.Colors.Background;
            this.ForeColor = Theme.Colors.TextInactive;
            MainForm.RefreshAllThemedControls(this);

            subtitleLabel.ForeColor = Theme.Colors.TextInactive;
            foreach (var link in new[] { searchOnlineButton, copyDetailsButton, createWildcardButton })
            {
                link.LinkColor = link.ActiveLinkColor = link.VisitedLinkColor = Theme.Colors.LinkText;
            }
            foreach (Control cell in detailsGrid.Controls)
            {
                if (detailsGrid.GetColumn(cell) == 0) cell.ForeColor = Theme.Colors.TextInactive;
            }

            allowButton.BackColor = Theme.Colors.Success;
            blockButton.BackColor = Theme.Colors.Danger;
            allowButton.ForeColor = Color.Black;
            blockButton.ForeColor = Color.Black;

            allowButton.FlatAppearance.MouseOverBackColor = ControlPaint.Dark(Theme.Colors.Success, 0.1f);
            blockButton.FlatAppearance.MouseOverBackColor = ControlPaint.Dark(Theme.Colors.Danger, 0.1f);
            allowButton.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(Theme.Colors.Success, 0.2f);
            blockButton.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(Theme.Colors.Danger, 0.2f);
        }

        public NotifierForm(FirewallRuleChange rule, bool isDarkMode)
        {
            InitializeComponent();
            ApplyAppIdentity();
            RuleChange = rule;
            ShowOrigin(rule.ApplicationName);

            
            ApplyThemeStyles(isDarkMode);

            string appName = string.IsNullOrEmpty(rule.ApplicationName) ? rule.Name : Path.GetFileName(rule.ApplicationName);
            appNameLabel.Text = appName;
            Text = AppTitlePrefix + "New Firewall Rule Detected";
            string actionText = rule.Rule.Status.Equals("Allow", StringComparison.OrdinalIgnoreCase) ? "allow" : "block";
            infoLabel.Text = $"An application just created a firewall rule to {actionText} traffic:";
            ShowDetails(string.IsNullOrEmpty(rule.ApplicationName) ? [("Rule name", rule.Name)] : [("Path", rule.ApplicationName)]);

            AcceptButton = ignoreButton;
            SetupIgnoreMenu();

            tempAllowButton?.Visible = false;
            createWildcardButton?.Visible = false;
            searchOnlineButton?.Visible = false;
            trustPublisherCheckBox?.Visible = false;
        }

        public NotifierForm(PendingConnectionViewModel pending, bool isDarkMode)
        {
            InitializeComponent();
            ApplyAppIdentity();
            PendingConnection = pending;
            ShowOrigin(pending.AppPath, pending.IsWsl);

            ApplyThemeStyles(isDarkMode);

            string appName = string.IsNullOrEmpty(pending.ServiceName) ? pending.FileName : $"{pending.FileName} ({pending.ServiceName})";
            Text = AppTitlePrefix + "Connection Blocked";
            // Connection alerts only exist in lockdown, where the tray icon blinks while one is pending.
            trayHintLabel.Text = "Genuine alerts make the Minimal Firewall tray icon blink.";
            trayHintLabel.Visible = true;
            infoLabel.Text = $"Blocked a {pending.Direction} connection for:";
            appNameLabel.Text = appName;
            var details = BuildConnectionDetails(pending);
            string? Take(string label)
            {
                int i = details.FindIndex(d => d.Label == label);
                if (i < 0) return null;
                string value = details[i].Value;
                details.RemoveAt(i);
                return value;
            }
            string subtitle = string.Join($" {(char)0x00B7} ", new[] { Take("Description"), Take("Company") }.Where(s => s != null));
            subtitleLabel.Text = subtitle;
            subtitleLabel.Visible = subtitle.Length > 0;
            ShowDetails(details);

            AcceptButton = ignoreButton;

            SetupTempAllowMenu();
            if (!SystemIcmpv6Rule.AppliesTo(pending) && !pending.IsWsl)
                SetupAllowMenu();
            SetupIgnoreMenu();

            if (pending.IsWsl)
            {
                // opensnitchd holds the connection until a decision; Windows publisher rules do not apply.
                Text = "WSL Connection";
                infoLabel.Text = $"WSL program waiting for a {pending.Direction} connection to {pending.RemoteAddress}:{pending.RemotePort}:";
                trustPublisherCheckBox.Visible = false;
            }
        }

        // White text stays readable on each of these.
        private static readonly Color[] DistroColors =
        [
            Color.FromArgb(0xB3, 0x47, 0x0C), Color.FromArgb(0x7A, 0x3E, 0x9D), Color.FromArgb(0x00, 0x70, 0x6B),
            Color.FromArgb(0xA5, 0x26, 0x6F), Color.FromArgb(0x5C, 0x63, 0x00),
        ];

        // Where the program runs. A distro keeps its color; two distros can share one, so the name is always shown.
        public static (string Text, Color Color) GetOrigin(string appPath, bool isWsl)
        {
            if (isWsl && WslOpenSnitchBridge.DistroOf(appPath) is string distro)
                return ($"WSL 2 - {distro}", DistroColors[WslSetupStep.QueueNumber(distro) / 2 % DistroColors.Length]);
            // Windows Firewall sees WSL 1 programs directly, by their path in the distro's folder.
            if (appPath.Contains(@"\rootfs\", StringComparison.OrdinalIgnoreCase))
                return ("WSL 1", Color.FromArgb(0x5D, 0x5D, 0x5D));
            return ("Windows", Color.FromArgb(0x00, 0x5F, 0xB8));
        }

        private void ShowOrigin(string appPath, bool isWsl = false) =>
            (originLabel.Text, originLabel.BackColor) = GetOrigin(appPath, isWsl);

        private void ShowDetails(System.Collections.Generic.IEnumerable<(string Label, string Value)> details)
        {
            detailsGrid.SuspendLayout();
            foreach (var (label, value) in details)
            {
                detailsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                detailsGrid.Controls.Add(new DarkModeForms.ThemedLabel { Text = label, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 12, 6) });
                // Zero-width spaces after separators let long paths wrap instead of being cut off.
                detailsGrid.Controls.Add(new DarkModeForms.ThemedLabel { Text = value.Replace("\\", "\\" + (char)0x200B), AutoSize = true, UseMnemonic = false,
                    Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 6) });
            }
            detailsGrid.ResumeLayout();
        }

        // Describes what the executable is and what it is trying to reach, so the user can decide.
        public static System.Collections.Generic.List<(string Label, string Value)> BuildConnectionDetails(PendingConnectionViewModel pending)
        {
            var lines = new System.Collections.Generic.List<(string Label, string Value)> { ("Path", pending.AppPath) };
            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) lines.Add((label, value.Trim()));
            }

            try
            {
                if (File.Exists(pending.AppPath))
                {
                    var info = FileVersionInfo.GetVersionInfo(pending.AppPath);
                    Add("Description", info.FileDescription);
                    Add("Product", string.Join(" ", new[] { info.ProductName, info.ProductVersion }.Where(s => !string.IsNullOrWhiteSpace(s))));
                    Add("Company", info.CompanyName);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NotifierForm could not read version info: {ex.Message}");
            }

            Add(pending.IsServiceHost ? "Hosted service(s)" : "Service", pending.ServiceName);
            if (SystemIcmpv6Rule.AppliesTo(pending))
            {
                Add("Remote", pending.RemoteAddress);
                Add("Local", pending.LocalAddress);
                Add("Rule scope", "Incoming ICMPv6 between these addresses only (all types, codes and profiles)");
            }
            else
            {
                Add("Remote", string.IsNullOrEmpty(pending.RemoteAddress) ? null
                    : $"{pending.RemoteAddress}{(string.IsNullOrEmpty(pending.RemotePort) ? "" : ":" + pending.RemotePort)} {pending.ProtocolDisplay}");
            }
            Add("Parent", string.IsNullOrEmpty(pending.ParentProcessName) ? pending.ParentProcessId
                : $"{pending.ParentProcessName} (PID {pending.ParentProcessId})");
            Add("User", pending.ProcessOwner);
            Add("Command", pending.CommandLine);
            return lines;
        }

        // The app name heading follows the form font so it scales with large-font settings.
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            appNameLabel?.Font = new Font(Font.FontFamily, Font.SizeInPoints * 1.3f, FontStyle.Bold);
        }

        // Restore window position
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            Activate();

            try
            {
                if (File.Exists(_layoutSettingsPath))
                {
                    string json = File.ReadAllText(_layoutSettingsPath);
                    var settings = JsonSerializer.Deserialize<NotifierLayoutSettings>(json);

                    if (settings != null)
                    {
                        // Restore Size
                        if (settings.Width >= MinimumSize.Width && settings.Height >= MinimumSize.Height)
                        {
                            Size = new Size(settings.Width, settings.Height);
                        }

                        // Restore Location only if visible on current screens
                        var savedLoc = new Point(settings.X, settings.Y);
                        var targetRect = new Rectangle(savedLoc, Size);
                        bool isVisible = false;

                        // Check intersection to ensure window isn't lost off-screen
                        foreach (Screen screen in Screen.AllScreens)
                        {
                            if (screen.WorkingArea.IntersectsWith(targetRect))
                            {
                                isVisible = true;
                                break;
                            }
                        }

                        if (isVisible)
                        {
                            StartPosition = FormStartPosition.Manual;
                            Location = savedLoc;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NotifierForm.OnLoad failed to restore layout: {ex.Message}");
            }
            FitToWorkingArea();
        }

        private void FitToWorkingArea()
        {
            if (!IsHandleCreated || _notificationLayout == null || _fittingLayout) return;
            _fittingLayout = true;
            try
            {
                var working = Screen.FromRectangle(Bounds).WorkingArea;
                int maximumWidth = working.Width - 32;
                int maximumHeight = working.Height - 32;
                int frameHeight = Height - ClientSize.Height;
                int minimumWidth = Math.Min(maximumWidth, Math.Max((int)(360 * DeviceDpi / 96f), Font.Height * 22));
                MinimumSize = new Size(minimumWidth, Math.Min(MinimumSize.Height, maximumHeight));
                Width = Math.Clamp(Width, minimumWidth, maximumWidth);
                int contentHeight = _notificationLayout.Padding.Vertical + Font.Height * 3 + detailsPanel.Margin.Vertical
                    + _notificationLayout.Controls.Cast<Control>().Where(c => c.Visible && c != detailsPanel)
                    // Preferred height, not current height: a squeezed row would otherwise lower the minimum further.
                    .Sum(c => c.GetPreferredSize(new Size(_notificationLayout.DisplayRectangle.Width - c.Margin.Horizontal, 0)).Height + c.Margin.Vertical);
                int minimumHeight = Math.Min(maximumHeight, contentHeight + frameHeight);
                MinimumSize = new Size(minimumWidth, minimumHeight);
                Height = Math.Clamp(Height, minimumHeight, maximumHeight);
                if (!_grewToDetails)
                {
                    // Once, open tall enough to show every detail row without a scroll bar.
                    _grewToDetails = true;
                    int detailsHeight = detailsGrid.GetPreferredSize(new Size(detailsPanel.ClientSize.Width, 0)).Height;
                    Height = Math.Clamp(Math.Max(Height, minimumHeight - Font.Height * 3 + detailsHeight), minimumHeight, maximumHeight);
                }
                Location = new Point(Math.Clamp(Left, working.Left, working.Right - Width),
                    Math.Clamp(Top, working.Top, working.Bottom - Height));
            }
            finally { _fittingLayout = false; }
        }

        // The popup appears on top of whatever the user is doing; a click or key press aimed at another window
        // must not land on Allow. Keep the allowing buttons disabled briefly after the popup appears.
        private const int AllowDelayMs = 900;

        private void DelayAllowButtons()
        {
            allowButton.Enabled = false;
            tempAllowButton.Enabled = false;

            _allowDelayTimer?.Dispose();
            _allowDelayTimer = new System.Windows.Forms.Timer
            {
                Interval = AllowDelayMs
            };

            _allowDelayTimer.Tick += (_, _) =>
            {
                _allowDelayTimer?.Stop();
                _allowDelayTimer?.Dispose();
                _allowDelayTimer = null;

                if (Disposing || IsDisposed)
                {
                    return;
                }

                allowButton.Enabled = true;
                tempAllowButton.Enabled = true;
            };

            _allowDelayTimer.Start();
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            DelayAllowButtons();
            ApplyThemeStyles(_isDarkMode);
            try
            {
                if (PendingConnection == null)
                {
                    return;
                }

                string? publisherName = null;
                bool hasInfo = await Task.Run(() => SignatureValidationService.IsSignatureTrusted(PendingConnection.AppPath, out publisherName));
                if (IsDisposed) return;

                if (hasInfo && !string.IsNullOrEmpty(publisherName))
                {
                    if (publisherName.Length > 30)
                    {
                        publisherName = string.Concat(publisherName.AsSpan(0, 30), "...");
                    }
                    trustPublisherCheckBox.Text = $"Trust: {publisherName}";
                    trustPublisherCheckBox.Visible = true;
                }
                else
                {
                    trustPublisherCheckBox.Visible = false;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NotifierForm.OnShown failed to load publisher info: {ex.Message}");
                trustPublisherCheckBox.Visible = false;
            }
        }

        // Window Closing: Save position
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _allowDelayTimer?.Stop();
            _allowDelayTimer?.Dispose();
            _allowDelayTimer = null;

            try
            {
                if (WindowState == FormWindowState.Normal)
                {
                    var settings = new NotifierLayoutSettings
                    {
                        X = Location.X,
                        Y = Location.Y,
                        Width = Size.Width,
                        Height = Size.Height
                    };

                    string json = JsonSerializer.Serialize(settings);
                    File.WriteAllText(_layoutSettingsPath, json);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NotifierForm.OnFormClosing failed to save layout: {ex.Message}");
            }

            base.OnFormClosing(e);
        }

        private void SetupTempAllowMenu()
        {
            tempAllowContextMenu.Items.Add("For 2 minutes").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromMinutes(2));
            tempAllowContextMenu.Items.Add("For 5 minutes").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromMinutes(5));
            tempAllowContextMenu.Items.Add("For 15 minutes").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromMinutes(15));
            tempAllowContextMenu.Items.Add("For 1 hour").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromHours(1));
            tempAllowContextMenu.Items.Add("For 3 hours").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromHours(3));
            tempAllowContextMenu.Items.Add("For 8 hours").Click += (s, e) => SetTemporaryAllow(TimeSpan.FromHours(8));
        }

        private void SetupIgnoreMenu()
        {
            _ignoreMenu = new ContextMenuStrip(components);
            if (RuleChange != null)
            {
                _ignoreMenu.Items.Add("Dismiss this alert").Click += (_, _) => SetIgnore(TimeSpan.Zero);
                _ignoreMenu.Items.Add(new ToolStripSeparator());
            }

            foreach (var (label, duration) in IgnoreDurationOptions.Choices)
            {
                _ignoreMenu.Items.Add(label).Click += (_, _) => SetIgnore(duration);
            }

            _ignoreMenu.Items.Add("Until Minimal Firewall restarts").Click += (_, _) => SetIgnore(TimeSpan.MaxValue);
        }

        private void SetIgnore(TimeSpan duration)
        {
            Result = NotifierResult.Ignore;
            TemporaryDuration = duration;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void SetTemporaryAllow(TimeSpan duration)
        {
            Result = NotifierResult.TemporaryAllow;
            TemporaryDuration = duration;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void AllowButton_Click(object sender, EventArgs e)
        {
            CloseWithAllow(NotifierResult.Allow);
        }

        // Right-click menu on Allow, so the option needs no extra space in the popup layout.
        private void SetupAllowMenu()
        {
            var allowMenu = new ContextMenuStrip(components);
            allowMenu.Items.Add("Allow Local Network Only").Click += (s, e) => CloseWithAllow(NotifierResult.AllowLocalNetwork);
            allowButton.ContextMenuStrip = allowMenu;
            toolTip1.SetToolTip(allowButton, "Right-click to allow the local network only");
        }

        private void CloseWithAllow(NotifierResult result)
        {
            Result = result;
            // Trusting the publisher allows its apps everywhere, which would defeat a local-network-only rule.
            TrustPublisher = result == NotifierResult.Allow && trustPublisherCheckBox.Visible && trustPublisherCheckBox.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void BlockButton_Click(object sender, EventArgs e)
        {
            Result = NotifierResult.Block;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void IgnoreButton_Click(object sender, EventArgs e)
        {
            _ignoreMenu.Show(ignoreButton, new Point(0, ignoreButton.Height));
        }

        private void TempAllowButton_Click(object sender, EventArgs e)
        {
            tempAllowContextMenu.Show(tempAllowButton, new Point(0, tempAllowButton.Height));
        }

        private void CreateWildcardButton_Click(object sender, EventArgs e)
        {
            Result = NotifierResult.CreateWildcard;
            DialogResult = DialogResult.OK;
            Close();
        }

        // Web search on the file name plus its publisher explains what the program does better than local metadata.
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string SearchEngine { get; set; } = "Google";

        public static string BuildSearchUrl(string appPath, string engine)
        {
            string prefix = engine switch
            {
                "Bing" => "https://www.bing.com/search?q=",
                "DuckDuckGo" => "https://duckduckgo.com/?q=",
                _ => "https://www.google.com/search?q="
            };
            string query = $"\"{Path.GetFileName(appPath)}\"";
            try
            {
                if (File.Exists(appPath) && FileVersionInfo.GetVersionInfo(appPath).CompanyName is string company && !string.IsNullOrWhiteSpace(company))
                {
                    query += " " + company.Trim();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WARN] NotifierForm could not read company name: {ex.Message}");
            }
            // Steer results toward pages that explain the program's purpose and whether it is risky.
            query += " what is it used for, is it safe or malware";
            return prefix + Uri.EscapeDataString(query);
        }

        private void SearchOnlineButton_Click(object? sender, EventArgs e)
        {
            if (PendingConnection == null)
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(
                    BuildSearchUrl(
                        PendingConnection.AppPath,
                        SearchEngine))
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"[WARN] NotifierForm could not open the web search: {ex.Message}");

                Messenger.MessageBox(
                    $"Could not open the web search.\r\n\r\n{ex.Message}",
                    "Open link",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error,
                    pIsDarkMode: _isDarkMode);
            }
        }

        private async void CopyDetailsButton_Click(object sender, EventArgs e)
        {
            try
            {
                var details = new System.Text.StringBuilder();

                if (PendingConnection != null)
                {
                    details.AppendLine("Type: Pending Connection");
                    details.AppendLine($"Application: {PendingConnection.FileName}");
                    details.AppendLine($"Direction: {PendingConnection.Direction}");

                    foreach (var (label, value) in BuildConnectionDetails(PendingConnection))
                    {
                        details.AppendLine($"{label}: {value}");
                    }
                }
                else if (RuleChange != null)
                {
                    details.AppendLine("Type: New Rule Detected");
                    details.AppendLine($"Rule Name: {RuleChange.Name}");

                    if (!string.IsNullOrWhiteSpace(RuleChange.ApplicationName))
                    {
                        details.AppendLine($"Path: {RuleChange.ApplicationName}");
                    }

                    if (!string.IsNullOrWhiteSpace(RuleChange.Publisher))
                    {
                        details.AppendLine($"Publisher: {RuleChange.Publisher}");
                    }
                }

                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        Clipboard.SetText(details.ToString());
                        break;
                    }
                    catch (ExternalException) when (attempt < 4)
                    {
                        await Task.Delay(50);
                    }
                }

                copyDetailsButton.Text = "Copied";
                await Task.Delay(2000);

                if (!IsDisposed && IsHandleCreated)
                {
                    copyDetailsButton.Text = "Copy details";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"[WARN] NotifierForm.CopyDetailsButton_Click failed: {ex.Message}");
            }
        }

        public class NotifierLayoutSettings
        {
            public int X { get; set; }
            public int Y { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
        }
    }
}
