using System.Drawing;
using System.Text.Json;

namespace PcRemote;

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pinItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly RemoteServer _server;
    private readonly string _configPath;

    public TrayAppContext()
    {
        string appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcRemote");
        Directory.CreateDirectory(appDir);
        _configPath = Path.Combine(appDir, "config.json");

        string? savedPin = LoadPin();
        _server = new RemoteServer(8765, 8766, savedPin);
        _server.ClientsChanged += () => UpdateStatus();
        _server.AutostartChanged += SyncAutostartMenu;
        _server.Start();

        _statusItem = new ToolStripMenuItem { Enabled = false };
        _pinItem = new ToolStripMenuItem("Ayarlar (PIN / Baslangic)...", null, OnSetPin);
        _autostartItem = new ToolStripMenuItem("Windows ile Baslat", null, OnToggleAutostart)
        {
            Checked = AutostartHelper.IsEnabled()
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pinItem);
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Cikis", null, OnExit);

        _trayIcon = new NotifyIcon
        {
            Icon = CreateTrayIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };

        UpdateStatus();
        _trayIcon.ShowBalloonTip(2500, "PC Remote v1.3.0 Calisiyor",
            $"IP: {RemoteServer.GetLocalIp()}:8765\nAndroid uygulamasindan baglanabilirsiniz.",
            ToolTipIcon.Info);
    }

    private void UpdateStatus()
    {
        string ip = RemoteServer.GetLocalIp();
        int count = _server.ClientCount;
        string pinState = string.IsNullOrEmpty(_server.Pin) ? "Kapali" : "Acik";
        string text = $"IP: {ip}:8765 | Bagli: {count} | PIN: {pinState}";

        if (_trayIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _trayIcon.ContextMenuStrip.BeginInvoke(UpdateStatus);
            return;
        }

        _statusItem.Text = text;
        _trayIcon.Text = $"PC Remote v1.3.0 ({ip}:8765) - {count} bagli";
    }

    private void OnSetPin(object? sender, EventArgs e)
    {
        using var form = new Form
        {
            Text = "PC Remote v1.3.0 - Ayarlar",
            Icon = _trayIcon.Icon,
            Width = 320,
            Height = 195,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen
        };

        var label = new Label
        {
            Text = $"Yerel IP: {RemoteServer.GetLocalIp()}:8765\nPIN (bos birakirsaniz PIN kapatilir):",
            Left = 14,
            Top = 12,
            Width = 280,
            Height = 36
        };
        var box = new TextBox
        {
            Text = _server.Pin ?? "",
            Left = 14,
            Top = 52,
            Width = 276
        };
        var chkAutostart = new CheckBox
        {
            Text = "Windows acilinca otomatik baslat",
            Checked = AutostartHelper.IsEnabled(),
            Left = 14,
            Top = 82,
            Width = 276
        };
        var ok = new Button
        {
            Text = "Kaydet",
            DialogResult = DialogResult.OK,
            Left = 134,
            Top = 114,
            Width = 75
        };
        var cancel = new Button
        {
            Text = "Iptal",
            DialogResult = DialogResult.Cancel,
            Left = 215,
            Top = 114,
            Width = 75
        };

        form.Controls.AddRange([label, box, chkAutostart, ok, cancel]);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog() == DialogResult.OK)
        {
            string val = box.Text.Trim();
            _server.Pin = string.IsNullOrEmpty(val) ? null : val;
            SavePin(_server.Pin);
            _autostartItem.Checked = AutostartHelper.SetEnabled(chkAutostart.Checked);
            UpdateStatus();
        }
    }

    private void SyncAutostartMenu()
    {
        if (_trayIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _trayIcon.ContextMenuStrip.BeginInvoke(SyncAutostartMenu);
            return;
        }
        _autostartItem.Checked = AutostartHelper.IsEnabled();
    }

    private void OnToggleAutostart(object? sender, EventArgs e)
    {
        _autostartItem.Checked = AutostartHelper.SetEnabled(!AutostartHelper.IsEnabled());
    }

    private string? LoadPin()
    {
        try
        {
            if (!File.Exists(_configPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(_configPath));
            return doc.RootElement.TryGetProperty("pin", out var p) ? p.GetString() : null;
        }
        catch { return null; }
    }

    private void SavePin(string? pin)
    {
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(new { pin }));
        }
        catch { /* ignore */ }
    }

    private static Icon CreateTrayIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var icon = Icon.ExtractAssociatedIcon(exe);
                if (icon != null) return icon;
            }
        }
        catch { /* fallback */ }
        return SystemIcons.Application;
    }

    private void OnExit(object? sender, EventArgs e)
    {
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _server.Dispose();
        ExitThread();
    }
}
