using System;
using System.ComponentModel;
using System.IO;
using System.Windows.Forms;

using MinimalFirewall.TypedObjects;
using DarkModeForms;

namespace MinimalFirewall
{
    public partial class WildcardCreatorForm : Form
    {
        


        public WildcardRule NewRule { get; private set; } = new();
        private DateTimeOffset? _originalIgnoreUntil;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SuspendLayout();

            int instructionHeight = instructionLabel
                .GetPreferredSize(new Size(instructionLabel.Width, 0)).Height;

            MoveControlsBelow(
                instructionLabel,
                Math.Max(0, instructionHeight - instructionLabel.Height));

            instructionLabel.Height = Math.Max(
                instructionLabel.Height,
                instructionHeight);

            FitButtons();
            ResumeLayout(true);
        }

        private void FitButtons()
        {
            static int Grow(Button button, int minimumHeight = 0)
            {
                Size preferred = button.GetPreferredSize(Size.Empty);
                int oldHeight = button.Height;

                button.Size = new Size(
                    Math.Max(button.Width, preferred.Width),
                    Math.Max(button.Height, Math.Max(preferred.Height, minimumHeight)));

                return button.Height - oldHeight;
            }

            int browseRight = browseButton.Right;
            Grow(browseButton, folderPathTextBox.Height);
            browseButton.Location = new Point(
                browseRight - browseButton.Width,
                folderPathTextBox.Top);

            folderPathTextBox.Width = Math.Max(
                20,
                browseButton.Left - 6 - folderPathTextBox.Left);

            int advancedDelta = Grow(advancedButton);
            MoveControlsBelow(advancedButton, advancedDelta);

            int rightMargin = ClientSize.Width - cancelButton.Right;
            int bottomMargin = ClientSize.Height - cancelButton.Bottom;

            int okDelta = Grow(okButton);
            int cancelDelta = Grow(cancelButton);
            int dialogDelta = Math.Max(okDelta, cancelDelta);

            int buttonHeight = Math.Max(okButton.Height, cancelButton.Height);
            okButton.Height = buttonHeight;
            cancelButton.Height = buttonHeight;

            if (dialogDelta > 0)
            {
                ClientSize = new Size(
                    ClientSize.Width,
                    ClientSize.Height + dialogDelta);
            }

            cancelButton.Location = new Point(
                ClientSize.Width - rightMargin - cancelButton.Width,
                ClientSize.Height - bottomMargin - cancelButton.Height);

            okButton.Location = new Point(
                cancelButton.Left - 6 - okButton.Width,
                cancelButton.Top);
        }

        private void MoveControlsBelow(Control source, int delta)
        {
            if (delta <= 0)
            {
                return;
            }

            int oldBottom = source.Bottom;

            foreach (Control control in Controls)
            {
                if (control != source &&
                    control.Top >= oldBottom &&
                    !control.Anchor.HasFlag(AnchorStyles.Bottom))
                {
                    control.Top += delta;
                }
            }

            ClientSize = new Size(
                ClientSize.Width,
                ClientSize.Height + delta);
        }

        public WildcardCreatorForm(WildcardRuleService wildcardRuleService, AppSettings appSettings, WildcardRule? ruleToEdit = null)
        {
            InitializeComponent();

            // Apply Theme
            bool isDark = appSettings.Theme == "Dark" || (appSettings.Theme == "Auto" && Theme.IsSystemDarkMode());
            Theme.Colors = Theme.GetSystemColors(isDark ? 0 : 1);
            Theme.ApplyTitleBarTheme(this.Handle, isDark ? Theme.DisplayMode.DarkMode : Theme.DisplayMode.ClearMode);
            this.BackColor = Theme.Colors.Background;
            ForeColor = Theme.Colors.TextInactive;

            // Force repaint of ComboBox controls to ensure correct colors
            directionCombo.Invalidate();
            protocolComboBox.Invalidate();

            directionCombo.SelectedIndex = 0; // Default to first item
            ignoreDurationCombo.Items.AddRange(IgnoreDurationOptions.Choices.Select(option => option.Label).ToArray());
            ignoreDurationCombo.SelectedIndex = 0;
            protocolComboBox.Items.Clear();
            protocolComboBox.Items.AddRange(new object[] { "Any", "TCP", "UDP" });
            protocolComboBox.SelectedItem = "Any";

            if (ruleToEdit != null)
            {
                Text = "Edit Wildcard Rule";
                PopulateForm(ruleToEdit);
            }
        }

