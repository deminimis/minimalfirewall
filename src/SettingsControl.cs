using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

using Firewall.Traffic.ViewModels;
using MinimalFirewall.TypedObjects;
using DarkModeForms;
using static DarkModeForms.OSThemeColors;

namespace MinimalFirewall
{
    public partial class SettingsControl : UserControl
    {
        private AppSettings _appSettings = null!;
        private StartupService _startupService = null!;
        private PublisherWhitelistService _whitelistService = null!;
        private FirewallActionsService _actionsService = null!;
        private UserActivityLogger _activityLogger = null!;
        private MainViewModel _mainViewModel = null!;
        private ImageList _appImageList = null!;
        private bool _loadingSettings;
        private bool _serviceChanging;
        private readonly ThemedLabel _serviceStatusLabel = new() { Name = "serviceStatusLabel", AutoSize = true, UseMnemonic = false };
        private readonly ThemedLabel _serviceHelpLabel = new() { Name = "serviceHelpLabel", AutoSize = true, UseMnemonic = false };
        private readonly ThemedButton _installServiceButton = new() { Name = "installServiceButton", Text = "Install service" };
        private readonly ThemedButton _uninstallServiceButton = new() { Name = "uninstallServiceButton", Text = "Uninstall service" };


        public event Action? ThemeChanged;
        public event Action? IconVisibilityChanged;
        public event Func<Task>? DataRefreshRequested;
        public event Action? AutoRefreshTimerChanged;
        public event Action? TrafficMonitorSettingChanged;
        public event Func<bool, Task>? ServiceChangeRequested;

        public SettingsControl()
        {
            InitializeComponent();
            BuildCardLayout();
        }

        #region Card layout
        // The designer places every control at a fixed position in a 680 px column. Re-parent them into
        // titled cards that flow two per row on wide windows and one per row on narrow ones.
        private FlowLayoutPanel? _cardFlow;

        private void BuildCardLayout()
        {
            float dpi = DeviceDpi / 96f;
            int S(int value) => (int)Math.Round(value * dpi);

            Control Row(params Control[] controls)
            {
                var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 0, 0, S(4)) };
                KeepTransparent(row);
                foreach (var control in controls)
                {
                    control.TabIndex = row.Controls.Count;
                    control.Anchor = AnchorStyles.Left;
                    if (control is Button button)
                    {
                        button.AutoSize = true;
                        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                        button.MinimumSize = new Size(S(150), S(30));
                        button.Padding = new Padding(S(8), 0, S(8), 0);
                    }
                    else if (control is Label or CheckBox)
                    {
                        control.AutoSize = true;
                    }
                    control.Margin = new Padding(0, S(4), S(10), S(4));
                    row.Controls.Add(control);
                    if (control is ComboBox combo)
                    {
                        void SizeComboRow() => row.MinimumSize = new Size(0, combo.PreferredHeight + combo.Margin.Vertical);
                        combo.FontChanged += (_, _) => SizeComboRow();
                        SizeComboRow();
                    }
                }
                return row;
            }

            Control Card(string title, params Control[] rows)
            {
                var header = new DarkModeForms.ThemedLabel
                {
                    Text = title,
                    UseMnemonic = false,
                    AutoSize = true,
                    Font = new Font(Font.FontFamily, Font.SizeInPoints * 1.15f, FontStyle.Bold),
                    Margin = new Padding(0, 0, 0, S(8)),
                };
                var body = new FlowLayoutPanel
                {
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = Padding.Empty,
                };
                KeepTransparent(body);
                body.Controls.Add(header);
                body.Controls.AddRange(rows);
                var card = new DarkModeForms.ThemedPanel
                {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Padding = new Padding(S(16), S(12), S(16), S(12)),
                    Margin = new Padding(0, 0, S(16), S(16)),
                };
                // An auto-sized panel ignores Padding for a child at (0,0); place the body inside it explicitly.
                body.Location = new Point(card.Padding.Left, card.Padding.Top);
                card.Controls.Add(body);
                return card;
            }

