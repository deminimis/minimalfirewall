using DarkModeForms;
using MinimalFirewall.TypedObjects;
using System.ComponentModel;
using NetFwTypeLib;
using MinimalFirewall.Groups;
using System.Text.RegularExpressions;
using System.Net;
using System.Threading.Tasks;
using System.Linq;

namespace MinimalFirewall
{
    public partial class CreateAdvancedRuleForm : Form
    {
        // Constants for Protocol Numbers
        private const int ProtocolTcp = 6;
        private const int ProtocolUdp = 17;
        private const int ProtocolIcmpV4 = 1;
        private const int ProtocolIcmpV6 = 58;

        
        private readonly FirewallActionsService _actionsService;
        private readonly FirewallRuleViewModel _viewModel;
        private readonly FirewallGroupManager _groupManager;
        private readonly AppSettings _appSettings;
        public AdvancedRuleViewModel? RuleVm { get; private set; }
        private readonly AdvancedRuleViewModel? _originalRuleVm;
        private readonly bool _serviceHostDestinationRule;

        public CreateAdvancedRuleForm(FirewallActionsService actionsService, AppSettings appSettings)
        {
            InitializeComponent();

            ConfigureResponsiveLayout();

            _appSettings = appSettings;
            _actionsService = actionsService;
            _groupManager = new FirewallGroupManager();
            _viewModel = new FirewallRuleViewModel();

            InitializeState();

            
            ApplyDynamicTheme();

            BindDynamicUI();
        }

        public CreateAdvancedRuleForm(FirewallActionsService actionsService, string appPath, string direction, AppSettings appSettings)
               : this(actionsService, appSettings)
        {
            programPathTextBox.Text = appPath;
            // Pending connections use "Incoming"/"Outgoing".
            if (direction.Equals("Inbound", StringComparison.OrdinalIgnoreCase) || direction.Equals("Incoming", StringComparison.OrdinalIgnoreCase))
            {
                inboundRadioButton.Checked = true;
            }
            else if (direction.Equals("Outbound", StringComparison.OrdinalIgnoreCase) || direction.Equals("Outgoing", StringComparison.OrdinalIgnoreCase))
            {
                outboundRadioButton.Checked = true;
            }
            else
            {
                bothDirRadioButton.Checked = true;
            }
        }

        // Prefills the blocked connection's service, protocol, remote address and remote port,
        // so a rule can target this endpoint only. Every field stays editable.
        public CreateAdvancedRuleForm(FirewallActionsService actionsService, PendingConnectionViewModel pending, AppSettings appSettings)
            : this(actionsService, pending.AppPath, pending.Direction, appSettings)
        {
            if (!string.IsNullOrEmpty(pending.ServiceName) && pending.ServiceName != "Unknown Service")
            {
                serviceNameTextBox.Text = pending.ServiceName;
            }

            if (int.TryParse(pending.Protocol, out int protocol))
            {
                foreach (var item in protocolComboBox.Items)
                {
                    if (item is ProtocolTypes pt && pt.Value == protocol)
                    {
                        protocolComboBox.SelectedItem = item;
                        _viewModel.SelectedProtocol = pt;
                        break;
                    }
                }
            }

            // Ports only exist for TCP and UDP.
            if ((protocol == 6 || protocol == 17) && !string.IsNullOrEmpty(pending.RemotePort) && pending.RemotePort != "0")
            {
                remotePortsTextBox.Text = pending.RemotePort;
            }

            if (!string.IsNullOrEmpty(pending.RemoteAddress))
            {
                remoteAddressTextBox.Text = pending.RemoteAddress;
            }
        }