        public WildcardCreatorForm(WildcardRuleService wildcardRuleService, string initialAppPath, AppSettings appSettings)
            : this(wildcardRuleService, appSettings)
        {
            try
            {
                string? dirPath = WildcardRuleService.SuggestFolder(initialAppPath);
                if (!string.IsNullOrEmpty(dirPath))
                {
                    folderPathTextBox.Text = dirPath;
                }
                exeNameTextBox.Text = Path.GetFileName(initialAppPath);
            }
            catch { /* Ignore path parsing errors on init */ }
        }

        private void PopulateForm(WildcardRule rule)
        {
            folderPathTextBox.Text = rule.FolderPath;
            exeNameTextBox.Text = rule.ExeName;

            if (rule.IsIgnore)
            {
                _originalIgnoreUntil = rule.IgnoreUntil;
                if (_originalIgnoreUntil > DateTimeOffset.UtcNow)
                {
                    int index = ignoreDurationCombo.Items.Add("Keep current expiry");
                    ignoreDurationCombo.SelectedIndex = index;
                }
                ignoreRadio.Checked = true;
            }
            else if (rule.Action.StartsWith("Allow", StringComparison.OrdinalIgnoreCase))
            {
                allowRadio.Checked = true;
            }
            else
            {
                blockRadio.Checked = true;
            }

            if (rule.Action.Contains("Inbound", StringComparison.OrdinalIgnoreCase))
            {
                directionCombo.SelectedItem = "Inbound";
            }
            else if (rule.Action.Contains("All", StringComparison.OrdinalIgnoreCase))
            {
                directionCombo.SelectedItem = "All";
            }
            else
            {
                directionCombo.SelectedItem = "Outbound";
            }

            switch (rule.Protocol)
            {
                case 6: protocolComboBox.SelectedItem = "TCP"; break;
                case 17: protocolComboBox.SelectedItem = "UDP"; break;
                default: protocolComboBox.SelectedItem = "Any"; break;
            }

            localPortsTextBox.Text = rule.LocalPorts;
            remotePortsTextBox.Text = rule.RemotePorts;
            remoteAddressTextBox.Text = rule.RemoteAddresses;
        }

        private void ignoreRadio_CheckedChanged(object sender, EventArgs e)
        {
            bool ignore = ignoreRadio.Checked;
            directionCombo.Visible = !ignore;
            ignoreDurationCombo.Visible = ignore;
            if (ignore && advancedGroupBox.Visible)
            {
                advancedButton_Click(advancedButton, EventArgs.Empty);
            }

            advancedButton.Enabled = !ignore;
            actionGroupBox.Text = ignore ? "Action (ignore notifications)" : "Action";
        }

