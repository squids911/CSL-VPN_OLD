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
    private readonly System.Windows.Forms.Timer _timer;
    private bool _promptedForCurrentWait;

    public TrayContext()
    {
        _statusItem = new ToolStripMenuItem("CSL VPN: unknown") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        _passwordItem = new ToolStripMenuItem("Enter network password...", null, (_, _) => PromptForNetworkPassword());
        menu.Items.Add(_passwordItem);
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

        if (status != "waiting_for_network_password")
            _promptedForCurrentWait = false;
        else if (!_promptedForCurrentWait)
        {
            _promptedForCurrentWait = true;
            PromptForNetworkPassword();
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
        };
        var ok = new Button
        {
            Text = "Connect",
            DialogResult = DialogResult.OK,
            Location = new Point(222, 96),
            Size = new Size(75, 28),
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(303, 96),
            Size = new Size(75, 28),
        };

        dialog.Controls.AddRange([label, password, ok, cancel]);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        if (password.Text.Length < 12 || password.Text.Any(char.IsControl))
        {
            MessageBox.Show(
                "The network password must contain at least 12 characters.",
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

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _timer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        base.ExitThreadCore();
    }
}