        // Creates an allow rule for one blocked Service Host destination; serviceHostDestination selects this constructor.
        internal CreateAdvancedRuleForm(FirewallActionsService actionsService, PendingConnectionViewModel attempt, AppSettings appSettings, bool serviceHostDestination)
            : this(actionsService, appSettings)
        {
            if (!attempt.CanCreateServiceHostDestinationRule)
            {
                throw new ArgumentException("A blocked outbound Service Host destination is required.", nameof(attempt));
            }

            _serviceHostDestinationRule = true;
            Text = "Create Service Host Destination Rule";
            PopulateFormFromRule(new AdvancedRuleViewModel
            {
                Name = $"MFW - svchost.exe - {attempt.ProtocolDisplay} {attempt.RemoteAddress}:{attempt.RemotePort}",
                Description = "Applies to any service hosted in this executable, for the selected destination and port.",
                IsEnabled = true,
                Grouping = MFWConstants.MainRuleGroup,
                Status = "Allow",
                Direction = Directions.Outgoing,
                Protocol = int.Parse(attempt.Protocol),
                ApplicationName = attempt.AppPath,
                RemoteAddresses = attempt.RemoteAddress,
                RemotePorts = attempt.RemotePort,
                LocalAddresses = "*",
                LocalPorts = "*",
                Profiles = "All",
                InterfaceTypes = "All"
            });

            programPathTextBox.ReadOnly = true;
            browseButton.Enabled = false;
            serviceNameTextBox.ReadOnly = true;
            labelService.Text = "Service (Any):";
            browseServiceButton.Enabled = false;
            inboundRadioButton.Enabled = false;
            bothDirRadioButton.Enabled = false;
            protocolComboBox.Enabled = false;
            toolTip1.SetToolTip(remoteAddressTextBox, "Use the observed address or replace it with a known exact hostname.");
        }

        public CreateAdvancedRuleForm(
    FirewallActionsService actionsService,
    AdvancedRuleViewModel ruleToEdit,
    AppSettings appSettings)
    : this(actionsService, appSettings)
        {
            _originalRuleVm = ruleToEdit;
            Text = "Edit Advanced Rule";

            bothDirRadioButton.Enabled = false;
            // Editing cannot turn one Windows Firewall rule into two directional rules.
            bothDirRadioButton.Text = "Both (new rule only)";
            toolTip1.SetToolTip(
                bothDirRadioButton,
                "Both directions is available only when creating a new rule.");

            PopulateFormFromRule(ruleToEdit);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplyDynamicLayout();
        }

        // Logic, theme, layout

        private void InitializeState()
        {
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        }

        private void ApplyDynamicTheme()
        {
            bool isDark = _appSettings.Theme == "Auto" ? Theme.IsSystemDarkMode() : _appSettings.Theme == "Dark";
            Theme.Colors = Theme.GetSystemColors(isDark ? 0 : 1);
            Theme.ApplyTitleBarTheme(Handle, isDark ? Theme.DisplayMode.DarkMode : Theme.DisplayMode.ClearMode);
            BackColor = Theme.Colors.Background;
            ForeColor = Theme.Colors.TextInactive;
            MainForm.RefreshAllThemedControls(this);
        }

        private void BindDynamicUI()
        {
            // Custom struct/type in code, not designer
            protocolComboBox.Items.AddRange(
            [
                ProtocolTypes.Any,
                ProtocolTypes.TCP,
                ProtocolTypes.UDP,
                ProtocolTypes.ICMPv4,
                ProtocolTypes.ICMPv6,
                ProtocolTypes.IGMP
            ]);
            protocolComboBox.SelectedItem = ProtocolTypes.Any;
            LoadFirewallGroups();
        }

        private void ApplyDynamicLayout()
        {
            var workingArea = Screen.FromControl(this).WorkingArea;
            var available = new Size(workingArea.Width - 32, workingArea.Height - 32);
            MinimumSize = new Size(Math.Min(MinimumSize.Width, available.Width), Math.Min(MinimumSize.Height, available.Height));
            Size = new Size(Math.Min(Width, available.Width), Math.Min(Height, available.Height));
            CenterToParent();
            Location = new Point(Math.Clamp(Left, workingArea.Left, workingArea.Right - Width),
                Math.Clamp(Top, workingArea.Top, workingArea.Bottom - Height));
        }

