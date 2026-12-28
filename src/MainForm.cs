using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarkModeForms;
using Firewall.Traffic.ViewModels;
using MinimalFirewall;
using MinimalFirewall.Groups;
using MinimalFirewall.TypedObjects;
using NetFwTypeLib;
using static DarkModeForms.OSThemeColors;

namespace MinimalFirewall
{
    public partial class MainForm : Form
    {
        #region Fields
        private FirewallDataService _dataService = null!;
        private FirewallActionsService _actionsService = null!;
        private FirewallEventListenerService _eventListenerService = null!;
        private FirewallSentryService _firewallSentryService = null!;
        private FirewallRuleService _firewallRuleService = null!;
        private UserActivityLogger _activityLogger = null!;
        private WildcardRuleService _wildcardRuleService = null!;
        private RuleTimestampService _ruleTimestampService = null!;
        private readonly AppSettings _appSettings = null!;
        private StartupService _startupService = null!;
        private FirewallGroupManager _groupManager = null!;
        private IconService _iconService = null!;
        private PublisherWhitelistService _whitelistService = null!;
        private BackgroundFirewallTaskService _backgroundTaskService = null!;
        private MainViewModel _mainViewModel = null!;
        private readonly Queue<PendingConnectionViewModel> _popupQueue = [];
        private volatile bool _isPopupVisible = false;
        private PendingConnectionViewModel? _wildcardPopupConnection;
        private readonly System.Threading.Lock _popupLock = new();

        private readonly Queue<FirewallRuleChange> _rulePopupQueue = new();
        private readonly Dictionary<string, DateTime> _ignoredRulePopups = new(StringComparer.OrdinalIgnoreCase);
        private volatile bool _isRulePopupVisible = false;
        private System.Threading.Timer? _autoRefreshTimer;
        private readonly Dictionary<string, System.Threading.Timer> _tabUnloadTimers = [];
        private Image? _lockedGreenIcon;
        private Image? _unlockedWhiteIcon;
        private Image? _refreshWhiteIcon;
        private ToolStripMenuItem? lockdownTrayMenuItem;
        private ToolStripMenuItem? blockAllTrayMenuItem;
        private ToolStripMenuItem? allowAllOutboundTrayMenuItem;
        private Icon? _defaultTrayIcon;
        private Icon? _unlockedTrayIcon;
        private Icon? _alertTrayIcon;
        private TaskCompletionSource? _refreshCompletion;
        private bool IsRefreshingData => _refreshCompletion != null;
        private bool _isInitializing = true;
        private CancellationToken? _windowRulesLoad;
        private bool IsLoadingWindowRules => _windowRulesLoad is { IsCancellationRequested: false };
        private bool _isSentryServiceStarted = false;
        private readonly bool _startMinimized;
        private long _serviceRevision = -1;
        private Guid _serviceInstance;
        private long _serviceRulesRevision = -1;
        private bool _changingService;
        private StatusForm? _auditStatusForm = null;
        private CancellationTokenSource? _scanCts = null;
        private System.Windows.Forms.Timer? _trayBlinkTimer;
        private System.Windows.Forms.Timer? _fadeTimer;
        private bool _trayBlinkState = false;
        // What the lockdown button last showed. A click acts on this state, not on one the user has not seen yet.
        private bool? _shownLockdown;
        private const int BaseMainTabItemWidth = 44;
        private const int BaseMainTabItemHeight = 172;
        private volatile bool _isWindowsShuttingDown;
        #endregion

        #region Native Methods
        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyIcon(IntPtr handle);
        #endregion

        #region Constructor and Initialization
        public MainForm(bool startMinimized = false)
        {
            _startMinimized = startMinimized;
            InitializeComponent();

            // UI Initialization
            Opacity = 0;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            Text = "Minimal Firewall";

            ApplyMainTabDpiLayout();

            // Configuration & Theme
            ConfigPathManager.EnsureStorageDirectoryExists();
            _appSettings = AppSettings.Load();
            _appSettings.PropertyChanged += AppSettings_PropertyChanged;
            

            InitializeServices();

            // Event Subscriptions
            _backgroundTaskService.QueueCountChanged += OnQueueCountChanged;
            _backgroundTaskService.WildcardRulesChanged += OnWildcardRulesChanged;
            _mainViewModel.PendingConnections.CollectionChanged += PendingConnections_CollectionChanged;
            _mainViewModel.PopupRequired += OnPopupRequired;
            _mainViewModel.RulePopupRequired += OnRulePopupRequired;
            _mainViewModel.DashboardActionProcessed += OnDashboardActionProcessed;
            _mainViewModel.SystemChangesUpdated +=
                OnSystemChangesUpdated;

            settingsControl1.ThemeChanged += UpdateThemeAndColors;
            settingsControl1.IconVisibilityChanged += UpdateIconColumnVisibility;
            settingsControl1.DataRefreshRequested += async () => await ForceDataRefreshAsync(true);
            settingsControl1.AutoRefreshTimerChanged += SetupAutoRefreshTimer;
            settingsControl1.TrafficMonitorSettingChanged += OnTrafficMonitorSettingChanged;
            rulesControl1.DataRefreshRequested += async () => await ForceDataRefreshAsync(false, false);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            SetupTrayIcon();
            FirewallRuntime.UnlockRequested = () =>
            {
                if (InvokeRequired) return (bool)Invoke(RequestUnlock);
                return RequestUnlock();
            };
            settingsControl1.ServiceChangeRequested += ChangeServiceAsync;
            _backgroundTaskService.OperationFailed += message => SafeInvoke(() =>
                notifyIcon.ShowBalloonTip(5000, "Operation failed", message, ToolTipIcon.Error));
            _appSettings.PolicyChangeRequested = ChangeMachinePolicy;
            if (FirewallRuntime.Client is { } client)
            {
                client.StateChanged += state => SafeInvoke(() => ApplyServiceState(state));
                client.ConnectionChanged += status => SafeInvoke(() => Text = "Minimal Firewall — " + status);
            }
            // The tray item and tooltip only exist now; reflect a Block All left on by a previous session.
            UpdateBlockAllTrayState();

            lockdownButton.BringToFront();
            rescanButton.BringToFront();

            _trayBlinkTimer = new System.Windows.Forms.Timer { Interval = 500 };
            _trayBlinkTimer.Tick += TrayBlinkTimer_Tick;
        }

        private void InitializeServices()
        {
            _startupService = new StartupService();
            _groupManager = new FirewallGroupManager();
            _iconService = new IconService { ImageList = appIconList };
            _whitelistService = new PublisherWhitelistService();
            _firewallRuleService = new FirewallRuleService();
            _activityLogger = new UserActivityLogger { IsEnabled = _appSettings.IsLoggingEnabled };
            _wildcardRuleService = new WildcardRuleService();
            _ruleTimestampService = new RuleTimestampService();

            var uwpService = new UwpService(_firewallRuleService);
            _dataService = new FirewallDataService(_firewallRuleService, _wildcardRuleService, uwpService, _ruleTimestampService);
            _firewallSentryService = new FirewallSentryService(_firewallRuleService, _appSettings);
            var trafficMonitorViewModel = new TrafficMonitorViewModel();

            _eventListenerService = new FirewallEventListenerService(_dataService, _wildcardRuleService, () => MainViewModel.IsLockedDown, msg => _activityLogger.LogDebug(msg), _appSettings, _whitelistService);

            _actionsService = new FirewallActionsService(_firewallRuleService, _activityLogger, _eventListenerService, _firewallSentryService, _whitelistService, _wildcardRuleService, _dataService);
            _eventListenerService.ActionsService = _actionsService;

            _backgroundTaskService = new BackgroundFirewallTaskService(_actionsService, _activityLogger, _wildcardRuleService, _dataService);
            _actionsService.BackgroundTaskService = _backgroundTaskService;
            _eventListenerService.BackgroundTaskService = _backgroundTaskService;

            _mainViewModel = new MainViewModel(_firewallRuleService, _wildcardRuleService, _backgroundTaskService, _dataService, _firewallSentryService, trafficMonitorViewModel, _eventListenerService, _appSettings, _activityLogger, _actionsService);

            // Initialize UI Controls with Services
            dashboardControl1.Initialize(_mainViewModel, _appSettings, _iconService, _wildcardRuleService, _actionsService, _backgroundTaskService);
            rulesControl1.Initialize(_mainViewModel, _actionsService, _wildcardRuleService, _backgroundTaskService, _iconService, _appSettings, appIconList);
            applicationsControl1.Initialize(
                _mainViewModel,
                _appSettings,
                _iconService,
                _actionsService,
                _backgroundTaskService);
            wildcardRulesControl1.Initialize(_wildcardRuleService, _backgroundTaskService, _appSettings);
            auditControl1.Initialize(_mainViewModel, _firewallSentryService, _appSettings);
            groupsControl1.Initialize(
                _groupManager,
                _backgroundTaskService,
                _appSettings);
            liveConnectionsControl1.Initialize(_mainViewModel.TrafficMonitorViewModel, _appSettings, _iconService, _backgroundTaskService, _actionsService);

            settingsControl1.Initialize(_appSettings, _startupService, _whitelistService, _actionsService, _activityLogger, _mainViewModel, appImageList, "Version " + Assembly.GetExecutingAssembly().GetName()?.Version?.ToString(3));
        }