            DarkModeForms.ThemedLabel Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, S(10), 0, S(2)) };

            label1.Text = "DNS refresh:";
            autoRefreshLabel1.Text = "List refresh:";
            coffeePictureBox.Size = new Size(S(32), S(32));
            coffeePictureBox.SizeMode = PictureBoxSizeMode.Zoom;

            var preferences = Card("Preferences",
                Row(closeToTraySwitch),
                Row(darkModeSwitch, autoThemeSwitch),
                Row(showAppIconsSwitch),
                Row(searchEngineLabel, searchEngineComboBox),
                Row(autoRefreshLabel1, autoRefreshTextBox, autoRefreshLabel2));

            var monitoring = Card("Notifications & monitoring",
                Row(popupsSwitch),
                Row(keepNotificationsOnTopSwitch),
                Row(auditAlertsSwitch),
                Row(trafficMonitorSwitch),
                Row(loggingSwitch));

            var protection = Card("Protection",
                Row(autoAllowWhitelistedPublishersCheck),
                Row(managePublishersButton),
                Row(autoAllowSystemSignedAppsCheck),
                Row(viewTrustedCertsButton),
                Row(excludedFoldersButton),
                Row(label1, dnsRefreshNumericUpDown, themedLabel1));

            _installServiceButton.Click += async (_, _) => await ChangeServiceAsync(true);
            _uninstallServiceButton.Click += async (_, _) => await ChangeServiceAsync(false);
            var service = Card("Background service",
                Row(_serviceStatusLabel),
                Row(_serviceHelpLabel),
                Row(startOnStartupSwitch),
                Row(_installServiceButton, _uninstallServiceButton));
            service.Name = "serviceCard";

            var data = Card("Rules & data",
                Row(importMergeButton, importReplaceButton),
                Row(exportRulesButton, exportDiagnosticButton),
                Row(openAppDataButton));

            var maintenance = Card("Maintenance",
                Row(cleanUpOrphanedRulesButton, openFirewallButton),
                Caption("Cannot be undone"),
                Row(deleteAllRulesButton, revertFirewallButton));

            var about = Card("About",
                Row(versionLabel, checkForUpdatesButton),
                Row(helpLink, forumLink, reportProblemLink),
                Row(coffeePictureBox, coffeeLinkLabel));

            // Controls that only made sense in the fixed layout.
            dividerPanel1.Visible = false;
            dividerPanel2.Visible = false;
            coffeePanel.Visible = false;

            // A setting added to the designer but not listed above would stay hidden behind the cards.
            // Show it in a "More" card instead, keeping controls on the same designer line together.
            var lines = new List<List<Control>>();
            foreach (var control in mainSettingsPanel.Controls.Cast<Control>()
                .Where(c => c != dividerPanel1 && c != dividerPanel2 && c != coffeePanel)
                .OrderBy(c => c.Top).ThenBy(c => c.Left).ToList())
            {
                if (lines.Count > 0 && control.Top - lines[^1][0].Top < control.Height) lines[^1].Add(control);
                else lines.Add([control]);
            }
            var cards = new List<Control> { service, preferences, monitoring, protection, data, maintenance, about };
            if (lines.Count > 0)
            {
                cards.Add(Card("More", [.. lines.Select(line => Row([.. line.OrderBy(c => c.Left)]))]));
            }

            _cardFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(S(16)),
            };
            _cardFlow.Controls.AddRange([.. cards]);
            _cardFlow.Resize += (_, _) => SizeCards();
            mainSettingsPanel.AutoScroll = false;
            mainSettingsPanel.Controls.Add(_cardFlow);
            _cardFlow.BringToFront();
            RefreshServiceStatus();
            SizeCards();
        }

        // The theme pass repaints every panel in the window color; inner layout panels must show the card instead.
        private static void KeepTransparent(Control panel)
        {
            panel.BackColor = Color.Transparent;
            panel.BackColorChanged += (_, _) =>
            {
                if (panel.BackColor != Color.Transparent)
                {
                    panel.BackColor = Color.Transparent;
                }
            };
        }

        private void SizeCards()
        {
            if (_cardFlow == null)
            {
                return;
            }

            float dpi = DeviceDpi / 96f;
            int gap = (int)Math.Round(16 * dpi);
            int available = _cardFlow.ClientSize.Width
                - _cardFlow.Padding.Horizontal
                - SystemInformation.VerticalScrollBarWidth;

            int columns = available >= 2 * (int)Math.Round(380 * dpi) + gap ? 2 : 1;
            int width = Math.Max(
                (int)Math.Round(300 * dpi),
                (available - gap * (columns - 1)) / columns);
            int fullWidth = width * columns + gap * (columns - 1);
            int serviceTextWidth = Math.Max(1, Math.Min(fullWidth - (int)Math.Round(42 * dpi), (int)Math.Round(670 * dpi)));
            _serviceStatusLabel.MaximumSize = new Size(serviceTextWidth, 0);
            _serviceHelpLabel.MaximumSize = new Size(serviceTextWidth, 0);

            _cardFlow.SuspendLayout();

            var cards = _cardFlow.Controls.Cast<Control>().ToArray();
            for (int i = 0; i < cards.Length; i++)
            {
                var card = cards[i];
                int cardWidth = i == 0 ? fullWidth : width;
                int contentWidth = Math.Max(0, cardWidth - card.Padding.Horizontal);

                card.MinimumSize = new Size(cardWidth, 0);
                card.MaximumSize = new Size(cardWidth, 0);

                if (card.Controls.Count > 0)
                {
                    card.Controls[0].MaximumSize = new Size(contentWidth, 0);

                    foreach (Control row in card.Controls[0].Controls)
                    {
                        row.MaximumSize = new Size(contentWidth, 0);
                    }
                }

                _cardFlow.SetFlowBreak(card, i % columns == 0);
            }

            _cardFlow.ResumeLayout(true);
            _cardFlow.PerformLayout();

            int contentHeight = _cardFlow.Padding.Vertical + cards[0].Height + cards[0].Margin.Vertical;

            for (int index = 1; index < cards.Length; index += columns)
            {
                contentHeight += cards
                    .Skip(index)
                    .Take(columns)
                    .Max(card => card.Height + card.Margin.Vertical);
            }

            _cardFlow.AutoScrollMinSize = new Size(0, contentHeight);
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            SizeCards();
        }
        #endregion

        public void Initialize(
            AppSettings appSettings,
            StartupService startupService,
            PublisherWhitelistService whitelistService,
            FirewallActionsService actionsService,
            UserActivityLogger activityLogger,
            MainViewModel mainViewModel,
            ImageList appImageList,
            string version)
        {
            _appSettings = appSettings;
            _startupService = startupService;
            _whitelistService = whitelistService;
            _actionsService = actionsService;
            _activityLogger = activityLogger;
            _mainViewModel = mainViewModel;
            _appImageList = appImageList;

            versionLabel.Text = version;
            loggingSwitch.CheckedChanged += new System.EventHandler(LoggingSwitch_CheckedChanged);

            // Wire live-apply handlers for controls that the Designer does not already wire.
            closeToTraySwitch.CheckedChanged += new System.EventHandler(CloseToTraySwitch_CheckedChanged);
            autoAllowWhitelistedPublishersCheck.CheckedChanged += new System.EventHandler(AutoAllowWhitelistedPublishersCheck_CheckedChanged);
            autoAllowSystemSignedAppsCheck.CheckedChanged += new System.EventHandler(AutoAllowSystemSignedAppsCheck_CheckedChanged);
            auditAlertsSwitch.CheckedChanged += new System.EventHandler(AuditAlertsSwitch_CheckedChanged);
            autoRefreshTextBox.Leave += new System.EventHandler(AutoRefreshTextBox_Leave);

            if (_appImageList != null && _appImageList.Images.ContainsKey("coffee.png"))
            {
                coffeePictureBox.Image = _appImageList.Images["coffee.png"];
            }
        }

        public void ApplyThemeFixes()
        {
            static void StyleButton(Button btn)
            {
                btn.FlatAppearance.BorderSize = 1;
                btn.FlatAppearance.BorderColor = Theme.Colors.ControlDark;
                btn.ForeColor = Theme.Colors.TextActive;
            }

            var buttonsToStyle = new[] {
                deleteAllRulesButton, revertFirewallButton, managePublishersButton,
                openFirewallButton, openAppDataButton, checkForUpdatesButton,
                cleanUpOrphanedRulesButton, exportRulesButton, importMergeButton,
                importReplaceButton, exportDiagnosticButton, viewTrustedCertsButton,
                excludedFoldersButton, _installServiceButton, _uninstallServiceButton
            };

            foreach (var btn in buttonsToStyle)
            {
                StyleButton(btn);
            }

            searchEngineComboBox.FlatStyle = FlatStyle.Flat;
            searchEngineComboBox.BackColor = Theme.Colors.Surface;
            searchEngineComboBox.ForeColor = Theme.Colors.TextActive;

            // Apply theme to dividers
            dividerPanel1.BackColor = Theme.Colors.ControlDark;
            dividerPanel2.BackColor = Theme.Colors.ControlDark;
        }

        public void LoadSettingsToUI()
        {
            if (_appSettings == null)
            {
                return;
            }

            bool wasLoading = _loadingSettings;
            _loadingSettings = true;
            try
            {
                closeToTraySwitch.Checked = _appSettings.CloseToTray;
                try { _appSettings.StartOnSystemStartup = _startupService.IsStartupEnabled; }
                catch (Exception ex) { Debug.WriteLine($"[Startup] Could not read startup registration: {ex.Message}"); }
                startOnStartupSwitch.Checked = _appSettings.StartOnSystemStartup;
                autoThemeSwitch.Checked = _appSettings.Theme == "Auto";
                darkModeSwitch.Checked = _appSettings.Theme == "Dark" || (_appSettings.Theme == "Auto" && Theme.IsSystemDarkMode());
                darkModeSwitch.Enabled = !autoThemeSwitch.Checked;
                popupsSwitch.Checked = _appSettings.IsPopupsEnabled;
                keepNotificationsOnTopSwitch.Checked = _appSettings.KeepNotificationsOnTop;
                loggingSwitch.Checked = _appSettings.IsLoggingEnabled;
                // Service state pushes reload this view; keep an interval the user is still typing (saved on Leave).
                if (!autoRefreshTextBox.Focused) autoRefreshTextBox.Text = _appSettings.AutoRefreshIntervalMinutes.ToString();
                trafficMonitorSwitch.Checked = _appSettings.IsTrafficMonitorEnabled;
                showAppIconsSwitch.Checked = _appSettings.ShowAppIcons;
                autoAllowWhitelistedPublishersCheck.Checked = _appSettings.AutoAllowWhitelistedPublishers;
                autoAllowSystemSignedAppsCheck.Checked = _appSettings.AutoAllowSystemSignedApps;
                auditAlertsSwitch.Checked = _appSettings.AlertOnForeignRules;
                managePublishersButton.Enabled = true;
                dnsRefreshNumericUpDown.Value = Math.Clamp(_appSettings.DnsRefreshIntervalMinutes > 0 ? _appSettings.DnsRefreshIntervalMinutes : 4,
                    dnsRefreshNumericUpDown.Minimum, dnsRefreshNumericUpDown.Maximum);
                searchEngineComboBox.SelectedItem = searchEngineComboBox.Items.Contains(_appSettings.SearchEngine) ? _appSettings.SearchEngine : "Google";
                RefreshServiceStatus();
            }
            finally { _loadingSettings = wasLoading; }
        }

        private void RefreshServiceStatus()
        {
            bool installed = false;
            try
            {
                installed = ServiceInstallation.IsInstalled;
                bool running = installed && ServiceInstallation.IsRunning;
                _serviceStatusLabel.Text = !installed ? "Service not installed"
                    : running ? "Service installed and running" : "Service installed, but not running";
                _serviceHelpLabel.Text = installed
                    ? "Monitors blocked connections and applies wildcard rules when the app is closed."
                    : "Install the service to get notifications and apply wildcard rules when the app is closed. For portable administration, choose Unlock in the tray.";
            }
            catch (Exception ex)
            {
                _serviceStatusLabel.Text = "Service status unavailable: " + ex.Message;
                _serviceHelpLabel.Text = "Service changes require administrator rights. UAC is requested when needed.";
                Debug.WriteLine($"[Service] Status query failed: {ex.Message}");
            }
            _installServiceButton.Text = installed ? "Start or repair service" : "Install service";
            _installServiceButton.Enabled = !_serviceChanging;
            _uninstallServiceButton.Enabled = installed && !_serviceChanging;
        }

        private async Task ChangeServiceAsync(bool install)
        {
            if (_serviceChanging) return;
            if (!install && Messenger.MessageBox(
                "Uninstall Minimal Firewall Service?\n\nExisting Windows Firewall rules and saved data will be kept. Background monitoring and notifications will stop.",
                "Uninstall service", MsgIcon.Warning, MessageBoxButtons.YesNo,
                defaultButton: MessageBoxDefaultButton.Button2, owner: FindForm()) != DialogResult.Yes) return;
            _serviceChanging = true;
            _installServiceButton.Enabled = false;
            _uninstallServiceButton.Enabled = false;
            try
            {
                var change = ServiceChangeRequested ?? throw new InvalidOperationException("Service actions are unavailable in this window.");
                await change(install);
            }
            catch (OperationCanceledException) { }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    Messenger.MessageBox($"Could not change the background service.\n\n{ex.Message}", "Service error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _serviceChanging = false;
                if (!IsDisposed && !Disposing)
                {
                    RefreshServiceStatus();
                    LoadSettingsToUI();
                    SizeCards();
                }
            }
        }

        public void SaveSettingsFromUI()
        {
            if (_appSettings == null || _loadingSettings)
            {
                return;
            }

            _appSettings.CloseToTray = closeToTraySwitch.Checked;
            // Preserve "Auto" theme — the live AutoThemeSwitch_CheckedChanged handler already keeps
            // _appSettings.Theme in sync; this line only runs on form close and must not clobber it.
            _appSettings.Theme = autoThemeSwitch.Checked ? "Auto" : (darkModeSwitch.Checked ? "Dark" : "Light");
            _appSettings.IsPopupsEnabled = popupsSwitch.Checked;
            _appSettings.KeepNotificationsOnTop = keepNotificationsOnTopSwitch.Checked;
            _appSettings.IsLoggingEnabled = loggingSwitch.Checked;

            if (int.TryParse(autoRefreshTextBox.Text, out int val) && val >= 1)
            {
                _appSettings.AutoRefreshIntervalMinutes = val;
            }

            _appSettings.IsTrafficMonitorEnabled = trafficMonitorSwitch.Checked;
            _appSettings.ShowAppIcons = showAppIconsSwitch.Checked;
            _appSettings.AutoAllowWhitelistedPublishers = autoAllowWhitelistedPublishersCheck.Checked;
            _appSettings.AutoAllowSystemSignedApps = autoAllowSystemSignedAppsCheck.Checked;
            _appSettings.AlertOnForeignRules = auditAlertsSwitch.Checked;

            _activityLogger.IsEnabled = _appSettings.IsLoggingEnabled;

            if (!_appSettings.IsTrafficMonitorEnabled)
            {
                _mainViewModel?.TrafficMonitorViewModel?.StopMonitoring();
            }

            IconVisibilityChanged?.Invoke();
            AutoRefreshTimerChanged?.Invoke();
            _appSettings.DnsRefreshIntervalMinutes = (int)dnsRefreshNumericUpDown.Value;
            if (searchEngineComboBox.SelectedItem is string engine) _appSettings.SearchEngine = engine;
            _appSettings.Save();
        }

        public void ApplyTheme(bool _isDark)
        {
            foreach (var link in new[] { helpLink, reportProblemLink, forumLink, coffeeLinkLabel })
            {
                link.LinkColor = Theme.Colors.LinkText;
                link.VisitedLinkColor = Theme.Colors.LinkText;
            }

            if (_appImageList != null && _appImageList.Images.ContainsKey("coffee.png"))
            {
                Image? coffeeImage = _appImageList.Images["coffee.png"];
                if (coffeeImage != null)
                {
                    Image? oldImage = coffeePictureBox.Image;
                    coffeePictureBox.Image = RecolorImage(coffeeImage, Theme.Colors.GraphicAccent);

                    // Only dispose if it's not the original resource from ImageList
                    if (oldImage != null && oldImage != coffeeImage)
                    {
                        oldImage.Dispose();
                    }
                }
            }
        }

        private static Bitmap RecolorImage(Image image, Color color)
        {
            var bmp = new Bitmap(image.Width, image.Height);
            using var g = Graphics.FromImage(bmp);
            float r = color.R / 255f, cg = color.G / 255f, b = color.B / 255f;
            var matrix = new System.Drawing.Imaging.ColorMatrix([
                [0, 0, 0, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, 1, 0],
                [r, cg, b, 0, 1]
            ]);
            using var attr = new System.Drawing.Imaging.ImageAttributes();
            attr.SetColorMatrix(matrix);
            g.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attr);
            return bmp;
        }

        private void AutoThemeSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            darkModeSwitch.Enabled = !autoThemeSwitch.Checked;
            if (_appSettings != null)
            {
                _appSettings.Theme = autoThemeSwitch.Checked ? "Auto" : (darkModeSwitch.Checked ? "Dark" : "Light");
                ThemeChanged?.Invoke();
            }
        }

        private void DarkModeSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            if (_appSettings != null && !autoThemeSwitch.Checked)
            {
                _appSettings.Theme = darkModeSwitch.Checked ? "Dark" : "Light";
                ThemeChanged?.Invoke();
            }
        }

        private void StartOnStartupSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            if (_loadingSettings) return;
            if (_appSettings != null && _startupService != null)
            {
                if (!FirewallRuntime.CanQueueMutation()) { LoadSettingsToUI(); return; }
                try
                {
                    _startupService.SetStartup(startOnStartupSwitch.Checked);
                    _appSettings.StartOnSystemStartup = startOnStartupSwitch.Checked;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { LoadSettingsToUI(); }
                catch (Exception ex)
                {
                    Messenger.MessageBox($"Could not change startup registration.\n\n{ex.Message}", "Startup error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    LoadSettingsToUI();
                }
            }
        }

        private void PopupsSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.IsPopupsEnabled = popupsSwitch.Checked;
        }

        private void KeepNotificationsOnTopSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.KeepNotificationsOnTop = keepNotificationsOnTopSwitch.Checked;
        }

        private void LoggingSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            if (_appSettings != null)
            {
                _appSettings.IsLoggingEnabled = loggingSwitch.Checked;
                _activityLogger.IsEnabled = _appSettings.IsLoggingEnabled;
            }
        }

        private void TrafficMonitorSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            if (_appSettings != null)
            {
                _appSettings.IsTrafficMonitorEnabled = trafficMonitorSwitch.Checked;
                TrafficMonitorSettingChanged?.Invoke();
            }
        }

        private void ShowAppIconsSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            if (_appSettings != null)
            {
                _appSettings.ShowAppIcons = showAppIconsSwitch.Checked;
                IconVisibilityChanged?.Invoke();
            }
        }

        private void CloseToTraySwitch_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.CloseToTray = closeToTraySwitch.Checked;
        }

        private void AutoAllowWhitelistedPublishersCheck_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.AutoAllowWhitelistedPublishers = autoAllowWhitelistedPublishersCheck.Checked;
        }

        private void AutoAllowSystemSignedAppsCheck_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.AutoAllowSystemSignedApps = autoAllowSystemSignedAppsCheck.Checked;
        }


        private void AuditAlertsSwitch_CheckedChanged(object? sender, EventArgs e)
        {
            _appSettings?.AlertOnForeignRules = auditAlertsSwitch.Checked;
        }

        private void AutoRefreshTextBox_Leave(object? sender, EventArgs e)
        {
            if (_appSettings == null)
            {
                return;
            }

            if (int.TryParse(autoRefreshTextBox.Text, out int val) && val >= 1)
            {
                if (val != _appSettings.AutoRefreshIntervalMinutes)
                {
                    _appSettings.AutoRefreshIntervalMinutes = val;
                    AutoRefreshTimerChanged?.Invoke();
                }
            }
            else
            {
                // Invalid input — revert the UI to the stored value.
                autoRefreshTextBox.Text = _appSettings.AutoRefreshIntervalMinutes.ToString();
            }
        }

        private void ManagePublishersButton_Click(object? sender, EventArgs e)
        {
            using var form = new ManagePublishersForm(_whitelistService, _appSettings);
            form.ShowDialog(FindForm());
        }

        private void ViewTrustedCertsButton_Click(object? sender, EventArgs e)
        {
            using var form = new TrustedCertificatesForm(_appSettings);
            form.ShowDialog(FindForm());
        }

        private void ExcludedFoldersButton_Click(object? sender, EventArgs e)
        {
            using var form = new ExcludedFoldersForm(_appSettings);
            form.ShowDialog(FindForm());
        }

        private void OpenFirewallButton_Click(object? sender, EventArgs e)
        {
            string wfPath = Path.Combine(Environment.SystemDirectory, "wf.msc");
            OpenLink(wfPath, "Windows Firewall console");
        }

        private void OpenAppDataButton_Click(object? sender, EventArgs e)
        {
            string standardAppDataPath = ConfigPathManager.GetStandardAppDataDirectory();
            if (!Directory.Exists(standardAppDataPath))
            {
                Directory.CreateDirectory(standardAppDataPath);
            }

            OpenLink(standardAppDataPath, "%AppData% folder");
        }

        private void CheckForUpdatesButton_Click(object? sender, EventArgs e)
        {
            OpenLink("https://github.com/deminimis/minimalfirewall/releases");
        }

        private void LinkLabel_LinkClicked(object? sender, LinkLabelLinkClickedEventArgs e)
        {
            if (sender is not LinkLabel { Tag: string url })
            {
                return;
            }

            OpenLink(url);
        }

        private void CoffeeLink_Click(object? sender, EventArgs e)
        {
            OpenLink("https://www.buymeacoffee.com/deminimis");
        }

        private static void OpenLink(string target, string errorContext = "the link")
        {
            try
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Messenger.MessageBox($"Could not open {errorContext}.\n\nError: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CoffeePictureBox_MouseEnter(object? sender, EventArgs e) { }
        private void CoffeePictureBox_MouseLeave(object? sender, EventArgs e) { }

        private async void DeleteAllRulesButton_Click(object? sender, EventArgs e)
        {
            var result = Messenger.MessageBox("This will permanently delete all firewall rules created by this application. This action cannot be undone. Are you sure you want to continue?",
                "Delete All Rules", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (result == DialogResult.Yes)
            {
                try
                {
                    _actionsService.DeleteallFirewallRules();
                    await (DataRefreshRequested?.Invoke() ?? Task.CompletedTask);
                    Messenger.MessageBox("All Minimal Firewall rules have been deleted.", "Operation Complete", MessageBoxButtons.OK, MessageBoxIcon.None);
                }
                catch (Exception ex)
                {
                    _activityLogger?.LogException("DeleteAllRules", ex);
                    Messenger.MessageBox($"Failed to delete rules: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async void RevertFirewallButton_Click(object? sender, EventArgs e)
        {
            var result = Messenger.MessageBox("WARNING: This will reset your ENTIRE Windows Firewall configuration to its default state. " +
                "All custom rules, including those not created by this application, will be deleted. This action is irreversible.\n\n" +
                "Are you absolutely sure you want to continue?",
                "Revert Windows Firewall Confirmation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (result == DialogResult.Yes)
            {
                try
                {
                    AdminTaskService.ResetFirewall();
                    await (DataRefreshRequested?.Invoke() ?? Task.CompletedTask);
                    Messenger.MessageBox("Windows Firewall has been reset to its default settings. It is recommended to restart the application.",
                        "Operation Complete", MessageBoxButtons.OK, MessageBoxIcon.None);
                }
                catch (Exception ex)
                {
                    _activityLogger?.LogException("RevertFirewall", ex);
                    Messenger.MessageBox($"Failed to reset firewall: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async void CleanUpOrphanedRulesButton_Click(
    object? sender,
    EventArgs e)
        {
            var result = Messenger.MessageBox(
                "This will:\n\n" +
                "1. Delete Minimal Firewall rules whose application " +
                "no longer exists.\n" +
                "2. Remove exact duplicate Minimal Firewall rules, " +
                "keeping one copy.\n\n" +
                "Rules are considered duplicates only when every " +
                "firewall setting matches, ignoring letter casing.\n\n" +
                "Continue?",
                "Clean Up Rules",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (result != DialogResult.Yes)
            {
                return;
            }

            try
            {
                await _mainViewModel.CleanUpOrphanedRulesAsync();

                await (DataRefreshRequested?.Invoke()
                       ?? Task.CompletedTask);
            }
            catch (Exception ex)
            {
                _activityLogger?.LogException(
                    "CleanOrphanedAndDuplicateRules",
                    ex);

                Messenger.MessageBox(
                    $"Failed to clean rules: {ex.Message}",
                    "Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private async void ExportRulesButton_Click(object? sender, EventArgs e)
        {
            using var saveDialog = new SaveFileDialog
            {
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                Title = "Export Minimal Firewall Rules",
                FileName = $"mfw_rules_backup_{DateTime.Now:yyyyMMdd}.json"
            };

            if (saveDialog.ShowDialog() == DialogResult.OK)
            {
                try
                {
                    string jsonContent = await _actionsService.ExportallFirewallRulesAsync();
                    await File.WriteAllTextAsync(saveDialog.FileName, jsonContent);
                    Messenger.MessageBox("All rules have been successfully exported.", "Export Complete", MessageBoxButtons.OK, MsgIcon.Success);
                }
                catch (Exception ex)
                {
                    Messenger.MessageBox($"An error occurred during export: {ex.Message}", "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async Task ProcessRuleImportAsync(bool replace)
        {
            using var openDialog = new OpenFileDialog
            {
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                Title = replace ? "Import and Replace Rules" : "Import and Add Rules"
            };

            if (openDialog.ShowDialog() == DialogResult.OK)
            {
                try
                {
                    string jsonContent = await File.ReadAllTextAsync(openDialog.FileName);
                    await _actionsService.ImportRulesAsync(jsonContent, replace);
                }
                catch (Exception ex)
                {
                    Messenger.MessageBox($"An error occurred during import: {ex.Message}", "Import Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                string successMsg = replace ? "Minimal Firewall rules have been replaced." : "The rules have been imported.";
                Messenger.MessageBox(successMsg, "Import Complete", MessageBoxButtons.OK, MsgIcon.Success);
                try
                {
                    await (DataRefreshRequested?.Invoke() ?? Task.CompletedTask);
                }
                catch (Exception ex)
                {
                    _activityLogger.LogException("Refresh after rule import", ex);
                }
            }
        }

        private async void ImportMergeButton_Click(object? sender, EventArgs e)
        {
            await ProcessRuleImportAsync(replace: false);
        }

        private async void ImportReplaceButton_Click(object? sender, EventArgs e)
        {
            var confirmResult = Messenger.MessageBox(
                "Replace your current Minimal Firewall rules with the rules in a backup file?",
                "Confirm Replace", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (confirmResult == DialogResult.Yes)
            {
                await ProcessRuleImportAsync(replace: true);
            }
        }

        private static async Task<string> ReadLastNLinesAsync(string filePath, int n)
        {
            if (!File.Exists(filePath))
            {
                return $"{Path.GetFileName(filePath)} not found.";
            }

            try
            {
                var lineQueue = new Queue<string>(n);

                using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fileStream))
                {
                    string? line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        if (lineQueue.Count >= n)
                        {
                            lineQueue.Dequeue();
                        }
                        lineQueue.Enqueue(line);
                    }
                }
                return string.Join(Environment.NewLine, lineQueue);
            }
            catch (Exception ex)
            {
                return $"Error reading {Path.GetFileName(filePath)}: {ex.Message}";
            }
        }

        private async void ExportDiagnosticButton_Click(object? sender, EventArgs e)
        {
            using var saveDialog = new SaveFileDialog
            {
                Filter = "Zip files (*.zip)|*.zip",
                Title = "Export Diagnostic Package",
                FileName = $"mfw_diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
            };

            if (saveDialog.ShowDialog() == DialogResult.OK)
            {
                string zipPath = saveDialog.FileName;
                var statusForm = new StatusForm("Gathering diagnostic data...", _appSettings);
                statusForm.Show(FindForm());
                Application.DoEvents();

                try
                {
                    if (File.Exists(zipPath))
                    {
                        File.Delete(zipPath);
                    }

                    using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                    {
                        statusForm.UpdateStatus("Adding configuration files...");
                        var configFiles = new List<string>
                        {
                            "settings.json",
                            "wildcard_rules.json",
                            "trusted_publishers.json",
                            "foreign_rules_baseline.json",
                            "temporary_rules.json",
                            "uwp_apps.json"
                        };

                        foreach (var fileName in configFiles)
                        {
                            string filePath = ConfigPathManager.GetConfigPath(fileName);

                            if (File.Exists(filePath))
                            {
                                archive.CreateEntryFromFile(filePath, fileName);
                            }
                        }
                        statusForm.UpdateProgress(20);

                        statusForm.UpdateStatus("Adding debug log...");
                        string debugLogPath = ConfigPathManager.GetConfigPath("debug_log.txt");
                        string logContent = await ReadLastNLinesAsync(debugLogPath, 1500);

                        var logEntry = archive.CreateEntry("debug_log_last1500.txt");
                        using (var writer = new StreamWriter(logEntry.Open()))
                        {
                            await writer.WriteAsync(logContent);
                        }
                        statusForm.UpdateProgress(40);

                        statusForm.UpdateStatus("Exporting current rules...");
                        string rulesJson = await _actionsService.ExportallFirewallRulesAsync();
                        var rulesEntry = archive.CreateEntry("current_mfw_rules.json");
                        using (var writer = new StreamWriter(rulesEntry.Open()))
                        {
                            await writer.WriteAsync(rulesJson);
                        }
                        statusForm.UpdateProgress(60);

                        statusForm.UpdateStatus("Gathering system info...");
                        var sysInfo = new StringBuilder();
                        sysInfo.AppendLine($"OS Version: {Environment.OSVersion}");
                        sysInfo.AppendLine($".NET Runtime: {RuntimeInformation.FrameworkDescription}");
                        sysInfo.AppendLine($"App Version: {Assembly.GetExecutingAssembly().GetName()?.Version}");
                        sysInfo.AppendLine($"Timestamp: {DateTime.Now}");

                        var sysInfoEntry = archive.CreateEntry("system_info.txt");
                        using (var writer = new StreamWriter(sysInfoEntry.Open()))
                        {
                            await writer.WriteAsync(sysInfo.ToString());
                        }
                        statusForm.UpdateProgress(80);
                    }

                    statusForm.UpdateStatus("Finalizing package...");
                    statusForm.UpdateProgress(100);
                    statusForm.Close();
                    Messenger.MessageBox($"Diagnostic package exported successfully to:\n{zipPath}", "Export Complete", MessageBoxButtons.OK, MsgIcon.Success);
                }
                catch (Exception ex)
                {
                    statusForm?.Close();
                    _activityLogger.LogException("ExportDiagnosticPackage", ex);
                    Messenger.MessageBox($"An error occurred while exporting diagnostics:\n{ex.Message}", "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void DnsRefreshNumericUpDown_ValueChanged(
            object sender,
            EventArgs e)
        {
            if (_loadingSettings) return;
            int value = (int)dnsRefreshNumericUpDown.Value;

            if (_appSettings != null &&
                value != _appSettings.DnsRefreshIntervalMinutes)
            {
                _appSettings.DnsRefreshIntervalMinutes = value;
                _appSettings.QueueSave();
            }
        }

        private void SearchEngineComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (!_loadingSettings && _appSettings != null &&
                searchEngineComboBox.SelectedItem is string engine)
            {
                _appSettings.SearchEngine = engine;
            }
        }

        private void Label1_Click(object sender, EventArgs e)
        {

        }
    }
}
