using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;

namespace PcRemote;

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _copyPinItem;
    private readonly ToolStripMenuItem _disconnectAllItem;
    private readonly ToolStripMenuItem _pushUpdateItem;
    private readonly ToolStripMenuItem _pinItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _agyApprovalItem;
    private readonly RemoteServer _server;
    private readonly string _configPath;

    public TrayAppContext()
    {
        string appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PcRemote");
        Directory.CreateDirectory(appDir);
        _configPath = Path.Combine(appDir, "config.json");

        (string? savedPin, bool agyApproval) = LoadConfig();
        _server = new RemoteServer(8765, 8766, savedPin, testMode: false, agyApprovalEnabled: agyApproval);
        _server.ClientsChanged += () => UpdateStatus();
        _server.AutostartChanged += SyncAutostartMenu;
        _server.AgySettingsChanged += SyncAgyMenu;
        _server.ClientAuthenticated += OnClientAuthenticated;
        _server.Start();

        _statusItem = new ToolStripMenuItem { Enabled = false };
        _copyPinItem = new ToolStripMenuItem("", null, OnCopyPin);
        _disconnectAllItem = new ToolStripMenuItem("Tum Baglantilari Kes", null, OnDisconnectAll)
        {
            Enabled = false
        };
        _pushUpdateItem = new ToolStripMenuItem("Telefona Guncelleme Gonder", null, OnPushUpdate)
        {
            Enabled = false
        };
        _pinItem = new ToolStripMenuItem("Ayarlar (PIN / Baslangic)...", null, OnSetPin);
        _autostartItem = new ToolStripMenuItem("Windows ile Baslat", null, OnToggleAutostart)
        {
            Checked = AutostartHelper.IsEnabled()
        };
        _agyApprovalItem = new ToolStripMenuItem("Antigravity Telefon Onayi", null, OnToggleAgyApproval)
        {
            Checked = _server.AgyPhoneApprovalEnabled
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(_copyPinItem);
        menu.Items.Add(_pushUpdateItem);
        menu.Items.Add(_disconnectAllItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_agyApprovalItem);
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
        string pinNotice = string.IsNullOrEmpty(_server.Pin) ? "Kapali" : _server.Pin;
        _trayIcon.ShowBalloonTip(3000, "PC Remote v2.0.0 Calisiyor",
            $"IP: {RemoteServer.GetLocalIp()}:8765 | PIN: {pinNotice}\nSadece yerel ag (LAN) baglantilari kabul edilir.",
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
        _copyPinItem.Text = string.IsNullOrEmpty(_server.Pin)
            ? "PIN: Kapali (Onerilmez)"
            : $"PIN: {_server.Pin} (Kopyala)";
        _copyPinItem.Enabled = !string.IsNullOrEmpty(_server.Pin);
        _disconnectAllItem.Enabled = count > 0;
        _pushUpdateItem.Enabled = count > 0;

        string trayText = $"PC Remote v2.0.0 ({ip}:8765) - {count} bagli";
        _trayIcon.Text = trayText.Length <= 63 ? trayText : trayText[..63];
    }

    private void OnClientAuthenticated(string device, string ip)
    {
        if (_trayIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _trayIcon.ContextMenuStrip.BeginInvoke(() => OnClientAuthenticated(device, ip));
            return;
        }
        _trayIcon.ShowBalloonTip(2000, "Cihaz Baglandi", $"{device} ({ip}) baglandi.", ToolTipIcon.Info);
    }

    private void OnCopyPin(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_server.Pin)) return;
        Clipboard.SetText(_server.Pin);
        _trayIcon.ShowBalloonTip(1500, "PIN Kopyalandi", $"PIN: {_server.Pin}", ToolTipIcon.Info);
    }

    private void OnDisconnectAll(object? sender, EventArgs e)
    {
        _server.DisconnectAllClients();
    }

    private void OnPushUpdate(object? sender, EventArgs e)
    {
        if (_server.PushApkUpdateToClients())
        {
            _trayIcon.ShowBalloonTip(2000, "Guncelleme Gonderildi", "Bagli telefona APK guncelleme bildirimi iletildi.", ToolTipIcon.Info);
        }
        else
        {
            _trayIcon.ShowBalloonTip(2500, "APK Bulunamadi", "PcRemote.apk dosyasini masaustune veya exe yanina koyun.", ToolTipIcon.Warning);
        }
    }

    private static string GeneratePin()
        => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    private void OnSetPin(object? sender, EventArgs e)
    {
        using var form = new Form
        {
            Text = "PC Remote v2.0.0 - Ayarlar",
            Icon = _trayIcon.Icon,
            Width = 340,
            Height = 230,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen
        };

        var secLabel = new Label
        {
            Text = "Guvenlik: Sadece yerel ag (LAN) + HMAC-SHA256 aktif.",
            ForeColor = Color.DarkGreen,
            Left = 14,
            Top = 10,
            Width = 300,
            Height = 18
        };
        var label = new Label
        {
            Text = $"Yerel IP: {RemoteServer.GetLocalIp()}:8765\nPIN (bos birakirsaniz PIN kapatilir - onerilmez):",
            Left = 14,
            Top = 32,
            Width = 300,
            Height = 36
        };
        var box = new TextBox
        {
            Text = _server.Pin ?? "",
            Left = 14,
            Top = 72,
            Width = 210
        };
        var btnNewPin = new Button
        {
            Text = "Yeni PIN",
            Left = 230,
            Top = 70,
            Width = 78
        };
        btnNewPin.Click += (_, _) => box.Text = GeneratePin();

        var chkAutostart = new CheckBox
        {
            Text = "Windows acilinca otomatik baslat",
            Checked = AutostartHelper.IsEnabled(),
            Left = 14,
            Top = 104,
            Width = 294
        };
        var ok = new Button
        {
            Text = "Kaydet",
            DialogResult = DialogResult.OK,
            Left = 152,
            Top = 142,
            Width = 75
        };
        var cancel = new Button
        {
            Text = "Iptal",
            DialogResult = DialogResult.Cancel,
            Left = 233,
            Top = 142,
            Width = 75
        };

        form.Controls.AddRange([secLabel, label, box, btnNewPin, chkAutostart, ok, cancel]);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        if (form.ShowDialog() == DialogResult.OK)
        {
            string val = box.Text.Trim();
            string? oldPin = _server.Pin;
            string? newPin = string.IsNullOrEmpty(val) ? null : val;
            _server.Pin = newPin;
            SavePin(newPin);
            if (!string.Equals(oldPin, newPin, StringComparison.Ordinal))
            {
                _server.DisconnectAllClients();
            }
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

    private void SyncAgyMenu()
    {
        if (_trayIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _trayIcon.ContextMenuStrip.BeginInvoke(SyncAgyMenu);
            return;
        }
        _agyApprovalItem.Checked = _server.AgyPhoneApprovalEnabled;
        SavePin(_server.Pin);
    }

    private void OnToggleAutostart(object? sender, EventArgs e)
    {
        _autostartItem.Checked = AutostartHelper.SetEnabled(!AutostartHelper.IsEnabled());
    }

    private void OnToggleAgyApproval(object? sender, EventArgs e)
    {
        _server.AgyPhoneApprovalEnabled = !_server.AgyPhoneApprovalEnabled;
        _agyApprovalItem.Checked = _server.AgyPhoneApprovalEnabled;
        SavePin(_server.Pin);
    }

    private (string? pin, bool agyApproval) LoadConfig()
    {
        bool agyApproval = true;
        try
        {
            if (File.Exists(_configPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_configPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("agyApproval", out var aa) &&
                    (aa.ValueKind == JsonValueKind.True || aa.ValueKind == JsonValueKind.False))
                {
                    agyApproval = aa.GetBoolean();
                }
                if (root.TryGetProperty("pin", out var p))
                {
                    string? pin = p.GetString();
                    if (!string.IsNullOrWhiteSpace(pin)) return (pin.Trim(), agyApproval);
                }
                if (root.TryGetProperty("pinDisabled", out var dis) && dis.ValueKind == JsonValueKind.True)
                {
                    return (null, agyApproval);
                }
            }
        }
        catch { /* fall through to generate */ }

        string generated = GeneratePin();
        SavePin(generated, agyApproval);
        return (generated, agyApproval);
    }

    private void SavePin(string? pin, bool? agyApprovalOverride = null)
    {
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(new
            {
                pin,
                pinDisabled = string.IsNullOrEmpty(pin),
                agyApproval = agyApprovalOverride ?? _server?.AgyPhoneApprovalEnabled ?? true
            }));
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