        private void ConfigureResponsiveLayout()
        {
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            Font = SystemFonts.MessageBoxFont;
            mainPanel.Controls.Clear();
            bottomPanel.Controls.Clear();
            var content = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, Padding = new Padding(12)
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            TableLayoutPanel Fields()
            {
                var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, Margin = Padding.Empty };
                table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                return table;
            }
            void Field(TableLayoutPanel table, Label label, Control input, Button? browse = null)
            {
                int row = table.RowCount++;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                label.AutoSize = true;
                label.Anchor = AnchorStyles.Left;
                label.TabIndex = row * 3;
                label.Margin = new Padding(0, 6, 12, 6);
                input.Dock = DockStyle.Fill;
                input.TabIndex = row * 3 + 1;
                input.Margin = new Padding(0, 4, 0, 4);
                table.Controls.Add(label, 0, row);
                table.Controls.Add(input, 1, row);
                if (browse == null) table.SetColumnSpan(input, 2);
                else
                {
                    browse.AutoSize = true;
                    browse.MinimumSize = new Size(80, 28);
                    browse.TabIndex = row * 3 + 2;
                    browse.Margin = new Padding(8, 2, 0, 2);
                    table.Controls.Add(browse, 2, row);
                }
            }
            void Add(Control control)
            {
                int row = content.RowCount++;
                content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                control.Dock = DockStyle.Fill;
                control.Margin = new Padding(0, 0, 0, 12);
                content.Controls.Add(control, 0, row);
            }
            void Group(GroupBox group, Control child)
            {
                group.Controls.Clear();
                group.AutoSize = true;
                group.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                group.Padding = new Padding(12, 24, 12, 12);
                group.Controls.Add(child);
            child.SizeChanged += (_, _) =>
                group.MinimumSize = new Size(0, child.Bottom + group.Padding.Bottom);
            }
            var heading = Fields();
            Field(heading, labelName, ruleNameTextBox);
            Field(heading, labelDescription, descriptionTextBox);
            enabledCheckBox.AutoSize = true;
            heading.Controls.Add(enabledCheckBox, 1, heading.RowCount++);
            heading.SetColumnSpan(enabledCheckBox, 2);
            Add(heading);

            var options = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true };
            foreach (var group in new[] { actionGroupBox, directionGroupBox, profilesGroupBox, interfaceTypesGroupBox })
            {
                var choices = group.Controls.Cast<Control>().OrderBy(c => c.TabIndex).ToArray();
            var flow = new FlowLayoutPanel { Location = new Point(12, 24), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false };
                foreach (var choice in choices) { choice.AutoSize = true; choice.Margin = new Padding(0, 2, 8, 2); flow.Controls.Add(choice); }
                Group(group, flow);
                group.Margin = new Padding(0, 0, 8, 8);
                options.Controls.Add(group);
            }
            Add(options);

            var program = Fields();
            Field(program, labelProgram, programPathTextBox, browseButton);
            Field(program, labelService, serviceNameTextBox, browseServiceButton);
            programPathNoteLabel.AutoSize = true;
            programPathNoteLabel.Dock = DockStyle.Fill;
            program.Controls.Add(programPathNoteLabel, 0, program.RowCount++);
            program.SetColumnSpan(programPathNoteLabel, 3);
            Group(programGroupBox, program);
            Add(programGroupBox);

            protocolComboBox.Dock = DockStyle.Top;
            Group(protocolGroupBox, protocolComboBox);
            Add(protocolGroupBox);
            var ports = Fields();
            Field(ports, labelLocalPorts, localPortsTextBox);
            Field(ports, labelRemotePorts, remotePortsTextBox);
            Group(portsGroupBox, ports);
            Add(portsGroupBox);
            var icmp = Fields();
            Field(icmp, labelIcmpInfo, icmpTypesAndCodesTextBox);
            labelIcmpExample.AutoSize = true;
            labelIcmpExample.Dock = DockStyle.Fill;
            icmp.Controls.Add(labelIcmpExample, 0, icmp.RowCount++);
            icmp.SetColumnSpan(labelIcmpExample, 3);
            Group(icmpGroupBox, icmp);
            Add(icmpGroupBox);
            var scope = Fields();
            Field(scope, labelLocalAddress, localAddressTextBox);
            Field(scope, labelRemoteAddress, remoteAddressTextBox);
            labelScopeExample.AutoSize = true;
            labelScopeExample.Dock = DockStyle.Fill;
            scope.Controls.Add(labelScopeExample, 0, scope.RowCount++);
            scope.SetColumnSpan(labelScopeExample, 3);
            Group(scopeGroupBox, scope);
            Add(scopeGroupBox);
            mainPanel.Controls.Add(content);