        private void browseButton_Click(object sender, EventArgs e)
        {
            // Start in the folder shown, or its nearest existing parent (the distro for a WSL program).
            string? folder = Environment.ExpandEnvironmentVariables(folderPathTextBox.Text);
            while (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
            using var dialog = new FolderBrowserDialog { InitialDirectory = folder ?? string.Empty };
            if (dialog.ShowDialog() == DialogResult.OK)
            {
                folderPathTextBox.Text = dialog.SelectedPath;
            }
        }

        private void okButton_Click(object sender, EventArgs e)
        {
            errorProvider1.SetError(folderPathTextBox, string.Empty);
            errorProvider1.SetError(localPortsTextBox, string.Empty);
            errorProvider1.SetError(remotePortsTextBox, string.Empty);
            errorProvider1.SetError(remoteAddressTextBox, string.Empty);

            string folderPath = folderPathTextBox.Text;
            string expandedPath = Environment.ExpandEnvironmentVariables(folderPath);

            // --- Validation Logic ---

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                errorProvider1.SetError(folderPathTextBox, "Folder path cannot be empty.");
                return;
            }

            bool isWildcardPath = folderPath.Contains('*') || folderPath.Contains('?');
            if (!isWildcardPath && !Directory.Exists(expandedPath))
            {
                errorProvider1.SetError(folderPathTextBox, "The specified directory does not exist.");
                return;
            }

            if (!ignoreRadio.Checked && !ValidationUtility.ValidatePortString(localPortsTextBox.Text, out string localPortError))
            {
                errorProvider1.SetError(localPortsTextBox, localPortError);
                return;
            }

            if (!ignoreRadio.Checked && !ValidationUtility.ValidatePortString(remotePortsTextBox.Text, out string remotePortError))
            {
                errorProvider1.SetError(remotePortsTextBox, remotePortError);
                return;
            }

            if (!ignoreRadio.Checked && !ValidationUtility.ValidateAddressString(remoteAddressTextBox.Text, out string remoteAddressError))
            {
                errorProvider1.SetError(remoteAddressTextBox, remoteAddressError);
                return;
            }

            // --- Object Creation ---

            NewRule.FolderPath =
                 PathResolver.NormalizePath(folderPath).TrimEnd('\\', '/');

            NewRule.ExeName =
                string.IsNullOrWhiteSpace(exeNameTextBox.Text)
                    ? "*"
                    : exeNameTextBox.Text.Trim();

            if (ignoreRadio.Checked)
            {
                int index = ignoreDurationCombo.SelectedIndex;
                NewRule.Action = WildcardRule.IgnoreAction;
                NewRule.IgnoreUntil = index == IgnoreDurationOptions.Choices.Length
                    ? _originalIgnoreUntil
                    : DateTimeOffset.UtcNow.Add(IgnoreDurationOptions.Choices[index].Duration);
                DialogResult = DialogResult.OK;
                return;
            }

            string action = allowRadio.Checked ? "Allow" : "Block";
            string direction = directionCombo.Text;
            NewRule.Action = $"{action} ({direction})";

            NewRule.Protocol = protocolComboBox.SelectedItem?.ToString() switch
            {
                "TCP" => 6,
                "UDP" => 17,
                _ => 256, 
            };

            // Use "*" if empty
            NewRule.LocalPorts =
                NormalizeAny(localPortsTextBox.Text);

            NewRule.RemotePorts =
                NormalizeAny(remotePortsTextBox.Text);

            NewRule.RemoteAddresses =
                NormalizeAny(remoteAddressTextBox.Text);

            DialogResult = DialogResult.OK;
        }

        private static string NormalizeAny(string? value) =>
            string.IsNullOrWhiteSpace(value) || value.Trim() == "*"
        ? "*"
        : value.Trim();

        private void cancelButton_Click(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
        }

        private void advancedButton_Click(object sender, EventArgs e)
        {
            bool isVisible = advancedGroupBox.Visible;
            advancedGroupBox.Visible = !isVisible;
            Height += isVisible ? -advancedGroupBox.Height : advancedGroupBox.Height;
        }

        // --- Non-Blocking Validation Events ---

        private void ValidatePortTextBox_Validating(object sender, CancelEventArgs e)
        {
            if (sender is TextBox textBox)
            {
                if (!ValidationUtility.ValidatePortString(textBox.Text, out string errorMessage))
                {
                    errorProvider1.SetError(textBox, errorMessage);
                }
                else
                {
                    errorProvider1.SetError(textBox, string.Empty);
                }
            }
        }

        private void remoteAddressTextBox_Validating(object sender, CancelEventArgs e)
        {
            if (sender is TextBox textBox)
            {
                if (!ValidationUtility.ValidateAddressString(textBox.Text, out string errorMessage))
                {
                    errorProvider1.SetError(textBox, errorMessage);
                }
                else
                {
                    errorProvider1.SetError(textBox, string.Empty);
                }
            }
        }
    }
}
