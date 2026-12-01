using System.Drawing;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace CSL.Vpn.WindowsTray;

/// <summary>Interactive tray UI for client status and first-run network password entry.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private const string EnrollmentPipeName = "CSL.Vpn.NetworkEnrollment";
    private static readonly string StateFile =
        Environment.GetEnvironmentVariable("CSLVPN_STATE_FILE") ?? @"C:\ProgramData\CSL VPN\state.json";

    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _passwordItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly System.Windows.Forms.Timer _timer;
    private bool _promptedForCurrentWait;

    public TrayContext()
    {
        _statusItem = new ToolStripMenuItem("CSL VPN: unknown") { Enabled = false };

        var menu = new ContextMenuStrip
        {
            Renderer = new ToolStripProfessionalRenderer(new DarkColorTable()),
            BackColor = Color.FromArgb(17, 22, 31),
            ForeColor = Color.FromArgb(235, 241, 250),
            ShowImageMargin = false,
            Padding = new Padding(5),
        };
        _statusItem.ForeColor = Color.FromArgb(151, 174, 202);
        menu.Items.Add(_statusItem);
        _passwordItem = new ToolStripMenuItem("Enter network password...", null, (_, _) => PromptForNetworkPassword());
        menu.Items.Add(_passwordItem);
        _updateItem = new ToolStripMenuItem("Check for updates...", null, async (_, _) => await RequestUpdateCheckAsync());
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "CSL VPN",
            ContextMenuStrip = menu,
            Visible = true,
        };

        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var (status, text) = ReadStatus();
        _statusItem.Text = text;
        _passwordItem.Enabled = status != "device_revoked";
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
        _updateItem.Text = ReadUpdateStatus();

        if (status != "waiting_for_network_password")
            _promptedForCurrentWait = false;
        else if (!_promptedForCurrentWait)
        {
            _promptedForCurrentWait = true;
            PromptForNetworkPassword();
        }
    }

    private static string ReadUpdateStatus()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetEnvironmentVariable("CSLVPN_DATA_DIR") ?? @"C:\ProgramData\CSL VPN",
                "updates", "status.json");
            if (!File.Exists(path)) return "Check for updates...";
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusElement)
                ? statusElement.GetString()
                : null;
            var message = root.TryGetProperty("message", out var messageElement)
                ? messageElement.GetString()
                : null;
            return status switch
            {
                "checking" => "Updates: checking...",
                "downloading" => "Updates: downloading...",
                "installing" => "Updates: installing...",
                "current" => "Updates: up to date",
                "error" => "Updates: check failed",
                _ => "Check for updates...",
            };
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return "Check for updates...";
        }
    }

    private static async Task RequestUpdateCheckAsync()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", "CSL.Vpn.Updates", PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(3000);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true);
            await writer.WriteLineAsync("check");
            await writer.FlushAsync();
            MessageBox.Show(
                "The update check has been requested. The installer will run automatically if a newer verified release is available.",
                "CSL VPN", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                "The CSL VPN service is not ready to check for updates. Please try again shortly.",
                "CSL VPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static (string Status, string Text) ReadStatus()
    {
        try
        {
            if (!File.Exists(StateFile))
                return ("unknown", "CSL VPN: agent state not found");

            using var document = JsonDocument.Parse(File.ReadAllText(StateFile));
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusElement)
                ? statusElement.GetString() ?? "unknown"
                : "unknown";
            var address = root.TryGetProperty("address", out var addressElement)
                && addressElement.ValueKind == JsonValueKind.String
                    ? addressElement.GetString()
                    : null;
            var tunnel = root.TryGetProperty("tunnel", out var tunnelElement)
                && tunnelElement.ValueKind == JsonValueKind.String
                    ? tunnelElement.GetString()
                    : null;

            var message = root.TryGetProperty("message", out var messageElement)
                && messageElement.ValueKind == JsonValueKind.String
                    ? messageElement.GetString()
                    : null;
            var statusText = status switch
            {
                "waiting_for_network_password" => "waiting for network password",
                "enrollment_failed" => message ?? "registration failed",
                "device_revoked" => "device revoked — contact administrator",
                "heartbeat_failed" => "control plane unavailable",
                "credential_rejected" => message ?? "credential rejected",
                "connected" => "connected",
                "enrolled" => "registered",
                _ => status.Replace('_', ' '),
            };
            var tunnelText = tunnel is null ? string.Empty : $"; VPN {tunnel}";
            var text = address is null
                ? $"CSL VPN: {statusText}{tunnelText}"
                : $"CSL VPN: {statusText}{tunnelText} ({address})";
            return (status, text);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return ("unknown", "CSL VPN: status unavailable");
        }
    }

    private static void PromptForNetworkPassword()
    {
        using var dialog = new Form
        {
            Text = "CSL VPN — network password",
            BackColor = Color.FromArgb(13, 17, 24),
            ForeColor = Color.FromArgb(235, 241, 250),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = true,
            ClientSize = new Size(390, 142),
        };

        var label = new Label
        {
            Text = "Enter the network password provided by your CSL VPN administrator:",
            ForeColor = Color.FromArgb(205, 216, 231),
            BackColor = Color.FromArgb(13, 17, 24),
            AutoSize = false,
            Location = new Point(12, 12),
            Size = new Size(366, 36),
        };
        var password = new TextBox
        {
            Location = new Point(12, 54),
            Size = new Size(366, 24),
            UseSystemPasswordChar = true,
            MaxLength = 256,
            BackColor = Color.FromArgb(25, 32, 44),
            ForeColor = Color.FromArgb(245, 248, 255),
            BorderStyle = BorderStyle.FixedSingle,
        };
        var ok = new Button
        {
            Text = "Connect",
            BackColor = Color.FromArgb(45, 93, 150),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            DialogResult = DialogResult.OK,
            Location = new Point(222, 96),
            Size = new Size(75, 28),
        };
        var cancel = new Button
        {
            Text = "Cancel",
            BackColor = Color.FromArgb(35, 43, 56),
            ForeColor = Color.FromArgb(225, 233, 244),
            FlatStyle = FlatStyle.Flat,
            DialogResult = DialogResult.Cancel,
            Location = new Point(303, 96),
            Size = new Size(75, 28),
        };

        dialog.Controls.AddRange([label, password, ok, cancel]);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        if (password.Text.Length < 8 || password.Text.Any(char.IsControl))
        {
            MessageBox.Show(
                "The network password must contain at least 8 printable characters.",
                "CSL VPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", EnrollmentPipeName, PipeDirection.Out, PipeOptions.None);
            pipe.Connect(5000);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true);
            writer.WriteLine(password.Text);
            writer.Flush();
            MessageBox.Show(
                "Password sent securely to the CSL VPN service. Enrollment will continue automatically.",
                "CSL VPN", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                "The CSL VPN service is not ready to receive the password. Please try again in a few seconds.",
                "CSL VPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }


    private sealed class DarkColorTable : ProfessionalColorTable
    {
        private static readonly Color Background = Color.FromArgb(17, 22, 31);
        private static readonly Color Surface = Color.FromArgb(25, 32, 44);
        private static readonly Color Highlight = Color.FromArgb(39, 61, 88);
        private static readonly Color Border = Color.FromArgb(48, 62, 82);

        public override Color ToolStripDropDownBackground => Background;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => Highlight;
        public override Color MenuItemSelectedGradientBegin => Highlight;
        public override Color MenuItemSelectedGradientEnd => Highlight;
        public override Color MenuItemPressedGradientBegin => Surface;
        public override Color MenuItemPressedGradientMiddle => Surface;
        public override Color MenuItemPressedGradientEnd => Surface;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Background;
        public override Color ToolStripBorder => Border;
        public override Color ToolStripGradientBegin => Background;
        public override Color ToolStripGradientMiddle => Background;
        public override Color ToolStripGradientEnd => Background;
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _timer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        base.ExitThreadCore();
    }
}