            var footer = Fields();
            footer.Padding = new Padding(12);
            Field(footer, labelGroup, groupComboBox, addGroupButton);
            var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft };
            foreach (var button in new[] { cancelButton, okButton })
            {
                button.AutoSize = true;
                button.MinimumSize = new Size(90, 32);
                commands.Controls.Add(button);
            }
            footer.Controls.Add(commands, 0, footer.RowCount++);
            footer.SetColumnSpan(commands, 3);
            bottomPanel.AutoSize = true;
            bottomPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bottomPanel.Controls.Add(footer);
            AcceptButton = okButton;
            CancelButton = cancelButton;
        }

        private void PopulateFormFromRule(AdvancedRuleViewModel rule)
        {
            ruleNameTextBox.Text = rule.Name;
            enabledCheckBox.Checked = rule.IsEnabled;

            // --- Domain Extraction Logic ---
            string displayDescription = rule.Description ?? "";
            string domainString = "";
            int tagStart = displayDescription.IndexOf("[MFW-Domain:");

            if (tagStart >= 0)
            {
                int tagEnd = displayDescription.IndexOf("]", tagStart);
                if (tagEnd > tagStart)
                {
                    domainString = displayDescription.Substring(tagStart + 12, tagEnd - tagStart - 12).Trim();
                    // Clean hidden tag in "description" box
                    displayDescription = DomainTagRegex().Replace(displayDescription, "").Trim();
                }
            }

            descriptionTextBox.Text = displayDescription;

            if (rule.Status == "Allow")
            {
                allowRadioButton.Checked = true;
            }
            else
            {
                blockRadioButton.Checked = true;
            }

            if (rule.Direction == (Directions.Incoming | Directions.Outgoing))
            {
                bothDirRadioButton.Checked = true;
            }
            else if (rule.Direction == Directions.Incoming)
            {
                inboundRadioButton.Checked = true;
            }
            else
            {
                outboundRadioButton.Checked = true;
            }

            programPathTextBox.Text = rule.ApplicationName;
            serviceNameTextBox.Text = (rule.ServiceName == "*" || string.IsNullOrEmpty(rule.ServiceName)) ? string.Empty : rule.ServiceName;

            bool found = false;
            foreach (var item in protocolComboBox.Items)
            {
                if (item is ProtocolTypes pt && pt.Value == rule.Protocol)
                {
                    protocolComboBox.SelectedItem = item;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                protocolComboBox.SelectedItem = ProtocolTypes.Any;
            }

            _viewModel.SelectedProtocol = protocolComboBox.SelectedItem is ProtocolTypes selectedPt ?
                selectedPt : ProtocolTypes.Any;

            localPortsTextBox.Text = rule.LocalPorts;
            remotePortsTextBox.Text = rule.RemotePorts;

            localAddressTextBox.Text = rule.LocalAddresses?.Replace("/255.255.255.255", "");

            // Display domains/raw ip
            if (!string.IsNullOrWhiteSpace(domainString))
            {
                // Show the domains 
                remoteAddressTextBox.Text = domainString;
            }
            else
            {
                // Fallback to showing raw IPs
                remoteAddressTextBox.Text = rule.RemoteAddresses?.Replace("/255.255.255.255", "");
            }

            domainCheckBox.Checked = rule.Profiles.Contains("Domain") || rule.Profiles == "All";
            privateCheckBox.Checked = rule.Profiles.Contains("Private") || rule.Profiles == "All";
            publicCheckBox.Checked = rule.Profiles.Contains("Public") || rule.Profiles == "All";

            groupComboBox.Text = rule.Grouping;
            lanCheckBox.Checked = rule.InterfaceTypes.Contains("Lan") || rule.InterfaceTypes == "All";
            wirelessCheckBox.Checked = rule.InterfaceTypes.Contains("Wireless") || rule.InterfaceTypes == "All";
            remoteAccessCheckBox.Checked = rule.InterfaceTypes.Contains("RemoteAccess") || rule.InterfaceTypes == "All";

            if (_viewModel.IsIcmpSectionVisible)
            {
                icmpTypesAndCodesTextBox.Text = rule.IcmpTypesAndCodes;
            }
        }

        private void LoadFirewallGroups()
        {
            var groups = _groupManager.GetAllGroups();

            var groupNames = new HashSet<string>(groups.Select(g => g.Name))
            {
                MFWConstants.MainRuleGroup,
                MFWConstants.WildcardRuleGroup
            };

            groupComboBox.Items.Clear();
            foreach (var name in groupNames.OrderBy(n => n))
            {
                groupComboBox.Items.Add(name);
            }

            groupComboBox.SelectedItem = MFWConstants.MainRuleGroup;
        }

        private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(_viewModel.IsPortSectionVisible))
            {
                portsGroupBox.Visible = _viewModel.IsPortSectionVisible;
            }
            else if (e.PropertyName == nameof(_viewModel.IsIcmpSectionVisible))
            {
                icmpGroupBox.Visible = _viewModel.IsIcmpSectionVisible;
            }
        }

        private void ProtocolComboBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (protocolComboBox.SelectedItem is ProtocolTypes selectedProtocol)
            {
                _viewModel.SelectedProtocol = selectedProtocol;
            }
        }

        private async void OkButton_Click(object sender, EventArgs e)
        {
            if (!ValidateChildren())
            {
                Messenger.MessageBox("Please correct the validation errors before submitting.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (string.IsNullOrWhiteSpace(ruleNameTextBox.Text))
            {
                Messenger.MessageBox("Rule name cannot be empty.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ruleNameTextBox.Focus();
                return;
            }

            if (protocolComboBox.SelectedItem is not ProtocolTypes selectedProtocol)
            {
                Messenger.MessageBox("A valid protocol must be selected.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (_originalRuleVm == null)
            {
                bool hasService = !string.IsNullOrWhiteSpace(serviceNameTextBox.Text);
                bool hasWildcardPorts = string.IsNullOrWhiteSpace(localPortsTextBox.Text) || localPortsTextBox.Text.Trim() == "*" ||
                                        string.IsNullOrWhiteSpace(remotePortsTextBox.Text) || remotePortsTextBox.Text.Trim() == "*";
                bool protocolIsNotAny = selectedProtocol.Value != ProtocolTypes.Any.Value;

                if (hasService && hasWildcardPorts && protocolIsNotAny)
                {
                    Messenger.MessageBox("When creating a rule for a service with a specific protocol (like TCP or UDP), you must also specify concrete Local and Remote ports. Wildcards (*) are only allowed if the protocol is 'Any'.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }

            string groupName = groupComboBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(groupName))
            {
                groupName = MFWConstants.MainRuleGroup;
            }

            // Calculate values directly to avoid redundant assignment
            bool isTcpOrUdp = selectedProtocol.Value == ProtocolTcp || selectedProtocol.Value == ProtocolUdp;
            string finalLocalPorts = isTcpOrUdp ? (string.IsNullOrWhiteSpace(localPortsTextBox.Text) ? "*" : localPortsTextBox.Text) : "";
            string finalRemotePorts = isTcpOrUdp ? (string.IsNullOrWhiteSpace(remotePortsTextBox.Text) ? "*" : remotePortsTextBox.Text) : "";

            bool isIcmp = selectedProtocol.Value == ProtocolIcmpV4 || selectedProtocol.Value == ProtocolIcmpV6;
            string finalIcmp = isIcmp ? icmpTypesAndCodesTextBox.Text : "";

            // --- DNS resolution logic ---
            string rawRemoteAddress = remoteAddressTextBox.Text.Trim();
            string finalRemoteAddresses = "*";
            string domainTag = "";

            if (_serviceHostDestinationRule &&
                !finalRemotePorts.Split(',', StringSplitOptions.TrimEntries)
                    .All(port => ushort.TryParse(port, out ushort number) && number > 0))
            {
                Messenger.MessageBox("Enter one or more specific remote port numbers.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                remotePortsTextBox.Focus();
                return;
            }

            if (!string.IsNullOrWhiteSpace(rawRemoteAddress) && rawRemoteAddress != "*")
            {
                var resolvedIps = new List<string>();
                var domains = new List<string>();
                var parts = rawRemoteAddress.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                // Disable UI while resolving
                okButton.Enabled = false;
                okButton.Text = "Resolving...";

                foreach (var part in parts)
                {
                    bool isKeyword = new[] { "LocalSubnet", "DNS", "DHCP", "WINS", "DefaultGateway" }.Contains(part, StringComparer.OrdinalIgnoreCase);
                    bool isIpOrSubnet = System.Net.IPAddress.TryParse(part, out _) || IPAddressRange.TryParse(part, out _);

                    if (isKeyword || isIpOrSubnet)
                    {
                        resolvedIps.Add(part);
                    }
                    else
                    {
                        try
                        {
                            var ips = await System.Net.Dns.GetHostAddressesAsync(part);
                            if (ips.Length == 0 || (_serviceHostDestinationRule &&
                                !ips.All(ip => PendingConnectionViewModel.IsConcreteDestinationAddress(ip.ToString()))))
                            {
                                throw new InvalidOperationException("DNS did not return usable destination addresses.");
                            }
                            resolvedIps.AddRange(ips.Select(ip => ip.ToString()));
                            domains.Add(part);
                        }
                        catch (Exception ex)
                        {
                            Messenger.MessageBox($"Could not resolve domain '{part}'. Check spelling or internet connection.\n\nError: {ex.Message}", "DNS Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            okButton.Enabled = true;
                            okButton.Text = "OK";
                            return; // Stop creation on failure
                        }
                    }
                }

                okButton.Enabled = true;
                okButton.Text = "OK";
                finalRemoteAddresses = resolvedIps.Count > 0 ? string.Join(",", resolvedIps.Distinct()) : "*";

                if (domains.Count > 0)
                {
                    domainTag = $" [MFW-Domain: {string.Join(",", domains)}]";
                }
            }
            // -----

            var rule = new AdvancedRuleViewModel
            {
                Name = ruleNameTextBox.Text.Trim(),
                Description = (descriptionTextBox.Text.Trim() + domainTag).Trim(),
                IsEnabled = enabledCheckBox.Checked,
                Grouping = groupName,
                Status = allowRadioButton.Checked ? "Allow" : "Block",
                Direction = GetDirection(),
                Protocol = selectedProtocol.Value,
                ProtocolName = selectedProtocol.Name,
                ApplicationName = programPathTextBox.Text.Trim(),
                ServiceName = serviceNameTextBox.Text.Trim(),
                LocalAppPackageId = _originalRuleVm?.LocalAppPackageId ?? string.Empty,

                LocalPorts = finalLocalPorts.Trim(),
                RemotePorts = finalRemotePorts.Trim(),

                LocalAddresses = (string.IsNullOrWhiteSpace(localAddressTextBox.Text) ? "*" : localAddressTextBox.Text).Trim(),
                RemoteAddresses = finalRemoteAddresses, // Use the resolved IPs here
                Profiles = GetProfileString(),
                Type = RuleType.Advanced,
                InterfaceTypes = GetInterfaceTypes(),

                IcmpTypesAndCodes = finalIcmp.Trim()
            };

            RuleVm = rule;

            DialogResult = DialogResult.OK;
            Close();
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"\s*\[MFW-Domain:.*?\]")]
        private static partial System.Text.RegularExpressions.Regex DomainTagRegex();

        private Directions GetDirection() => inboundRadioButton.Checked ? Directions.Incoming : outboundRadioButton.Checked ? Directions.Outgoing : Directions.Incoming | Directions.Outgoing;

        private string GetProfileString()
        {
            var profiles = new List<string>(3);
            if (domainCheckBox.Checked)
            {
                profiles.Add("Domain");
            }

            if (privateCheckBox.Checked)
            {
                profiles.Add("Private");
            }

            if (publicCheckBox.Checked)
            {
                profiles.Add("Public");
            }

            if (profiles.Count == 3 || profiles.Count == 0)
            {
                return "All";
            }

            return string.Join(", ", profiles);
        }

        public string GetInterfaceTypes()
        {
            var types = new List<string>(3);
            if (remoteAccessCheckBox.Checked)
            {
                types.Add("RemoteAccess");
            }

            if (wirelessCheckBox.Checked)
            {
                types.Add("Wireless");
            }

            if (lanCheckBox.Checked)
            {
                types.Add("Lan");
            }

            if (types.Count == 3 || types.Count == 0)
            {
                return "All";
            }

            return string.Join(",", types);
        }

        private void BrowseButton_Click(object sender, EventArgs e)
        {
            using var openFileDialog = new OpenFileDialog
            {
                Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*",
                Title = "Select a program"
            };
            if (openFileDialog.ShowDialog() == DialogResult.OK)
            {
                programPathTextBox.Text = openFileDialog.FileName;
            }
        }

        private async void BrowseServiceButton_Click(object sender, EventArgs e)
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                browseServiceButton.Enabled = false;

                var services = await Task.Run(() => SystemDiscoveryService.GetServicesWithExePaths());

                using var browseForm = new BrowseServicesForm(services, _appSettings);
                if (browseForm.ShowDialog(this) == DialogResult.OK && browseForm.SelectedService != null)
                {
                    serviceNameTextBox.Text = browseForm.SelectedService.ServiceName;
                    if (!string.IsNullOrEmpty(browseForm.SelectedService.ExePath))
                    {
                        programPathTextBox.Text = PathResolver.NormalizePath(browseForm.SelectedService.ExePath);
                    }
                }
            }
            catch (Exception ex)
            {
                Messenger.MessageBox($"Error loading services: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                Cursor = Cursors.Default;
                browseServiceButton.Enabled = true;
            }
        }

        private void CancelButton_Click(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void AddGroupButton_Click(object sender, EventArgs e)
        {
            string newGroupName = groupComboBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(newGroupName) && !newGroupName.EndsWith(MFWConstants.firewallRulesuffix))
            {
                newGroupName += MFWConstants.firewallRulesuffix;
            }

            if (!string.IsNullOrWhiteSpace(newGroupName) && !groupComboBox.Items.Contains(newGroupName))
            {
                groupComboBox.Items.Add(newGroupName);
                groupComboBox.SelectedItem = newGroupName;
            }
        }

        private delegate bool ValidationDelegate(string input, out string errorMessage);

        private void ValidateTextBox(object sender, CancelEventArgs e, ValidationDelegate validationMethod)
        {
            if (sender is TextBox textBox)
            {
                if (!validationMethod(textBox.Text, out string errorMessage))
                {
                    errorProvider1.SetError(textBox, errorMessage);
                    e.Cancel = true;
                }
                else
                {
                    errorProvider1.SetError(textBox, string.Empty);
                }
            }
        }

        private void ValidatePortTextBox_Validating(object sender, CancelEventArgs e) => ValidateTextBox(sender, e, ValidationUtility.ValidatePortString);
        private void LocalAddressTextBox_Validating(object sender, CancelEventArgs e) => ValidateTextBox(sender, e, ValidationUtility.ValidateAddressString);
        private void RemoteAddressTextBox_Validating(object sender, CancelEventArgs e)
        {
            string input = remoteAddressTextBox.Text.Trim();
            if (_serviceHostDestinationRule)
            {
                bool isExactHostname = input.Contains('.') && !input.Contains('*') &&
                    Uri.CheckHostName(input) == UriHostNameType.Dns &&
                    !IPAddressRange.TryParse(input, out _);
                e.Cancel = !PendingConnectionViewModel.IsConcreteDestinationAddress(input) && !isExactHostname;
                errorProvider1.SetError(remoteAddressTextBox, e.Cancel ? "Enter one IP address or exact hostname." : string.Empty);
                return;
            }

            if (string.IsNullOrWhiteSpace(input) || input == "*")
            {
                errorProvider1.SetError(remoteAddressTextBox, string.Empty);
                return;
            }

            var parts = input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                bool isKeyword = new[] { "LocalSubnet", "DNS", "DHCP", "WINS", "DefaultGateway" }.Contains(part, StringComparer.OrdinalIgnoreCase);
                bool isIpOrSubnet = System.Net.IPAddress.TryParse(part, out _) || IPAddressRange.TryParse(part, out _);
                bool isDomain = Uri.CheckHostName(part) == UriHostNameType.Dns;

                if (!isKeyword && !isIpOrSubnet && !isDomain)
                {
                    errorProvider1.SetError(remoteAddressTextBox, $"Invalid format (IP, CIDR, Keyword, or Domain expected): {part}");
                    e.Cancel = true;
                    return;
                }
            }
            errorProvider1.SetError(remoteAddressTextBox, string.Empty);
        }
        private void IcmpTypesAndCodesTextBox_Validating(object sender, CancelEventArgs e) => ValidateTextBox(sender, e, ValidationUtility.ValidateIcmpString);

        private void ProgramGroupBox_Enter(object sender, EventArgs e)
        {

        }
    }
}