        private bool RequestUnlock()
        {
            if (_changingService) return false;
            if (Messenger.MessageBox("Unlock Minimal Firewall with administrator privileges?\n\nIt restarts, then you can repeat the action.", "Unlock", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;
            try
            {
                Program.Relaunch(elevated: true, tray: !Visible);
                Application.Exit();
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
        }

        private bool ChangeMachinePolicy(string name, object? value)
        {
            if (_changingService) return false;
            if (FirewallRuntime.IsPolicyOwner) return true;
            if (!FirewallRuntime.UsesService) { RequestUnlock(); return false; }
            try
            {
                var result = FirewallRuntime.Client!.Execute(new ServiceRequest
                {
                    Operation = ServiceOperation.SetPolicy, Text = name,
                    Payload = System.Text.Json.JsonSerializer.SerializeToElement(value)
                });
                FirewallRuntime.Client.NotifyState(result.State);
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex) { Messenger.MessageBox(ex.Message, "Policy change failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            BeginInvoke(new Action(settingsControl1.LoadSettingsToUI));
            return false;
        }

        private void ApplyServiceState(ServiceState state)
        {
            if (_changingService || !FirewallRuntime.Client!.IsCurrentInstance(state)) return;
            if (state.InstanceId != _serviceInstance)
            {
                _serviceInstance = state.InstanceId;
                _serviceRevision = -1;
                _serviceRulesRevision = -1;
            }
            if (state.Revision < _serviceRevision) return;
            _serviceRevision = state.Revision;
            _appSettings.ApplyMachinePolicy(state.Policy);
            _mainViewModel.ApplyServiceState(state);
            settingsControl1.LoadSettingsToUI();
            UpdateTrayStatus();
            Text = state.DroppedNotifications == 0 ? "Minimal Firewall — service connected" :
                $"Minimal Firewall — service connected ({state.DroppedNotifications} notifications evicted)";
            if (state.RulesRevision != _serviceRulesRevision)
            {
                _serviceRulesRevision = state.RulesRevision;
                UpdateBlockAllTrayState();
                _dataService.InvalidateRuleCache();
                if (Visible && mainTabControl.SelectedTab?.Name is "rulesTabPage" or "applicationsTabPage")
                    _ = ForceDataRefreshAsync(false, false);
                else if (Visible && mainTabControl.SelectedTab?.Name == "systemChangesTabPage")
                    _ = ScanForSystemChangesAsync(false);
            }
        }

        private async Task ChangeServiceAsync(bool install)
        {
            if (_changingService) return;
            if (!install && !ConfirmLockdownWithoutPopups("uninstalling the service")) return;
            _changingService = true;
            Enabled = false;
            notifyIcon.ContextMenuStrip!.Enabled = false;
            bool stoppedPortable = false;
            bool success = false;
            try
            {
                if (FirewallRuntime.IsPolicyOwner)
                {
                    _appSettings.Save();
                    stoppedPortable = true;
                    await _mainViewModel.StopAutomationAsync();
                    _mainViewModel.Dispose();
                    _firewallSentryService.Stop();
                    _eventListenerService.Stop();
                    await _backgroundTaskService.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    _backgroundTaskService.Dispose();
                    _actionsService.Dispose();
                    Program.ReleasePolicyOwnership();
                }
                using var installer = new ServiceClient();
                if (install) ConfigPathManager.MigrateUserPreferences(ConfigPathManager.GetLegacyConfigDirectory());
                await installer.ExecuteAsync(new()
                {
                    Operation = install ? ServiceOperation.Install : ServiceOperation.Uninstall,
                    Text = ConfigPathManager.GetLegacyConfigDirectory()
                });
                success = true;
            }
            catch (Exception ex) when (stoppedPortable)
            {
                // This window restarts below, so Settings cannot report the failure afterwards.
                Messenger.MessageBox($"Could not change the background service.\n\n{ex.Message}\n\nMinimal Firewall will restart.",
                    "Service error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (success || stoppedPortable)
                {
                    Program.Relaunch(elevated: false, tray: !Visible);
                    Application.Exit();
                }
                _changingService = false;
                Enabled = true;
                notifyIcon.ContextMenuStrip!.Enabled = true;
            }
        }

        private void OnQueueCountChanged(int count)
        {
            SafeInvoke(() =>
            {
                if (count == 0)
                {
                    _mainViewModel.ClearRulesCache();
                }
            });
        }

        private void OnWildcardRulesChanged()
        {
            SafeInvoke(() => wildcardRulesControl1.LoadRules());
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            UpdateThemeAndColors();
            ApplyLastWindowState();
        }
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopFadeTimer();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;

            _appSettings?.PropertyChanged -= AppSettings_PropertyChanged;

            _cachedArrowPen?.Dispose();
            base.OnFormClosed(e);
        }

        private void SystemEvents_UserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (e.Category == Microsoft.Win32.UserPreferenceCategory.General && _appSettings.Theme == "Auto")
            {
                SafeInvoke(() => UpdateThemeAndColors());
            }
        }


        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            rescanButton.BackColor = Color.Transparent;
            lockdownButton.BackColor = Color.Transparent;
            lockdownButton.Paint += OwnerDrawnButton_Paint;
            rescanButton.Paint += OwnerDrawnButton_Paint;
            SetupAppIcons();
            if (!_startMinimized)
            {
                ShowInTaskbar = true;

                _fadeTimer?.Dispose();
                _fadeTimer = new System.Windows.Forms.Timer
                {
                    Interval = 20
                };
                _fadeTimer.Tick += FadeTimer_Tick;
                _fadeTimer.Start();

                Activate();
            }
            else
            {
                Hide();
                _ = PrepareForTrayAsync();
            }

            if (FirewallRuntime.IsPolicyOwner)
            {
            _actionsService.CleanupTemporaryRulesOnStartup();
            if (!_actionsService.RepairLegacyUwpRulesOnStartup())
            {
                notifyIcon?.ShowBalloonTip(5000, "UWP firewall rules",
                    "Some older UWP rules could not be repaired. Review them in Windows Firewall.", ToolTipIcon.Warning);
            }
            if (_appSettings.StartOnSystemStartup)
            {
                _startupService.VerifyAndCorrectStartupTaskPath();
            }
            if (MainViewModel.IsLockedDown)
            {
                _eventListenerService.EnableAuditing();
                _eventListenerService.Start();

                await Task.Run(() => _actionsService.ManageWslRules(true));

                if (!AdminTaskService.IsWfpConnectionAuditPolicyEnabled())
                {
                    _activityLogger.LogDebug("[Startup] Lockdown is on but WFP audit policy is not enabled. Connection popups will not work until this is resolved.");
                    MessageBox.Show(this,
                        "Lockdown Mode is active, but Windows Security Auditing could not be verified as enabled.\n\n" +
                        "Blocked-connection popups and the dashboard will not work until this is resolved.\n\n" +
                        "Potential Causes:\n" +
                        "1. A local or domain Group Policy is preventing audit subcategory changes.\n" +
                        "2. Other security software is blocking this action.\n\n" +
                        "Existing firewall rules will continue to apply normally.",
                        "Audit Policy Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            else
            {
                _eventListenerService.DisableAuditing();
            }

            UpdateTrayStatus();

            _actionsService.LockdownGuard.Restored += message => SafeInvoke(() =>
            {
                UpdateTrayStatus();
                notifyIcon?.ShowBalloonTip(
                    5000,
                    "Secure Profile",
                    message,
                    ToolTipIcon.Warning);
            });

            _actionsService.LockdownGuard.Start(MainViewModel.IsLockedDown);

            await Task.Run(_actionsService.ReenablefirewallRules);
            }
            else
            {
                Text = FirewallRuntime.UsesService ? "Minimal Firewall — connecting to service" : "Minimal Firewall — read-only (Unlock or install service)";
                FirewallRuntime.Client?.Start();
                if (!FirewallRuntime.UsesService && MainViewModel.IsLockedDown)
                {
                    notifyIcon?.ShowBalloonTip(5000, "Lockdown Mode is on",
                        "Blocked programs get no popup in read-only mode. Choose Unlock in the tray menu.", ToolTipIcon.Warning);
                }
            }

            string versionInfo = "Version " + Assembly.GetExecutingAssembly().GetName()?.Version?.ToString(3);
            _activityLogger.LogDebug("Application Started: " + versionInfo);
            settingsControl1.LoadSettingsToUI();
            SetupAutoRefreshTimer();
            UpdateIconColumnVisibility();
            _isInitializing = false;
            if (Visible)
            {
                await RefreshWindowDataAsync();
            }
        }

        private void FadeTimer_Tick(object? sender, EventArgs e)
        {
            if (Disposing || IsDisposed)
            {
                StopFadeTimer();
                return;
            }

            Opacity = Math.Min(1.0, Opacity + 0.1);

            if (Opacity >= 1.0)
            {
                StopFadeTimer();
            }
        }

        private void StopFadeTimer()
        {
            _fadeTimer?.Stop();
            _fadeTimer?.Dispose();
            _fadeTimer = null;
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            ApplyMainTabDpiLayout(e.DeviceDpiNew / 96f);
            LayoutButtons();
        }

        private void ApplyMainTabDpiLayout()
        {
            using var g = CreateGraphics();
            ApplyMainTabDpiLayout(g.DpiY / 96f);
        }

        private void ApplyMainTabDpiLayout(float dpiScale)
        {
            mainTabControl.ItemSize = new Size(
                (int)Math.Round(BaseMainTabItemWidth * dpiScale),
                (int)Math.Round(BaseMainTabItemHeight * dpiScale));
            mainTabControl.Invalidate();
        }

        private void LayoutButtons()
        {
            if (lockdownButton == null || rescanButton == null)
            {
                return;
            }

            lockdownButton.Text = string.Empty;
            rescanButton.Text = string.Empty;
            lockdownButton.AutoSize = false;
            rescanButton.AutoSize = false;

            using var g = CreateGraphics();
            float dpiScale = g.DpiY / 96f;
            int scaledSize = (int)(44 * dpiScale);

            lockdownButton.Size = new Size(scaledSize, scaledSize);
            rescanButton.Size = new Size(scaledSize, scaledSize);

            // Consistent 8px spacing between buttons
            int rescanX = (int)(16 * dpiScale);
            int lockdownX = rescanX + scaledSize + (int)(8 * dpiScale);

            rescanButton.Left = rescanX;
            lockdownButton.Left = lockdownX;

            // Align bottom with same margin
            int bottomMargin = (int)(8 * dpiScale);
            rescanButton.Top = ClientSize.Height - scaledSize - bottomMargin;
            lockdownButton.Top = rescanButton.Top;
        }

        private static Icon CreateRecoloredIcon(Icon originalIcon, Color color)
        {
            using var bmp = originalIcon.ToBitmap();
            using var recoloredImage = RecolorImage(bmp, color);
            IntPtr hIcon = ((Bitmap)recoloredImage).GetHicon();
            try
            {
                using var newIcon = Icon.FromHandle(hIcon);
                return (Icon)newIcon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private void SetupAppIcons()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var stream = assembly.GetManifestResourceStream("MinimalFirewall.logo.ico"))
            {
                if (stream != null)
                {
                    var icon = new Icon(stream);
                    Icon = icon;
                    _defaultTrayIcon = icon;
                    _unlockedTrayIcon = CreateRecoloredIcon(icon, Color.Red);
                    _alertTrayIcon = CreateRecoloredIcon(icon, Color.Orange);
                    notifyIcon?.Icon = MainViewModel.IsLockedDown ?
                                          _defaultTrayIcon : _unlockedTrayIcon;
                }
            }

            appImageList.ImageSize = new Size(32, 32);
            mainTabControl.ImageList = appImageList;

            Image? lockedIcon = appImageList.Images["locked.png"];
            if (lockedIcon != null)
            {
                _lockedGreenIcon = RecolorImage(lockedIcon, Theme.Colors.Success);
            }

            Image? unlockedIcon = appImageList.Images["unlocked.png"];
            if (unlockedIcon != null)
            {
                _unlockedWhiteIcon = RecolorImage(unlockedIcon, Color.White);
            }
            Image? refreshIcon = appImageList.Images["refresh.png"];
            if (refreshIcon != null)
            {
                _refreshWhiteIcon = RecolorImage(refreshIcon, Color.White);
            }

            LayoutButtons();

            lockdownButton.Image = null;
            rescanButton.Image = null;
            using var pngStream = assembly.GetManifestResourceStream("MinimalFirewall.logo.png");
            if (pngStream != null)
            {
                logoPictureBox.Image = Image.FromStream(pngStream);
            }
        }
        #endregion

        #region Settings and Theme

        private Pen? _cachedArrowPen;

        private void UpdateThemeAndColors()
        {
            SuspendLayout();
            bool isAuto = _appSettings.Theme == "Auto";
            bool isDark = IsDarkModeEnabled;

            Theme.Colors = Theme.GetSystemColors(isDark ? 0 : 1);
            Theme.ApplyTitleBarTheme(Handle, isAuto ? Theme.DisplayMode.SystemDefault : (isDark ? Theme.DisplayMode.DarkMode : Theme.DisplayMode.ClearMode));
            BackColor = Theme.Colors.Background;
            ForeColor = Theme.Colors.TextInactive;

            _cachedArrowPen?.Dispose();
            _cachedArrowPen = new Pen(Theme.Colors.GraphicAccent, 2.5f) { EndCap = LineCap.ArrowAnchor };

            // Force update themed controls
            RefreshAllThemedControls(this);

            rulesControl1.ApplyThemeFixes();
            applicationsControl1.ApplyThemeFixes();
            auditControl1.ApplyThemeFixes();
            settingsControl1.ApplyTheme(isDark);
            settingsControl1.ApplyThemeFixes();

            rescanButton.Invalidate();
            UpdateTrayStatus();
            ResumeLayout(true);
            Refresh();
            lockdownButton.FlatAppearance.BorderColor = BackColor;
            rescanButton.FlatAppearance.BorderColor = BackColor;
            lockdownButton.BringToFront();
            rescanButton.BringToFront();
        }

        internal static void RefreshAllThemedControls(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                if (control is ThemedButton btn) btn.ApplyTheme();
                else if (control is ThemedLabel lbl) lbl.ApplyTheme();
                else if (control is ThemedPanel pnl) pnl.ApplyTheme();
                else if (control is ThemedDataGridView dgv) dgv.ApplyTheme();
                else if (control is ThemedTabControl tab) tab.Invalidate();
                // Fallback for native controls 
                else if (control is TextBox or RichTextBox or ComboBox or NumericUpDown)
                {
                    control.BackColor = Theme.Colors.Surface;
                    control.ForeColor = Theme.Colors.TextActive;
                    if (control is TextBox tb) tb.BorderStyle = BorderStyle.FixedSingle;
                    if (control is RichTextBox rtb) rtb.BorderStyle = BorderStyle.None;
                }
                else if (control is CheckBox or RadioButton)
                {
                    control.ForeColor = Theme.Colors.TextActive;
                }
                else if (control is UserControl or TabPage or SplitContainer or SplitterPanel or Panel or FlowLayoutPanel or TableLayoutPanel)
                {
                    control.BackColor = Theme.Colors.Background;
                    control.ForeColor = Theme.Colors.TextInactive;
                }

                // Recursively check children
                if (control.HasChildren)
                {
                    RefreshAllThemedControls(control);
                }
            }
        }

        private void UpdateIconColumnVisibility()
        {
            rulesControl1.UpdateIconColumnVisibility();
            if (!_isInitializing && Visible && mainTabControl.SelectedTab == applicationsTabPage)
            {
                applicationsControl1.RefreshApplications();
            }
            dashboardControl1.SetIconColumnVisibility(_appSettings.ShowAppIcons);
            liveConnectionsControl1.UpdateIconColumnVisibility();
        }
        #endregion

        #region Core Logic and Backend Event Handlers
        private void PendingConnections_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            SafeInvoke(() =>
            {
                if (_mainViewModel.PendingConnections.Count > 0 && MainViewModel.IsLockedDown)
                {
                    if (_trayBlinkTimer == null)
                    {
                        _trayBlinkTimer = new System.Windows.Forms.Timer { Interval = 500 };
                        _trayBlinkTimer.Tick += TrayBlinkTimer_Tick;
                    }
                    if (!_trayBlinkTimer.Enabled)
                    {
                        _trayBlinkTimer.Start();
                    }
                }
                else
                {
                    if (_trayBlinkTimer != null && _trayBlinkTimer.Enabled)
                    {
                        _trayBlinkTimer.Stop();
                        UpdateTrayStatus();
                        // Reverts to the static correct icon
                    }
                }
            });
        }

        private void TrayBlinkTimer_Tick(object? sender, EventArgs e)
        {
            if (notifyIcon != null)
            {
                _trayBlinkState = !_trayBlinkState;
                // alternate icons to flash; the red icon means that Lockdown is off
                notifyIcon.Icon = _trayBlinkState ? _alertTrayIcon : _defaultTrayIcon;
            }
        }

        private void UpdateTrayStatus()
        {
            bool locked = MainViewModel.IsLockedDown;
            logoPictureBox.Visible = !locked;
            dashboardControl1.Visible = locked;

            lockdownButton.Invalidate();

            // flash based on status
            if (!locked && _trayBlinkTimer != null && _trayBlinkTimer.Enabled)
            {
                _trayBlinkTimer.Stop();
            }
            else if (locked && _mainViewModel.PendingConnections.Count > 0)
            {
                if (_trayBlinkTimer == null)
                {
                    _trayBlinkTimer = new System.Windows.Forms.Timer { Interval = 500 };
                    _trayBlinkTimer.Tick += TrayBlinkTimer_Tick;
                }
                if (!_trayBlinkTimer.Enabled)
                {
                    _trayBlinkTimer.Start();
                }
            }

            if (notifyIcon != null)
            {
                if (locked)
                {
                    notifyIcon.Icon = _defaultTrayIcon;
                }
                else if (_appSettings.AlertOnForeignRules && _mainViewModel.UnseenSystemChangesCount > 0)
                {
                    notifyIcon.Icon = _alertTrayIcon;
                }
                else
                {
                    notifyIcon.Icon = _unlockedTrayIcon;
                }
            }
        }

        private void OnSystemChangesUpdated()
        {
            UpdateUiWithChangesCount();
        }

        private void UpdateUiWithChangesCount()
        {
            SafeInvoke(() =>
            {
                if (_appSettings.AlertOnForeignRules && _mainViewModel.UnseenSystemChangesCount > 0)
                {
                    systemChangesTabPage.Text = $"Audit ({_mainViewModel.UnseenSystemChangesCount})";
                }
                else
                {
                    systemChangesTabPage.Text = "Audit";
                }
                UpdateTrayStatus();
            });
        }

        private void AppSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AppSettings.IsPopupsEnabled) && !_appSettings.IsPopupsEnabled)
            {
                SafeInvoke(DismissAllPopups);
            }

            if (e.PropertyName == nameof(AppSettings.KeepNotificationsOnTop))
            {
                SafeInvoke(() =>
                {
                    foreach (var notifier in Application.OpenForms.OfType<NotifierForm>())
                    {
                        notifier.TopMost = _appSettings.KeepNotificationsOnTop;
                    }
                });
            }

            if (e.PropertyName == nameof(AppSettings.DnsRefreshIntervalMinutes))
            {
                _mainViewModel?.UpdateDnsTimerInterval();
            }
        }

        private void OnPopupRequired(PendingConnectionViewModel pending)
        {
            SafeInvoke(() =>
            {
                if (!_appSettings.IsPopupsEnabled)
                {
                    return;
                }

                lock (_popupLock)
                {
                    bool alreadyQueued = _popupQueue.Any(p =>
                        string.Equals(
                            p.AppPath,
                            pending.AppPath,
                            StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(
                            p.Direction,
                            pending.Direction,
                            StringComparison.OrdinalIgnoreCase));

                    if (alreadyQueued)
                    {
                        _activityLogger.LogDebug(
                            $"Ignoring duplicate pending connection for " +
                            $"{pending.AppPath} (in popup queue).");

                        return;
                    }

                    _popupQueue.Enqueue(pending);
                }

                BeginInvoke(new Action(ProcessNextPopup));
            });
        }

        private void OnRulePopupRequired(FirewallRuleChange rule)
        {
            SafeInvoke(() =>
            {
                if (_appSettings.IsPopupsEnabled)
                {
                    lock (_popupLock)
                    {
                        _rulePopupQueue.Enqueue(rule);
                    }
                    BeginInvoke(new Action(ProcessNextRulePopup));
                }
            });
        }

        private void ProcessNextRulePopup()
        {
            lock (_popupLock)
            {
                if (!_appSettings.IsPopupsEnabled)
                {
                    _rulePopupQueue.Clear();
                    _isRulePopupVisible = false;
                    return;
                }

                if (_isRulePopupVisible)
                {
                    return;
                }

                while (_rulePopupQueue.TryDequeue(out var rule))
                {
                    if (_ignoredRulePopups.TryGetValue(RulePopupKey(rule), out DateTime deadline) &&
                        deadline > DateTime.UtcNow)
                    {
                        continue;
                    }

                    _isRulePopupVisible = true;
                    var notifier = new NotifierForm(rule, IsDarkModeEnabled);
                    notifier.FormClosed += RuleNotifier_FormClosed;
                    notifier.TopMost = _appSettings.KeepNotificationsOnTop;
                    notifier.Show();
                    break;
                }
            }
        }

        private static string RulePopupKey(FirewallRuleChange rule) =>
            $"{rule.ApplicationName}\0{rule.Name}";

        private void RuleNotifier_FormClosed(object? sender, FormClosedEventArgs e)
        {
            try
            {
                if (sender is not NotifierForm notifier)
                {
                    return;
                }

                notifier.FormClosed -= RuleNotifier_FormClosed;

                if (IsDisposed || Disposing)
                {
                    return;
                }

                var rule = notifier.RuleChange;
                var result = notifier.Result;

                if (rule != null)
                {
                    if (result == NotifierForm.NotifierResult.Allow)
                    {
                        // User chose to Allow (Keep it enabled)
                        _mainViewModel.EnableForeignRule(rule);
                    }
                    else if (result == NotifierForm.NotifierResult.Block)
                    {
                        // User chose to Block: Disable for history and prevent app from recreating. 
                        _mainViewModel.DisableForeignRule(rule);
                    }
                    else if (result == NotifierForm.NotifierResult.Ignore && notifier.TemporaryDuration > TimeSpan.Zero)
                    {
                        DateTime now = DateTime.UtcNow;
                        foreach (var expired in _ignoredRulePopups.Where(entry => entry.Value <= now).ToList())
                        {
                            _ignoredRulePopups.Remove(expired.Key);
                        }

                        _ignoredRulePopups[RulePopupKey(rule)] = notifier.TemporaryDuration == TimeSpan.MaxValue
                            ? DateTime.MaxValue
                            : now.Add(notifier.TemporaryDuration);
                    }
                }

                lock (_popupLock)
                {
                    _isRulePopupVisible = false;
                }
                BeginInvoke(new Action(ProcessNextRulePopup));
            }
            catch (Exception ex)
            {
                _activityLogger.LogException("RuleNotifier_FormClosed", ex);
            }
            finally
            {
                if (sender is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        private void ProcessNextPopup()
        {
            lock (_popupLock)
            {
                if (!_appSettings.IsPopupsEnabled)
                {
                    _popupQueue.Clear();
                    _isPopupVisible = false;
                    return;
                }

                if (_isPopupVisible)
                {
                    return;
                }

                while (_popupQueue.TryDequeue(out var pending))
                {
                    if (_eventListenerService.ShouldIgnoreNotification(pending.AppPath))
                    {
                        _mainViewModel.PendingConnections.Remove(pending);
                        _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                        continue;
                    }

                    _isPopupVisible = true;
                    var notifier = new NotifierForm(pending, IsDarkModeEnabled);
                    notifier.SearchEngine = _appSettings.SearchEngine;
                    notifier.FormClosed += Notifier_FormClosed;
                    notifier.TopMost = _appSettings.KeepNotificationsOnTop;
                    notifier.Show();
                    break;
                }
            }
        }

        private void Notifier_FormClosed(object? sender, FormClosedEventArgs e)
        {
            try
            {
                if (sender is not NotifierForm notifier)
                {
                    return;
                }

                notifier.FormClosed -= Notifier_FormClosed;

                if (IsDisposed || Disposing)
                {
                    return;
                }

                var pending = notifier.PendingConnection;
                var result = notifier.Result;

                if (pending == null)
                {
                    return;
                }

                if (!FirewallRuntime.UsesService) _mainViewModel.PendingConnections.Remove(pending);
                if (result == NotifierForm.NotifierResult.CreateWildcard)
                {
                    _wildcardPopupConnection = pending;
                    BeginInvoke(new Action(async () => await ProcessWildcardPopupAsync(pending)));
                    return;
                }

                if (!FirewallRuntime.UsesService && result == NotifierForm.NotifierResult.Ignore && notifier.TemporaryDuration > TimeSpan.Zero)
                {
                    // Publish the snooze before the next queued popup can be shown.
                    _actionsService.ProcessPendingConnection(pending, "Ignore", notifier.TemporaryDuration);
                }
                else if (result != NotifierForm.NotifierResult.Dismiss)
                {
                    var payload = new ProcessPendingConnectionPayload
                    {
                        PendingConnection = pending,
                        Decision = result.ToString(),
                        Duration = result is NotifierForm.NotifierResult.TemporaryAllow or NotifierForm.NotifierResult.Ignore ? notifier.TemporaryDuration : default,
                        TrustPublisher = notifier.TrustPublisher
                    };
                    _backgroundTaskService.EnqueueTask(new FirewallTask(FirewallTaskType.ProcessPendingConnection, payload));
                }
                ContinuePopupQueue();
            }
            catch (Exception ex)
            {
                _activityLogger.LogException("Notifier_FormClosed", ex);
            }
            finally
            {
                if (sender is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        private async Task ProcessWildcardPopupAsync(PendingConnectionViewModel pending)
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            if (_wildcardPopupConnection != pending)
            {
                _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                return;
            }

            try
            {
                using var wildcardDialog = new WildcardCreatorForm(_wildcardRuleService, pending.AppPath, _appSettings);
                if (wildcardDialog.ShowDialog(this) != DialogResult.OK)
                {
                    _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                    return;
                }

                var newRule = wildcardDialog.NewRule;
                // Never turn the wildcard into a plain Allow decision: that would drop its protocol, port and address limits.
                if (!await _mainViewModel.CreateWildcardRuleAsync(pending, newRule))
                {
                    _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                    if (!IsDisposed && !Disposing && !FirewallRuntime.IsRestartingElevated)
                    {
                        MessageBox.Show(this, "Could not save or apply the wildcard rule.", "Wildcard rule not applied",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                _eventListenerService.ClearPendingNotification(pending.AppPath, pending.Direction);
                _activityLogger.LogException("ProcessWildcardPopupAsync", ex);
            }
            finally
            {
                if (_wildcardPopupConnection == pending)
                {
                    _wildcardPopupConnection = null;
                    if (!IsDisposed && !Disposing)
                    {
                        ContinuePopupQueue();
                    }
                }
            }
        }

        private void ContinuePopupQueue()
        {
            lock (_popupLock)
            {
                _isPopupVisible = false;
            }
            BeginInvoke(new Action(ProcessNextPopup));
        }

        private void OnDashboardActionProcessed(PendingConnectionViewModel processedConnection, bool dismissOnly)
        {
            SafeInvoke(() =>
            {
                NotifierForm? notifierToClose = null;
                lock (_popupLock)
                {
                    var newQueue = new Queue<PendingConnectionViewModel>(
                        _popupQueue.Where(p =>
                            !(string.Equals(p.AppPath, processedConnection?.AppPath, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(p.Direction, processedConnection?.Direction, StringComparison.OrdinalIgnoreCase))
                        )
                    );
                    _popupQueue.Clear();
                    foreach (var item in newQueue)
                    {
                        _popupQueue.Enqueue(item);
                    }

                    if (_isPopupVisible)
                    {
                        var activeNotifier = Application.OpenForms.OfType<NotifierForm>().FirstOrDefault(n => n.PendingConnection != null);
                        if (activeNotifier != null)
                        {
                            var pendingInPopup = activeNotifier.PendingConnection;
                            if (string.Equals(pendingInPopup?.AppPath, processedConnection?.AppPath, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(pendingInPopup?.Direction, processedConnection?.Direction, StringComparison.OrdinalIgnoreCase))
                            {
                                notifierToClose = activeNotifier;
                            }
                        }
                    }
                }

                if (notifierToClose != null)
                {
                    if (processedConnection.ServiceEventId != Guid.Empty)
                    {
                        notifierToClose.FormClosed -= Notifier_FormClosed;
                        _isPopupVisible = false;
                    }
                    notifierToClose.Result = dismissOnly ? NotifierForm.NotifierResult.Dismiss : NotifierForm.NotifierResult.Ignore;
                    notifierToClose.Close();
                    if (processedConnection.ServiceEventId != Guid.Empty) BeginInvoke(new Action(ProcessNextPopup));
                }
            });
        }
        #endregion

        #region System Tray & Lifecycle
        private void SetupTrayIcon()
        {
            lockdownTrayMenuItem = new ToolStripMenuItem(
                "Toggle Lockdown",
                null,
                ToggleLockdownTrayMenuItem_Click);

            allowAllOutboundTrayMenuItem = new ToolStripMenuItem(
                "Allow All Outbound for 5 Minutes",
                null,
                AllowAllOutboundTrayMenuItem_Click);

            var contextMenu = new ContextMenuStrip();
            contextMenu.Items.Add(lockdownTrayMenuItem);
            blockAllTrayMenuItem = new ToolStripMenuItem("Block All Traffic", null, BlockAllTrayMenuItem_Click);
            contextMenu.Items.Add(blockAllTrayMenuItem);
            contextMenu.Items.Add(allowAllOutboundTrayMenuItem);
            if (!FirewallRuntime.IsElevated)
                contextMenu.Items.Add(new ToolStripMenuItem("Unlock…", null, (_, _) => RequestUnlock()));
            contextMenu.Items.Add(new ToolStripSeparator());
            contextMenu.Items.Add(
                new ToolStripMenuItem("Show", null, ShowWindow));
            contextMenu.Items.Add(
                new ToolStripMenuItem("Exit", null, ExitApplication));

            contextMenu.Opening += TrayContextMenu_Opening;

            notifyIcon = new NotifyIcon(components)
            {
                Icon = Icon,
                Text = "Minimal Firewall",
                Visible = true,
                ContextMenuStrip = contextMenu
            };

            notifyIcon.DoubleClick += ShowWindow;
        }

        private void ToggleLockdownTrayMenuItem_Click(
            object? sender,
            EventArgs e)
        {
            if (_mainViewModel.ToggleLockdownMode())
            {
                UpdateTrayStatus();
            }
        }

        // For installers and updaters: the temporary rule removes itself, so lockdown comes back on its own.
        private void AllowAllOutboundTrayMenuItem_Click(
            object? sender,
            EventArgs e)
        {
            if (!MainViewModel.IsLockedDown)
            {
                MessageBox.Show(
                    this,
                    "Lockdown is already disabled, so outbound traffic is not " +
                    "being blocked by the default outbound policy.",
                    "Allow All Outbound",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);

                return;
            }

            _actionsService.CreateTemporaryAllowAllOutbound(
                TimeSpan.FromMinutes(5));
        }

        private void TrayContextMenu_Opening(
            object? sender,
            System.ComponentModel.CancelEventArgs e)
        {
            bool lockedDown = MainViewModel.IsLockedDown;

            if (lockdownTrayMenuItem != null)
            {
                lockdownTrayMenuItem.Text =
                    lockedDown ? "Disable Lockdown" : "Enable Lockdown";
            }

            if (allowAllOutboundTrayMenuItem != null)
            {
                allowAllOutboundTrayMenuItem.Enabled = lockedDown;
                allowAllOutboundTrayMenuItem.ToolTipText = lockedDown
                    ? "Temporarily allows outbound traffic while leaving " +
                      "explicit block rules in effect."
                    : "Lockdown is already disabled.";
            }

            UpdateBlockAllTrayState();
        }

        private void BlockAllTrayMenuItem_Click(object? sender, EventArgs e)
        {
            _actionsService.SetBlockAllTraffic(!_actionsService.IsBlockAllTrafficEnabled());
            UpdateBlockAllTrayState();
        }

        // Reads the live rule state so the tray stays correct after a restart or an external change.
        private void UpdateBlockAllTrayState()
        {
            bool active = _actionsService.IsBlockAllTrafficEnabled();
            blockAllTrayMenuItem?.Checked = active;
            notifyIcon?.Text = active ? "Minimal Firewall - All traffic blocked" : "Minimal Firewall";
        }

        private void SetupAutoRefreshTimer()
        {
            _autoRefreshTimer?.Dispose();
            _autoRefreshTimer = null;

            if (_appSettings.AutoRefreshIntervalMinutes <= 0)
            {
                return;
            }

            var interval =
                TimeSpan.FromMinutes(_appSettings.AutoRefreshIntervalMinutes);

            _autoRefreshTimer = new System.Threading.Timer(_ =>
            {
                BeginInvokeIfAlive(new Action(async () =>
                {
                    try
                    {
                        if (Visible &&
                            mainTabControl.SelectedTab?.Name is
                                "rulesTabPage" or "applicationsTabPage")
                        {
                            await ForceDataRefreshAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        _activityLogger.LogException("AutoRefresh", ex);
                    }
                }));
            }, null, interval, interval);

            _activityLogger.LogDebug(
                $"Auto-refresh timer set to " +
                $"{_appSettings.AutoRefreshIntervalMinutes} minutes.");
        }

        private void ApplyLastWindowState()
        {
            if (_appSettings.WindowSize.Width > 0 && _appSettings.WindowSize.Height > 0)
            {
                Size = _appSettings.WindowSize;
            }

            bool isVisible = Screen.AllScreens.Any(screen => screen.WorkingArea.Contains(_appSettings.WindowLocation));

            if (isVisible)
            {
                Location = _appSettings.WindowLocation;
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
            }

            var savedState = (FormWindowState)_appSettings.WindowState;
            if (savedState == FormWindowState.Minimized)
            {
                savedState = FormWindowState.Normal;
            }

            WindowState = savedState;
        }

        private async void ShowWindow(object? sender, EventArgs e)
        {
            bool restoring = !Visible || WindowState == FormWindowState.Minimized;
            Opacity = 1;
            ShowInTaskbar = true;

            ApplyLastWindowState();
            Show();
            Activate();
            if (MainViewModel.IsLockedDown)
            {
                _eventListenerService.Start();
            }
            if (_isSentryServiceStarted)
            {
                _firewallSentryService.Start();
            }

            SetupAutoRefreshTimer();
            if (restoring && !_isInitializing)
            {
                await RefreshWindowDataAsync();
            }
        }

        private void ExitApplication(object? sender, EventArgs e)
        {
            if (ConfirmLockdownWithoutPopups("closing Minimal Firewall")) Application.Exit();
        }

        // Lockdown lives in Windows Firewall, so it keeps blocking when nothing is left to show popups.
        private bool ConfirmLockdownWithoutPopups(string action)
        {
            if (!MainViewModel.IsLockedDown) return true;
            var answer = Messenger.MessageBox(
                "Lockdown Mode is on and stays on after " + action + ". Programs without an Allow rule will be blocked without a popup.\n\n" +
                "Turn Lockdown Mode off first?",
                "Lockdown Mode is on", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                defaultButton: MessageBoxDefaultButton.Button3);
            if (answer != DialogResult.Yes) return answer == DialogResult.No;
            // The state may have changed while the question was open.
            if (!MainViewModel.IsLockedDown) return true;
            bool changed = _mainViewModel.ToggleLockdownMode();
            UpdateTrayStatus();
            return changed;
        }

        private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
        {
            // Never interrupt or delay a Windows shutdown
            if (e.CloseReason == CloseReason.WindowsShutDown)
            {
                _isWindowsShuttingDown = true;
                e.Cancel = false;
                return;
            }

            if (_changingService && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            bool isNormal = WindowState == FormWindowState.Normal;
            _appSettings.WindowLocation = isNormal ? Location : RestoreBounds.Location;
            _appSettings.WindowSize = isNormal ? Size : RestoreBounds.Size;
            _appSettings.WindowState = WindowState == FormWindowState.Maximized
                ? (int)FormWindowState.Maximized
                : (int)FormWindowState.Normal;

            settingsControl1.SaveSettingsFromUI();

            if (_appSettings.CloseToTray &&
                e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                notifyIcon?.Visible = true;
                _ = PrepareForTrayAsync();
                return;
            }

            if (e.CloseReason == CloseReason.UserClosing && !ConfirmLockdownWithoutPopups("closing Minimal Firewall"))
            {
                e.Cancel = true;
                return;
            }

            _autoRefreshTimer?.Dispose();
            _autoRefreshTimer = null;
            _scanCts?.Cancel();

            foreach (var timer in _tabUnloadTimers.Values)
            {
                timer.Dispose();
            }

            _tabUnloadTimers.Clear();

            _mainViewModel.PendingConnections.CollectionChanged -= PendingConnections_CollectionChanged;
            _mainViewModel.PopupRequired -= OnPopupRequired;
            _mainViewModel.RulePopupRequired -= OnRulePopupRequired;
            _mainViewModel.DashboardActionProcessed -= OnDashboardActionProcessed;
            _mainViewModel.SystemChangesUpdated -= OnSystemChangesUpdated;
            _backgroundTaskService.QueueCountChanged -= OnQueueCountChanged;
            _backgroundTaskService.WildcardRulesChanged -= OnWildcardRulesChanged;

            Application.Exit();
        }


        private async void OnTrafficMonitorSettingChanged()
        {
            liveConnectionsControl1.UpdateEnabledState();
            if (_appSettings.IsTrafficMonitorEnabled && mainTabControl.SelectedTab == liveConnectionsTabPage)
            {
                await LoadLiveConnectionsAsync();
            }
        }

        public async Task PrepareForTrayAsync()
        {
            _scanCts?.Cancel();
            _firewallSentryService.Stop();
            _mainViewModel.TrafficMonitorViewModel.StopMonitoring();
            _autoRefreshTimer?.Dispose();
            _autoRefreshTimer = null;

            _mainViewModel.ClearRulesData();
            if (!FirewallRuntime.UsesService)
            {
                foreach (var pending in _mainViewModel.PendingConnections.ToList())
                {
                    _eventListenerService.ClearPendingNotification(
                        pending.AppPath,
                        pending.Direction);
                }

                _mainViewModel.PendingConnections.Clear();
            }
            _mainViewModel.SystemChanges.Clear();
            auditControl1.ApplySearchFilter();
            groupsControl1.ClearGroups();
            wildcardRulesControl1.ClearRules();

            _dataService.ClearCaches();
            _iconService.ClearCache();
            await Task.Run(() => CollectMemory("Tray hide", trimWorkingSet: true));
        }
        #endregion

        #region Tab Loading and Filtering
        private async Task DisplayCurrentTabData(bool useLoadedRules = false)
        {
            if (mainTabControl is null)
            {
                return;
            }

            var selectedTab = mainTabControl.SelectedTab;
            if (selectedTab == null)
            {
                return;
            }

            SuspendLayout();
            if (selectedTab != liveConnectionsTabPage)
            {
                liveConnectionsControl1.OnTabDeselected();
            }

            try
            {
                switch (selectedTab.Name)
                {
                    case "dashboardTabPage":
                        break;
                    case "rulesTabPage":
                        if (useLoadedRules)
                        {
                            await rulesControl1.OnTabSelectedAsync();
                        }
                        else
                        {
                            await ForceDataRefreshAsync(true);
                        }
                        break;
                    case "applicationsTabPage":
                        // A successfully loaded snapshot can also be empty.
                        if (useLoadedRules || _mainViewModel.ApplicationRules.Count > 0)
                        {
                            applicationsControl1.RefreshApplications();
                        }
                        else
                        {
                            await ForceDataRefreshAsync(false);
                        }
                        break;
                    case "wildcardRulesTabPage":
                        wildcardRulesControl1.LoadRules();
                        break;
                    case "systemChangesTabPage":
                        if (!_isSentryServiceStarted)
                        {
                            _firewallSentryService.Start();
                            _isSentryServiceStarted = true;
                        }
                        auditControl1.ApplySearchFilter();
                        await ScanForSystemChangesAsync(true);
                        break;
                    case "groupsTabPage":
                        await groupsControl1.OnTabSelectedAsync();
                        break;
                    case "liveConnectionsTabPage":
                        liveConnectionsControl1.UpdateEnabledState();
                        await LoadLiveConnectionsAsync();
                        break;
                }
            }
            catch (OperationCanceledException) { }
            finally { ResumeLayout(true); }
        }

        public async Task ForceDataRefreshAsync(bool forceUwpScan = false, bool showStatus = true, StatusForm? statusFormInstance = null)
        {
            if (IsRefreshingData || IsLoadingWindowRules)
            {
                return;
            }

            var token = ResetScanToken();

            StatusForm? statusForm = null;
            try
            {
                _refreshCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                statusForm = statusFormInstance;
                if (showStatus && statusForm == null && Visible)
                {
                    statusForm = new StatusForm("Scanning firewall rules...", _appSettings);
                    statusForm.Show(this);
                }

                var progress = new Progress<int>(p => statusForm?.UpdateProgress(p));
                UpdateUIForRefresh();
                _iconService.ClearCache();

                await _mainViewModel.RefreshRulesDataAsync(token, progress);

                if (Visible && mainTabControl.SelectedTab == rulesTabPage)
                {
                    await rulesControl1.OnTabSelectedAsync();
                }
                else if (Visible && mainTabControl.SelectedTab == applicationsTabPage)
                {
                    applicationsControl1.RefreshApplications();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                CollectMemory("Canceled rule refresh");
            }
            finally
            {
                if (statusForm != null && statusFormInstance == null && !statusForm.IsDisposed)
                {
                    statusForm.Close();
                }
                CompleteDataRefresh();
            }
        }


        private async Task RefreshWindowDataAsync()
        {
            if (mainTabControl.SelectedTab == systemChangesTabPage)
            {
                // Audit refreshes its own baseline and should not also enumerate the rules grid's data.
                await DisplayCurrentTabData();
                return;
            }

            var token = ResetScanToken();
            _windowRulesLoad = token;
            try
            {
                await _mainViewModel.RefreshRulesDataAsync(token);
                if (_refreshCompletion is { } previousRefresh)
                {
                    await previousRefresh.Task.WaitAsync(token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                if (_windowRulesLoad == token)
                {
                    _windowRulesLoad = null;
                }
            }

            if (!token.IsCancellationRequested && Visible && !IsDisposed)
            {
                await DisplayCurrentTabData(useLoadedRules: true);
            }
        }

        private void UpdateUIForRefresh()
        {
            SafeInvoke(() =>
            {
                rescanButton.Text = "Refreshing...";
                rescanButton.Enabled = false;
                lockdownButton.Enabled = false;
            });
        }

        private void CompleteDataRefresh()
        {
            var completion = _refreshCompletion;
            _refreshCompletion = null;
            completion?.SetResult();
            SafeInvoke(() =>
            {
                rescanButton.Text = "";
                rescanButton.Enabled = true;
                lockdownButton.Enabled = true;
            });
        }

        private async Task ScanForSystemChangesAsync(bool showStatusWindow = false, IProgress<int>? progress = null, CancellationToken token = default)
        {
            if (token == default)
            {
                token = ResetScanToken();
            }

            StatusForm? statusForm = null;
            try
            {
                if (showStatusWindow && Visible && _auditStatusForm == null)
                {
                    var scanStatus = new StatusForm("Scanning for system changes...", _appSettings);
                    statusForm = _auditStatusForm = scanStatus;
                    progress = new Progress<int>(p =>
                    {
                        if (!scanStatus.IsDisposed) scanStatus.UpdateProgress(p);
                    });
                    scanStatus.Show(this);
                }
                await _mainViewModel.ScanForSystemChangesAsync(token, progress);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || Disposing || IsDisposed)
            {
                // A newer scan or shutdown superseded this request. Keep the last successful result.
            }
            catch (Exception ex)
            {
                _activityLogger.LogException("Audit refresh", ex);
                if (!Disposing && !IsDisposed && !token.IsCancellationRequested)
                    auditControl1.ShowRefreshError(ex.Message);
            }
            finally
            {
                if (token.IsCancellationRequested)
                {
                    CollectMemory("Canceled Audit view scan");
                }
                if (statusForm?.IsDisposed == false)
                {
                    statusForm.Close();
                }

                if (_auditStatusForm == statusForm)
                {
                    _auditStatusForm = null;
                }
            }
        }

        private async Task LoadLiveConnectionsAsync(StatusForm? statusFormInstance = null)
        {
            if (!_appSettings.IsTrafficMonitorEnabled)
            {
                _mainViewModel.TrafficMonitorViewModel.StopMonitoring();
                liveConnectionsControl1.UpdateLiveConnectionsView();
                return;
            }

            if (IsRefreshingData || IsLoadingWindowRules)
            {
                return;
            }

            var token = ResetScanToken();

            StatusForm? statusForm = null;
            try
            {
                _refreshCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                statusForm = statusFormInstance;
                if (statusForm == null && Visible)
                {
                    statusForm = new StatusForm("Scanning live connections...", _appSettings);
                    statusForm.Show(this);
                }

                var progress = new Progress<int>(p => statusForm?.UpdateProgress(p));
                UpdateUIForRefresh();

                await _mainViewModel.RefreshLiveConnectionsAsync(token, progress);
                liveConnectionsControl1.UpdateLiveConnectionsView();
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (statusForm != null && statusFormInstance == null && !statusForm.IsDisposed)
                {
                    statusForm.Close();
                }
                CompleteDataRefresh();
            }
        }
        #endregion

        #region UI Event Handlers
        private async void MainTabControl_SelectedIndexChanged(object? sender, EventArgs e)
        {
            var selectedTab = mainTabControl.SelectedTab;
            if (selectedTab == null)
            {
                return;
            }

            if (_tabUnloadTimers.TryGetValue(selectedTab.Name, out var timer))
            {
                timer.Dispose();
                _tabUnloadTimers.Remove(selectedTab.Name);
            }

            if (Visible && !_isInitializing && !IsLoadingWindowRules)
            {
                await DisplayCurrentTabData();
            }
        }

        private void MainTabControl_Deselecting(object sender, TabControlCancelEventArgs e)
        {
            if (e.TabPage == null)
            {
                return;
            }

            if (!IsLoadingWindowRules)
            {
                _scanCts?.Cancel();
            }

            string[] tabsToUnload = ["rulesTabPage", "systemChangesTabPage", "groupsTabPage", "liveConnectionsTabPage", "wildcardRulesTabPage"];
            if (tabsToUnload.Contains(e.TabPage.Name))
            {
                if (_tabUnloadTimers.TryGetValue(e.TabPage.Name, out var existingTimer))
                {
                    existingTimer.Dispose();
                }

                var timer = new System.Threading.Timer(UnloadTabData, e.TabPage.Name, 30000, Timeout.Infinite);
                _tabUnloadTimers[e.TabPage.Name] = timer;
            }
        }

        private void UnloadTabData(object? state)
        {
            if (state is not string tabName)
            {
                return;
            }

            BeginInvokeIfAlive(new Action(() =>
            {
                if (mainTabControl.SelectedTab != null && mainTabControl.SelectedTab.Name == tabName)
                {
                    return;
                }

                switch (tabName)
                {
                    case "rulesTabPage":
                        if (mainTabControl.SelectedTab == applicationsTabPage) break;
                        _mainViewModel.ClearRulesData();
                        break;
                    case "wildcardRulesTabPage":
                        wildcardRulesControl1.ClearRules();
                        break;
                    case "systemChangesTabPage":
                        if (_auditStatusForm?.IsDisposed == false)
                        {
                            _auditStatusForm?.Close();
                        }

                        _auditStatusForm = null;
                        _mainViewModel.SystemChanges.Clear();
                        auditControl1.ApplySearchFilter();
                        UpdateUiWithChangesCount();
                        _firewallSentryService.Stop();
                        _isSentryServiceStarted = false;
                        break;
                    case "groupsTabPage":
                        groupsControl1.ClearGroups();
                        break;
                    case "liveConnectionsTabPage":
                        liveConnectionsControl1.OnTabDeselected();
                        break;
                }

                if (_tabUnloadTimers.TryGetValue(tabName, out var timer))
                {
                    timer.Dispose();
                    _tabUnloadTimers.Remove(tabName);
                }
            }));
        }

        // Called from thread-pool timers: the form may be closing or already disposed.
        private void BeginInvokeIfAlive(Action action)
        {
            if (_isWindowsShuttingDown || Disposing || IsDisposed || !IsHandleCreated)
            {
                return;
            }

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_isWindowsShuttingDown || Disposing || IsDisposed || !IsHandleCreated)
                    {
                        return;
                    }

                    action();
                }));
            }
            catch (InvalidOperationException)
            {
                // Handle destroyed between the check and the call (includes ObjectDisposedException).
            }
        }


        private async void RescanButton_Click(object? sender, EventArgs e)
        {
            if (_isInitializing || IsLoadingWindowRules)
            {
                return;
            }

            if (mainTabControl.SelectedTab != null)
            {
                _activityLogger.LogDebug($"Rescan triggered for tab: {mainTabControl.SelectedTab.Text}");
            }

            try
            {
                if (mainTabControl.SelectedTab == systemChangesTabPage)
                {
                    await ScanForSystemChangesAsync(true);
                }
                else if (mainTabControl.SelectedTab == liveConnectionsTabPage)
                {
                    await LoadLiveConnectionsAsync();
                }
                else
                {
                    _mainViewModel.ClearRulesCache();
                    await ForceDataRefreshAsync(true);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void ToggleLockdownButton_Click(object sender, EventArgs e)
        {
            bool wasLocked = MainViewModel.IsLockedDown;

            // Also drops a second click made while the first change was still running, which would undo it.
            if (_shownLockdown is bool shown && shown != wasLocked)
            {
                UpdateTrayStatus();
                return;
            }

            if (!_mainViewModel.ToggleLockdownMode())
            {
                UpdateTrayStatus();
                return;
            }

            UpdateTrayStatus();

            if (wasLocked && !MainViewModel.IsLockedDown)
            {
                DismissAllPopups();
            }
        }

        private void DismissAllPopups()
        {
            foreach (var form in Application.OpenForms.OfType<NotifierForm>().ToList())
            {
                // Detach handlers to keep pending connections on dashboard. 
                form.FormClosed -= Notifier_FormClosed;
                form.FormClosed -= RuleNotifier_FormClosed;

                if (!form.IsDisposed)
                {
                    form.Close();
                }
            }

            lock (_popupLock)
            {
                _popupQueue.Clear();
                _rulePopupQueue.Clear();

                _wildcardPopupConnection = null;
                _isPopupVisible = false;
                _isRulePopupVisible = false;
            }
        }

        private void ArrowPictureBox_Paint(object sender, PaintEventArgs e)
        {
            if (_cachedArrowPen == null)
            {
                _ = IsDarkModeEnabled;
                _cachedArrowPen = new Pen(Theme.Colors.GraphicAccent, 2.5f) { EndCap = LineCap.ArrowAnchor };
            }

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            Point startPoint = new(arrowPictureBox.Width - 1, 0);
            Point endPoint = new(5, arrowPictureBox.Height - 5);
            Point controlPoint1 = new(arrowPictureBox.Width - 5, arrowPictureBox.Height / 2);
            Point controlPoint2 = new(arrowPictureBox.Width / 2, arrowPictureBox.Height);

            e.Graphics.DrawBezier(_cachedArrowPen, startPoint, controlPoint1, controlPoint2, endPoint);
        }

        private void OwnerDrawnButton_MouseEnterLeave(object? sender, EventArgs e)
        {
            (sender as Control)?.Invalidate();
        }

        private static Bitmap RecolorImage(Image sourceImage, Color newColor)
        {
            var newBitmap = new Bitmap(sourceImage.Width, sourceImage.Height);
            using (var g = Graphics.FromImage(newBitmap))
            {
                float r = newColor.R / 255f;
                float g_ = newColor.G / 255f;
                float b = newColor.B / 255f;
                var colorMatrix = new ColorMatrix(
                [
                    [0, 0, 0, 0, 0],
                    [0, 0, 0, 0, 0],
                    [0, 0, 0, 0, 0],
                    [0, 0, 0, 1, 0],
                    [r, g_, b, 0, 1]
                ]);
                using var attributes = new ImageAttributes();
                attributes.SetColorMatrix(colorMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(sourceImage, new Rectangle(0, 0, sourceImage.Width, sourceImage.Height),
              0, 0, sourceImage.Width, sourceImage.Height, GraphicsUnit.Pixel, attributes);
            }
            return newBitmap;
        }

        private void OwnerDrawnButton_Paint(object? sender, PaintEventArgs e)
        {
            if (sender is not Button button)
            {
                return;
            }

            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;

            Image? imageToDraw = null;
            bool isDark = IsDarkModeEnabled;
            if (button.Name == "lockdownButton")
            {
                _shownLockdown = MainViewModel.IsLockedDown;
                imageToDraw = _shownLockdown.Value ?
                    _lockedGreenIcon : (isDark ? _unlockedWhiteIcon : appImageList.Images["unlocked.png"]);
            }
            else if (button.Name == "rescanButton")
            {
                if (IsRefreshingData)
                {
                    TextRenderer.DrawText(e.Graphics, "...", button.Font, button.ClientRectangle, button.ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    return;
                }
                imageToDraw = isDark ? _refreshWhiteIcon : appImageList.Images["refresh.png"];
            }

            if (imageToDraw != null)
            {
                int imgX = (button.ClientSize.Width - imageToDraw.Width) / 2;
                int imgY = (button.ClientSize.Height - imageToDraw.Height) / 2;
                e.Graphics.DrawImage(imageToDraw, imgX, imgY, imageToDraw.Width, imageToDraw.Height);
            }

            if (button.ClientRectangle.Contains(button.PointToClient(Cursor.Position)))
            {
                using var p = new Pen(Theme.Colors.Accent, 2);
                e.Graphics.DrawRectangle(p, 0, 0, button.Width - 1, button.Height - 1);
            }
        }
        #endregion

        #region Helpers

        private void CollectMemory(string reason, bool trimWorkingSet = false)
        {
            bool profile = _activityLogger.IsEnabled;
            using var process = profile || trimWorkingSet ? Process.GetCurrentProcess() : null;
            long workingSetBefore = profile ? process!.WorkingSet64 : 0;
            long managedBefore = profile ? GC.GetTotalMemory(false) : 0;
            var elapsed = Stopwatch.StartNew();
            double finalizerMilliseconds = 0;
            if (trimWorkingSet)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
            }
            else
            {
                GC.Collect();
            }

            double gcMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            if (trimWorkingSet)
            {
                elapsed.Restart();
                GC.WaitForPendingFinalizers();
                finalizerMilliseconds = elapsed.Elapsed.TotalMilliseconds;
            }

            string trimResult = "";
            process?.Refresh();
            long workingSetAfterGc = profile ? process!.WorkingSet64 : 0;
            if (trimWorkingSet && OperatingSystem.IsWindows())
            {
                elapsed.Restart();
                bool trimmed = SetProcessWorkingSetSize(process!.Handle, -1, -1);
                trimResult = $"; finalizers: {finalizerMilliseconds:F1} ms; " +
                    $"working-set trim: {elapsed.Elapsed.TotalMilliseconds:F1} ms, success={trimmed}";
            }

            if (profile)
            {
                process!.Refresh();
                _activityLogger.LogDebug($"[Memory] {reason}: forced GC: {gcMilliseconds:F1} ms; " +
                    $"managed: {managedBefore / 1024:N0} -> {GC.GetTotalMemory(false) / 1024:N0} KiB; " +
                    $"working set (before, after GC/finalizers, final): {workingSetBefore / 1024:N0}, " +
                    $"{workingSetAfterGc / 1024:N0}, {process.WorkingSet64 / 1024:N0} KiB{trimResult}");
            }
        }

        private CancellationToken ResetScanToken()
        {
            if (_scanCts != null)
            {
                _scanCts.Cancel();
                _scanCts.Dispose();
            }
            _scanCts = new CancellationTokenSource();
            return _scanCts.Token;
        }

        private bool IsDarkModeEnabled => _appSettings.Theme == "Auto" ? Theme.IsSystemDarkMode() : _appSettings.Theme == "Dark";

        private void SafeInvoke(Action action)
        {
            if (Disposing || IsDisposed || !IsHandleCreated)
            {
                return;
            }

            if (InvokeRequired)
            {
                Invoke(action);
            }
            else
            {
                action();
            }
        }
        #endregion 
    }
}
