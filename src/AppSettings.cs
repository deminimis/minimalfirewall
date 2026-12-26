using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace MinimalFirewall
{
    public class ColumnState
    {
        public int DisplayIndex { get; set; }
        public int Width { get; set; }
        public bool Visible { get; set; } = true;
    }

    public class AppSettings : INotifyPropertyChanged
    {
        private static readonly string _configPath = ConfigPathManager.GetSettingsPath();

        // Lock object to prevent file corruption during rapid reads/writes
        private static readonly Lock _fileLock = new();

        private CancellationTokenSource? _saveCts;

        private bool _isPopupsEnabled = true; // Default changed, was false
        private bool _keepNotificationsOnTop;
        private bool _isLoggingEnabled;
        private string _theme = "Dark";
        private bool _startOnSystemStartup;
        private bool _closeToTray = true;
        private int _autoRefreshIntervalMinutes = 10;
        private bool _isTrafficMonitorEnabled = false;
        private bool _showAppIcons = true;
        private bool _autoAllowSystemTrusted = false;
        private bool _autoAllowWhitelistedPublishers = false;
        private bool _autoAllowSystemSignedApps = false;
        private bool _alertOnForeignRules = true;
        private bool _wslOpenSnitchEnabled = false;
        private List<string> _wslIgnoredDistros = [];
        private string _searchEngine = "Google";
        private bool _filterPrograms = true;
        private bool _filterServices = true;
        private bool _filterUwp = true;
        private bool _filterWildcards = true;
        private bool _filterSystem = false;
        private string _rulesSearchText = "";
        private int _rulesSortColumn = -1;
        private int _rulesSortOrder = 0;
        private string _auditSearchText = "";
        private int _auditSortColumn = -1;
        private int _auditSortOrder = 0;
        private int _liveConnectionsSortColumn = -1;
        private int _liveConnectionsSortOrder = 0;
        private string _liveConnectionsSearchText = "";
        private string _liveConnectionsFilter = "";
        private bool _liveConnectionsShowTcp = true;
        private bool _liveConnectionsShowUdp = true;
        private bool _liveConnectionsShowIPv6 = true;
        private bool _liveConnectionsShowListening = true;
        private bool _liveConnectionsShowLoopback = true;
        private bool _liveConnectionsAutoRefresh = false;

        private System.Collections.Generic.Dictionary<string, ColumnState>? _dashboardColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _rulesColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _applicationsColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _liveConnectionsColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _auditColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _applicationRulesColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _applicationAttemptsColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _groupsColumns = [];
        private System.Collections.Generic.Dictionary<string, ColumnState>? _wildcardColumns = [];
        private List<string> _autoAllowExclusions =
        [
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads",
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + @"\Microsoft\Windows\Start Menu",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Temp",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Microsoft\Windows\INetCache",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
        ];

        private Point _windowLocation = new(100, 100);
        private Size _windowSize = new(1280, 800);
        private int _windowState = (int)FormWindowState.Maximized;

        public bool IsPopupsEnabled { get => _isPopupsEnabled; set => SetField(ref _isPopupsEnabled, value); }
        public bool KeepNotificationsOnTop { get => _keepNotificationsOnTop; set => SetField(ref _keepNotificationsOnTop, value); }
        public bool IsLoggingEnabled { get => _isLoggingEnabled; set => SetField(ref _isLoggingEnabled, value); }
        public string Theme { get => _theme; set => SetField(ref _theme, value); }
        public bool StartOnSystemStartup { get => _startOnSystemStartup; set => SetField(ref _startOnSystemStartup, value); }
        public bool CloseToTray { get => _closeToTray; set => SetField(ref _closeToTray, value); }
        public int AutoRefreshIntervalMinutes { get => _autoRefreshIntervalMinutes; set => SetField(ref _autoRefreshIntervalMinutes, value); }
        public bool IsTrafficMonitorEnabled { get => _isTrafficMonitorEnabled; set => SetField(ref _isTrafficMonitorEnabled, value); }
        public bool ShowAppIcons { get => _showAppIcons; set => SetField(ref _showAppIcons, value); }
        // Legacy combined toggle — kept for one-time migration into the two split settings below.
        public bool AutoAllowSystemTrusted { get => _autoAllowSystemTrusted; set => SetField(ref _autoAllowSystemTrusted, value); }
        public bool AutoAllowWhitelistedPublishers { get => _autoAllowWhitelistedPublishers; set => SetField(ref _autoAllowWhitelistedPublishers, value); }
        public bool AutoAllowSystemSignedApps
        {
            get => _autoAllowSystemSignedApps; set => SetField(ref _autoAllowSystemSignedApps, value);
        }
        public bool AlertOnForeignRules
        {
            get => _alertOnForeignRules; set => SetField(ref _alertOnForeignRules, value);
        }
        public bool WslOpenSnitchEnabled { get => _wslOpenSnitchEnabled; set => SetField(ref _wslOpenSnitchEnabled, value); }
        // WSL distros the user chose not to filter; turning the WSL filter on again clears it.
        public List<string> WslIgnoredDistros { get => _wslIgnoredDistros; set => SetField(ref _wslIgnoredDistros, value); }
        public string SearchEngine { get => _searchEngine; set => SetField(ref _searchEngine, value); }
        public bool FilterPrograms { get => _filterPrograms; set => SetField(ref _filterPrograms, value); }
        public bool FilterServices { get => _filterServices; set => SetField(ref _filterServices, value); }
        public bool FilterUwp { get => _filterUwp; set => SetField(ref _filterUwp, value); }
        public bool FilterWildcards { get => _filterWildcards; set => SetField(ref _filterWildcards, value); }
        public bool FilterSystem { get => _filterSystem; set => SetField(ref _filterSystem, value); }
        public string RulesSearchText { get => _rulesSearchText; set => SetField(ref _rulesSearchText, value); }
        public int RulesSortColumn { get => _rulesSortColumn; set => SetField(ref _rulesSortColumn, value); }
        public int RulesSortOrder { get => _rulesSortOrder; set => SetField(ref _rulesSortOrder, value); }
        public string AuditSearchText { get => _auditSearchText; set => SetField(ref _auditSearchText, value); }
        public int AuditSortColumn { get => _auditSortColumn; set => SetField(ref _auditSortColumn, value); }
        public int AuditSortOrder { get => _auditSortOrder; set => SetField(ref _auditSortOrder, value); }
        public int LiveConnectionsSortColumn { get => _liveConnectionsSortColumn; set => SetField(ref _liveConnectionsSortColumn, value); }
        public int LiveConnectionsSortOrder { get => _liveConnectionsSortOrder; set => SetField(ref _liveConnectionsSortOrder, value); }
        public string LiveConnectionsSearchText { get => _liveConnectionsSearchText; set => SetField(ref _liveConnectionsSearchText, value); }
        public string LiveConnectionsFilter { get => _liveConnectionsFilter; set => SetField(ref _liveConnectionsFilter, value); }
        public bool LiveConnectionsShowTcp { get => _liveConnectionsShowTcp; set => SetField(ref _liveConnectionsShowTcp, value); }
        public bool LiveConnectionsShowUdp { get => _liveConnectionsShowUdp; set => SetField(ref _liveConnectionsShowUdp, value); }
        public bool LiveConnectionsShowIPv6 { get => _liveConnectionsShowIPv6; set => SetField(ref _liveConnectionsShowIPv6, value); }
        public bool LiveConnectionsShowListening { get => _liveConnectionsShowListening; set => SetField(ref _liveConnectionsShowListening, value); }
        public bool LiveConnectionsShowLoopback { get => _liveConnectionsShowLoopback; set => SetField(ref _liveConnectionsShowLoopback, value); }
        public bool LiveConnectionsAutoRefresh { get => _liveConnectionsAutoRefresh; set => SetField(ref _liveConnectionsAutoRefresh, value); }

        public System.Collections.Generic.Dictionary<string, ColumnState> DashboardColumns
        {
            get => _dashboardColumns ??= [];
            set => SetField(ref _dashboardColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> RulesColumns
        {
            get => _rulesColumns ??= [];
            set => SetField(ref _rulesColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> ApplicationsColumns
        {
            get => _applicationsColumns ??= [];
            set => SetField(ref _applicationsColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> LiveConnectionsColumns
        {
            get => _liveConnectionsColumns ??= [];
            set => SetField(ref _liveConnectionsColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> AuditColumns
        {
            get => _auditColumns ??= [];
            set => SetField(ref _auditColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> ApplicationRulesColumns
        {
            get => _applicationRulesColumns ??= [];
            set => SetField(ref _applicationRulesColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> ApplicationAttemptsColumns
        {
            get => _applicationAttemptsColumns ??= [];
            set => SetField(ref _applicationAttemptsColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> GroupsColumns
        {
            get => _groupsColumns ??= [];
            set => SetField(ref _groupsColumns, value);
        }

        public System.Collections.Generic.Dictionary<string, ColumnState> WildcardColumns
        {
            get => _wildcardColumns ??= [];
            set => SetField(ref _wildcardColumns, value);
        }

        private int _dnsRefreshIntervalMinutes = 4;
        

        public List<string> AutoAllowExclusions { get => _autoAllowExclusions; set => SetField(ref _autoAllowExclusions, value); }

        public Point WindowLocation { get => _windowLocation; set => SetField(ref _windowLocation, value); }
        public Size WindowSize { get => _windowSize; set => SetField(ref _windowSize, value); }
        public int WindowState { get => _windowState; set => SetField(ref _windowState, value); }

        public int DnsRefreshIntervalMinutes
        {
            get => _dnsRefreshIntervalMinutes;
            set
            {
                if (_dnsRefreshIntervalMinutes != value)
                {
                    _dnsRefreshIntervalMinutes = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DnsRefreshIntervalMinutes)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }

            field = value;
            OnPropertyChanged(propertyName!);

            QueueSave();
            return true;
        }


        // Waits 500ms before saving. 
        public void QueueSave()
        {
            _saveCts?.Cancel();
            _saveCts?.Dispose();
            _saveCts = new CancellationTokenSource();
            var token = _saveCts.Token;

            Task.Delay(500, token).ContinueWith(t =>
            {
                if (t.IsCanceled)
                {
                    return;
                }

                Save();
            },
            // The UI thread edits the column dictionaries; serializing them on another thread can throw
            // "Collection was modified" and silently lose the save. Save on the caller's UI thread when there is one.
            SynchronizationContext.Current != null ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default);
        }

        public void Save()
        {
            lock (_fileLock)
            {
                try
                {
                    // Ensure the directory exists 
                    ConfigPathManager.EnsureStorageDirectoryExists();

                    string json = JsonSerializer.Serialize(this, AppSettingsJsonContext.Default.AppSettings);
                    FileUtility.WriteAllTextAtomic(_configPath, json);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[ERROR] Failed to save settings due to a file error: {ex.Message}");
                }
            }
        }

        public static AppSettings Load()
        {
            lock (_fileLock)
            {
                try
                {
                    if (File.Exists(_configPath))
                    {
                        string json = File.ReadAllText(_configPath);
                        var settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings) ?? new AppSettings();

                        // One-time migration: split legacy AutoAllowSystemTrusted into two independent toggles.
                        // Existing users who had it enabled get whitelist auto-allow on (explicit trust)
                        // and OS-CA auto-allow off (safer default).
                        if (settings._autoAllowSystemTrusted)
                        {
                            settings._autoAllowWhitelistedPublishers = true;
                            settings._autoAllowSystemSignedApps = false;
                            settings._autoAllowSystemTrusted = false;
                            settings.Save();
                        }

                        return settings;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Debug.WriteLine($"[ERROR] Failed to load settings: {ex.Message}");
                }
                return new AppSettings();
            }
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(AppSettings))]
    [JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, ColumnState>))]
    [JsonSerializable(typeof(ColumnState))]
    internal partial class AppSettingsJsonContext : JsonSerializerContext
    {
    }
}
