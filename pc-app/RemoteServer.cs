using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcRemote;

internal sealed class RemoteServer : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxClients = 4;
    private const int MaxAuthFailures = 5;
    private const int LockoutSeconds = 60;

    private readonly record struct AuthFailEntry(int Count, DateTime LockUntilUtc);
    private sealed record HttpRequestHead(
        string Method,
        string Path,
        string? WsKey,
        string? HookSecret,
        int ContentLength,
        byte[] InitialBodyBytes);

    private readonly int _port;
    private readonly int _discoveryPort;
    private readonly bool _testMode;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<uint, IPAddress> _udpTokens = new();
    private readonly ConcurrentDictionary<uint, Func<string, Task>> _authenticatedSenders = new();
    private readonly ConcurrentDictionary<uint, TcpClient> _activeClients = new();
    private readonly ConcurrentDictionary<IPAddress, AuthFailEntry> _authFailures = new();
    private readonly ConcurrentDictionary<string, (IPAddress AllowedIp, DateTime ExpiresUtc)> _apkDownloadTokens = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pendingAgyApprovals = new();
    private readonly CursorSmoother _smoother = new();
    private readonly string _hookSecret;
    private TcpListener? _tcpListener;
    private UdpClient? _udpDiscovery;
    private IDisposable? _ghelperWatcher;
    private IDisposable? _apkWatcher;
    private int _clientCount;

    public string? Pin { get; set; }
    public bool AgyPhoneApprovalEnabled { get; set; } = true;
    public int ClientCount => Volatile.Read(ref _clientCount);
    public event Action? ClientsChanged;
    public event Action? AutostartChanged;
    public event Action? AgySettingsChanged;
    public event Action<string, string>? ClientAuthenticated;

    public RemoteServer(int port = 8765, int discoveryPort = 8766, string? pin = null, bool testMode = false, bool agyApprovalEnabled = true)
    {
        _port = port;
        _discoveryPort = discoveryPort;
        _testMode = testMode;
        AgyPhoneApprovalEnabled = agyApprovalEnabled;
        Pin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();
        _hookSecret = LoadOrCreateHookSecret();
    }

    private static string LoadOrCreateHookSecret()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PcRemote");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "hook_secret");
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 32) return existing;
            }
            string generated = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            File.WriteAllText(path, generated);
            return generated;
        }
        catch
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        }
    }

    public void Start()
    {
        _tcpListener = new TcpListener(IPAddress.Any, _port);
        _tcpListener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

        _udpDiscovery = new UdpClient(_discoveryPort);
        _ = Task.Run(() => DiscoveryLoopAsync(_cts.Token));

        _ghelperWatcher = GHelperController.WatchChanges(BroadcastGHelperState);
        _apkWatcher = ApkUpdateHelper.WatchApkChanges(info => BroadcastApkUpdate(info, force: false));
    }

    public bool PushApkUpdateToClients()
    {
        var info = ApkUpdateHelper.FindLatestApk();
        if (info == null) return false;
        BroadcastApkUpdate(info, force: true);
        return true;
    }

    private void BroadcastApkUpdate(ApkUpdateInfo info, bool force)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "apk_update_available",
            versionCode = info.VersionCode,
            versionName = info.VersionName,
            size = info.Size,
            sha256 = info.Sha256,
            force
        });
        foreach (var sender in _authenticatedSenders.Values)
            _ = sender(json);
    }

    private static async Task SendApkUpdateStateAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct, bool force, bool notifyIfNone)
    {
        try
        {
            var info = ApkUpdateHelper.FindLatestApk();
            if (info == null)
            {
                if (notifyIfNone)
                    await SendWsTextAsync(stream, writeLock, "{\"type\":\"apk_update_none\"}", ct);
                return;
            }
            string json = JsonSerializer.Serialize(new
            {
                type = "apk_update_available",
                versionCode = info.VersionCode,
                versionName = info.VersionName,
                size = info.Size,
                sha256 = info.Sha256,
                force
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private async Task HandleApkDownloadAsync(NetworkStream stream, string rawPath, IPAddress remoteIp, CancellationToken ct)
    {
        string token = "";
        int qIdx = rawPath.IndexOf('?');
        if (qIdx >= 0 && qIdx + 1 < rawPath.Length)
        {
            foreach (var part in rawPath[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("token=", StringComparison.Ordinal))
                {
                    token = part["token=".Length..];
                    break;
                }
            }
        }

        // Prune expired download tokens
        DateTime now = DateTime.UtcNow;
        foreach (var kv in _apkDownloadTokens)
        {
            if (now > kv.Value.ExpiresUtc)
                _apkDownloadTokens.TryRemove(kv.Key, out _);
        }

        if (token.Length == 0
            || !_apkDownloadTokens.TryGetValue(token, out var entry)
            || !entry.AllowedIp.Equals(remoteIp)
            || now > entry.ExpiresUtc)
        {
            byte[] forbidden = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
            try { await stream.WriteAsync(forbidden, ct); } catch { /* ignore */ }
            return;
        }

        var info = ApkUpdateHelper.FindLatestApk();
        if (info == null || !File.Exists(info.FilePath))
        {
            byte[] notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n");
            try { await stream.WriteAsync(notFound, ct); } catch { /* ignore */ }
            return;
        }

        try
        {
            await using var fs = new FileStream(info.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            string headers =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/vnd.android.package-archive\r\n" +
                $"Content-Length: {fs.Length}\r\n" +
                $"X-Apk-Sha256: {info.Sha256}\r\n" +
                "Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await fs.CopyToAsync(stream, 65536, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private void BroadcastGHelperState(GHelperState state)
    {
        string json = JsonSerializer.Serialize(new
        {
            type = "ghelper_state",
            installed = state.Installed,
            modeId = state.ModeId,
            modeName = state.ModeName
        });
        foreach (var sender in _authenticatedSenders.Values)
            _ = sender(json);
    }

    public static string GetLocalIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("10.255.255.255", 1);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    private static IPAddress NormalizeIp(IPAddress ip)
        => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public static bool IsLanOrLoopback(IPAddress ip)
    {
        ip = NormalizeIp(ip);
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            byte[] b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private static string GenerateNonce()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    private static string SanitizeDeviceName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Android";
        string cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return "Android";
        return cleaned.Length <= 40 ? cleaned : cleaned[..40];
    }

    private static bool TryFromHex(string hex, out byte[] bytes)
    {
        bytes = [];
        if (hex.Length == 0 || (hex.Length & 1) != 0) return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void DisconnectAllClients()
    {
        _udpTokens.Clear();
        _authenticatedSenders.Clear();
        foreach (var client in _activeClients.Values)
        {
            try { client.Close(); } catch { /* ignore */ }
        }
    }

    private static uint GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        uint token = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return token == 0 ? 1u : token;
    }

    private async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udpDiscovery != null)
        {
            try
            {
                var result = await _udpDiscovery.ReceiveAsync(ct);
                if (!IsLanOrLoopback(result.RemoteEndPoint.Address)) continue;

                byte[] buf = result.Buffer;
                if (buf.Length == 10 && buf[0] == 0xFE)
                {
                    uint token = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(1, 4));
                    var senderIp = NormalizeIp(result.RemoteEndPoint.Address);
                    if (_udpTokens.TryGetValue(token, out var allowedIp) && allowedIp.Equals(senderIp))
                    {
                        byte op = buf[5];
                        short dx = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(6, 2));
                        short dy = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(8, 2));
                        if (op == 1) _smoother.AddDelta(dx, dy);
                        else if (op == 2) WinInput.ScrollRaw(dx, dy);
                        else if (op == 0) await _udpDiscovery.SendAsync(buf.AsMemory(0, 6), result.RemoteEndPoint, ct);
                    }
                    continue;
                }

                string msg = Encoding.UTF8.GetString(buf);
                if (msg == "PC_REMOTE_DISCOVER")
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        name = Environment.MachineName,
                        port = _port,
                        pinRequired = !string.IsNullOrEmpty(Pin)
                    });
                    await _udpDiscovery.SendAsync(payload, result.RemoteEndPoint, ct);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* ignore transient UDP errors */ }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _tcpListener != null)
        {
            try
            {
                var client = await _tcpListener.AcceptTcpClientAsync(ct);
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remoteIp == null || !IsLanOrLoopback(remoteIp))
                {
                    client.Dispose();
                    continue;
                }
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { /* ignore */ }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var remoteEndpoint = client.Client.RemoteEndPoint as IPEndPoint;
        if (remoteEndpoint == null)
        {
            client.Dispose();
            return;
        }
        IPAddress remoteIp = NormalizeIp(remoteEndpoint.Address);

        using (client)
        await using (var stream = client.GetStream())
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
            var req = await ReadHttpRequestAsync(stream, handshakeCts.Token);
            if (req == null) return;

            if (req.Method == "GET" && req.Path.StartsWith("/apk?", StringComparison.Ordinal))
            {
                await HandleApkDownloadAsync(stream, req.Path, remoteIp, ct);
                return;
            }

            if (req.Method == "POST" && (req.Path == "/hook" || req.Path.StartsWith("/hook?", StringComparison.Ordinal)))
            {
                await HandleHookPostAsync(stream, req, remoteIp, ct);
                return;
            }

            if (req.WsKey == null || ClientCount >= MaxClients) return;

            byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(req.WsKey + WsGuid));
            string accept = Convert.ToBase64String(hash);
            string handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);

            Interlocked.Increment(ref _clientCount);
            ClientsChanged?.Invoke();

            uint udpToken = GenerateToken();
            _activeClients[udpToken] = client;
            var hdrBuf = new byte[2];
            var maskBuf = new byte[4];
            using var writeLock = new SemaphoreSlim(1, 1);
            using var screenStreamer = new ScreenStreamer();

            try
            {
                using var readStream = new BufferedStream(stream, 8192);
                bool authenticated = string.IsNullOrEmpty(Pin);
                bool notifiedDevice = false;
                string authNonce = GenerateNonce();
                if (authenticated)
                {
                    _udpTokens[udpToken] = remoteIp;
                    _authenticatedSenders[udpToken] = text => SendWsTextAsync(stream, writeLock, text, ct);
                    await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                    {
                        type = "auth_required",
                        required = false,
                        version = "2.0.0",
                        udpToken,
                        udpPort = _discoveryPort
                    }), ct);
                    await SendGHelperStateAsync(stream, writeLock, ct);
                    await SendAudioStateAsync(stream, writeLock, ct);
                    _ = Task.Run(() => SendPcSettingsAsync(stream, writeLock, ct), ct);
                    _ = Task.Run(() => SendBrightnessStateAsync(stream, writeLock, ct), ct);
                    _ = Task.Run(() => SendApkUpdateStateAsync(stream, writeLock, ct, force: false, notifyIfNone: false), ct);
                }
                else
                {
                    await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                    {
                        type = "auth_required",
                        required = true,
                        nonce = authNonce,
                        version = "2.0.0"
                    }), ct);
                }

                while (!ct.IsCancellationRequested)
                {
                    var frame = await ReadWsFrameAsync(readStream, hdrBuf, maskBuf, ct);
                    if (frame == null) break;

                    (byte opcode, byte[] payload) = frame.Value;
                    if (opcode == 0x8)
                    {
                        await SendWsFrameAsync(stream, writeLock, 0x8, [], ct);
                        break;
                    }
                    if (opcode == 0x9)
                    {
                        await SendWsFrameAsync(stream, writeLock, 0xA, payload, ct);
                        continue;
                    }
                    if (opcode == 0x2)
                    {
                        if (authenticated && payload.Length == 5)
                        {
                            byte op = payload[0];
                            if (op == 3)
                            {
                                ushort absX = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(1, 2));
                                ushort absY = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(3, 2));
                                _smoother.FlushImmediate();
                                WinInput.MoveMouseAbsoluteRaw(absX, absY);
                            }
                            else
                            {
                                short dx = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(1, 2));
                                short dy = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(3, 2));
                                if (op == 1) _smoother.AddDelta(dx, dy);
                                else if (op == 2) WinInput.ScrollRaw(dx, dy);
                            }
                        }
                        continue;
                    }
                    if (opcode != 0x1) continue;

                    HandleMessage(payload, ref authenticated, ref notifiedDevice, ref authNonce, remoteIp, udpToken, stream, writeLock, screenStreamer, ct);
                }
            }
            finally
            {
                _activeClients.TryRemove(udpToken, out _);
                _authenticatedSenders.TryRemove(udpToken, out _);
                _udpTokens.TryRemove(udpToken, out _);
                Interlocked.Decrement(ref _clientCount);
                ClientsChanged?.Invoke();
            }
        }
    }

    private static async Task SendAudioStateAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            var state = AudioController.GetAudioState();
            string json = JsonSerializer.Serialize(new
            {
                type = "audio_state",
                volume = state.Volume,
                muted = state.Muted,
                devices = state.Devices.Select(d => new { id = d.Id, name = d.Name, active = d.Active })
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private sealed record WolAdapterInfo(string Name, string Mac, string BroadcastIp, bool IsActive, bool IsUp);

    private static List<WolAdapterInfo> GetWolAdapters()
    {
        var list = new List<WolAdapterInfo>();
        string activeIp = GetLocalIp();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
                    continue;

                string name = ni.Name;
                string desc = ni.Description;
                if (name.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("-WFP ", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("-Npcap", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("-QoS ", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("-VirtualBox", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Filter", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Npcap", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Scheduler", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Kernel Debug", StringComparison.OrdinalIgnoreCase))
                    continue;

                byte[] macBytes = ni.GetPhysicalAddress().GetAddressBytes();
                if (macBytes.Length != 6 || macBytes.All(b => b == 0))
                    continue;

                string mac = string.Join(":", macBytes.Select(b => b.ToString("X2")));
                string broadcast = "255.255.255.255";
                bool isActive = false;

                try
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ua.Address.ToString() == activeIp) isActive = true;

                        if (ua.IPv4Mask != null)
                        {
                            byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                            if (maskBytes.Length == 4 && maskBytes.Any(b => b != 0))
                            {
                                byte[] ipBytes = ua.Address.GetAddressBytes();
                                var bcast = new byte[4];
                                for (int i = 0; i < 4; i++)
                                    bcast[i] = (byte)(ipBytes[i] | (byte)~maskBytes[i]);
                                broadcast = new IPAddress(bcast).ToString();
                            }
                        }
                        if (isActive) break;
                    }
                }
                catch { /* ignore adapter IP property errors */ }

                bool isUp = ni.OperationalStatus == OperationalStatus.Up;
                list.Add(new WolAdapterInfo(name, mac, broadcast, isActive, isUp));
            }
        }
        catch { /* ignore */ }

        return list
            .OrderByDescending(a => a.IsActive)
            .ThenByDescending(a => a.IsUp)
            .GroupBy(a => a.Mac)
            .Select(g => g.First())
            .Take(8)
            .ToList();
    }

    private async Task SendPcSettingsAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            var adapters = GetWolAdapters();
            var primary = adapters.FirstOrDefault();
            string json = JsonSerializer.Serialize(new
            {
                type = "pc_settings",
                autostart = AutostartHelper.IsEnabled(),
                agyApproval = AgyPhoneApprovalEnabled,
                mac = primary?.Mac ?? "",
                broadcastIp = primary?.BroadcastIp ?? "255.255.255.255",
                wolAdapters = adapters.Select(a => new { name = a.Name, mac = a.Mac, broadcastIp = a.BroadcastIp })
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private void BroadcastAgyJson(string json)
    {
        foreach (var sender in _authenticatedSenders.Values)
            _ = sender(json);
    }

    private static async Task WriteHttpJsonAsync(NetworkStream stream, int statusCode, string reason, string jsonBody, CancellationToken ct)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        string hdr =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
            if (bodyBytes.Length > 0)
                await stream.WriteAsync(bodyBytes, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private async Task HandleHookPostAsync(NetworkStream stream, HttpRequestHead req, IPAddress remoteIp, CancellationToken ct)
    {
        bool secretOk = false;
        if (!string.IsNullOrEmpty(req.HookSecret))
        {
            byte[] a = Encoding.ASCII.GetBytes(req.HookSecret);
            byte[] b = Encoding.ASCII.GetBytes(_hookSecret);
            secretOk = a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        if (!IPAddress.IsLoopback(remoteIp) || !secretOk)
        {
            await WriteHttpJsonAsync(stream, 403, "Forbidden", "{\"error\":\"forbidden\"}", ct);
            return;
        }

        if (req.ContentLength < 0 || req.ContentLength > 65_536)
        {
            await WriteHttpJsonAsync(stream, 400, "Bad Request", "{\"error\":\"bad_length\"}", ct);
            return;
        }

        byte[] body = new byte[req.ContentLength];
        int copied = Math.Min(req.InitialBodyBytes.Length, body.Length);
        if (copied > 0)
            Buffer.BlockCopy(req.InitialBodyBytes, 0, body, 0, copied);

        int offset = copied;
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyCts.CancelAfter(TimeSpan.FromSeconds(5));
        while (offset < body.Length)
        {
            int n;
            try { n = await stream.ReadAsync(body.AsMemory(offset, body.Length - offset), bodyCts.Token); }
            catch { await WriteHttpJsonAsync(stream, 400, "Bad Request", "{}", ct); return; }
            if (n == 0) break;
            offset += n;
        }

        try
        {
            using var doc = JsonDocument.Parse(body.AsMemory(0, offset));
            var root = doc.RootElement;
            string ev = root.TryGetProperty("event", out var evP) ? evP.GetString() ?? "" : "";
            string project = root.TryGetProperty("project", out var prP) ? prP.GetString() ?? "" : "";
            string summary = root.TryGetProperty("summary", out var smP) ? smP.GetString() ?? "" : "";
            string bodyText = root.TryGetProperty("body", out var bdP) ? bdP.GetString() ?? "" : "";
            string title = root.TryGetProperty("title", out var ttP) ? ttP.GetString() ?? "" : "";
            string reason = root.TryGetProperty("reason", out var rsP) ? rsP.GetString() ?? "" : "";
            string error = root.TryGetProperty("error", out var erP) ? erP.GetString() ?? "" : "";
            string prompt = root.TryGetProperty("prompt", out var pmP) ? pmP.GetString() ?? "" : "";
            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (ev == "stop")
            {
                if (!_authenticatedSenders.IsEmpty)
                {
                    BroadcastAgyJson(JsonSerializer.Serialize(new
                    {
                        type = "agy_event",
                        kind = "stop",
                        project,
                        reason,
                        error,
                        summary,
                        prompt,
                        ts
                    }));
                }
                await WriteHttpJsonAsync(stream, 200, "OK", "{}", ct);
                return;
            }

            if (ev is "approval" or "question")
            {
                if (_authenticatedSenders.IsEmpty || !AgyPhoneApprovalEnabled)
                {
                    if (!_authenticatedSenders.IsEmpty)
                    {
                        BroadcastAgyJson(JsonSerializer.Serialize(new
                        {
                            type = "agy_event",
                            kind = ev,
                            project,
                            title,
                            summary = summary.Length > 0 ? summary : bodyText,
                            prompt,
                            ts
                        }));
                    }
                    await WriteHttpJsonAsync(stream, 200, "OK", "{\"decision\":\"ask\"}", ct);
                    return;
                }

                string[] options = [];
                if (root.TryGetProperty("options", out var opP) && opP.ValueKind == JsonValueKind.Array)
                {
                    options = opP.EnumerateArray()
                        .Select(x => x.GetString() ?? "")
                        .Where(x => x.Length > 0)
                        .Take(10)
                        .ToArray();
                }

                string reqId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingAgyApprovals[reqId] = tcs;

                BroadcastAgyJson(JsonSerializer.Serialize(new
                {
                    type = "agy_prompt",
                    id = reqId,
                    kind = ev,
                    project,
                    title,
                    body = bodyText,
                    summary,
                    options,
                    ts
                }));

                string responseJson = "{\"decision\":\"ask\"}";
                try
                {
                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(105), ct);
                    var completed = await Task.WhenAny(tcs.Task, timeoutTask);
                    if (completed == tcs.Task)
                    {
                        responseJson = await tcs.Task;
                    }
                    else
                    {
                        BroadcastAgyJson(JsonSerializer.Serialize(new { type = "agy_prompt_resolved", id = reqId }));
                    }
                }
                catch { /* cancelled -> ask */ }
                finally
                {
                    _pendingAgyApprovals.TryRemove(reqId, out _);
                }

                await WriteHttpJsonAsync(stream, 200, "OK", responseJson, ct);
                return;
            }

            await WriteHttpJsonAsync(stream, 200, "OK", "{}", ct);
        }
        catch
        {
            await WriteHttpJsonAsync(stream, 200, "OK", "{}", ct);
        }
    }

    private static async Task SendGHelperStateAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            var state = GHelperController.GetState();
            string json = JsonSerializer.Serialize(new
            {
                type = "ghelper_state",
                installed = state.Installed,
                modeId = state.ModeId,
                modeName = state.ModeName
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private static async Task SendSystemStatusAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            var s = SystemStatusController.GetSnapshot();
            string json = JsonSerializer.Serialize(new
            {
                type = "system_status",
                cpu = s.CpuPercent,
                ramPercent = s.RamPercent,
                ramUsedGb = s.RamUsedGb,
                ramTotalGb = s.RamTotalGb,
                battery = s.BatteryPercent,
                charging = s.BatteryCharging,
                mediaTitle = s.MediaTitle,
                mediaApp = s.MediaApp,
                shutdownRemainingSec = s.ShutdownRemainingSec
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private static async Task SendBrightnessStateAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct, BrightnessState? state = null)
    {
        try
        {
            var s = state ?? BrightnessController.GetState();
            string json = JsonSerializer.Serialize(new
            {
                type = "brightness_state",
                supported = s.Supported,
                level = s.Level
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
    }

    private void HandleMessage(byte[] payload, ref bool authenticated, ref bool notifiedDevice, ref string authNonce, IPAddress remoteIp, uint udpToken, NetworkStream stream, SemaphoreSlim writeLock, ScreenStreamer screenStreamer, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            string? type = typeProp.GetString();

            if (!authenticated)
            {
                if (type == "auth")
                {
                    if (_authFailures.TryGetValue(remoteIp, out var entry) && DateTime.UtcNow < entry.LockUntilUtc)
                    {
                        int secs = Math.Max(1, (int)Math.Ceiling((entry.LockUntilUtc - DateTime.UtcNow).TotalSeconds));
                        _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "auth_locked",
                            seconds = secs
                        }), ct);
                        return;
                    }

                    byte[] expectedMac = HMACSHA256.HashData(
                        Encoding.UTF8.GetBytes(Pin ?? ""),
                        Encoding.UTF8.GetBytes(authNonce));
                    string providedHmac = root.TryGetProperty("hmac", out var hP) ? hP.GetString() ?? "" : "";

                    bool matched = providedHmac.Length == 64
                        && TryFromHex(providedHmac, out byte[] providedMac)
                        && providedMac.Length == expectedMac.Length
                        && CryptographicOperations.FixedTimeEquals(providedMac, expectedMac);

                    if (matched)
                    {
                        _authFailures.TryRemove(remoteIp, out _);
                        authenticated = true;
                        notifiedDevice = true;
                        _udpTokens[udpToken] = remoteIp;
                        _authenticatedSenders[udpToken] = text => SendWsTextAsync(stream, writeLock, text, ct);

                        string deviceName = SanitizeDeviceName(root.TryGetProperty("device", out var dP) ? dP.GetString() : null);
                        ClientAuthenticated?.Invoke(deviceName, remoteIp.ToString());

                        _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "auth_ok",
                            version = "2.0.0",
                            udpToken,
                            udpPort = _discoveryPort
                        }), ct);
                        _ = SendGHelperStateAsync(stream, writeLock, ct);
                        _ = SendAudioStateAsync(stream, writeLock, ct);
                        _ = Task.Run(() => SendPcSettingsAsync(stream, writeLock, ct), ct);
                        _ = Task.Run(() => SendBrightnessStateAsync(stream, writeLock, ct), ct);
                        _ = Task.Run(() => SendApkUpdateStateAsync(stream, writeLock, ct, force: false, notifyIfNone: false), ct);
                    }
                    else
                    {
                        authNonce = GenerateNonce();
                        int prevCount = _authFailures.TryGetValue(remoteIp, out var prev) && prev.LockUntilUtc == DateTime.MinValue
                            ? prev.Count
                            : 0;
                        int newCount = prevCount + 1;
                        if (newCount >= MaxAuthFailures)
                        {
                            _authFailures[remoteIp] = new AuthFailEntry(0, DateTime.UtcNow.AddSeconds(LockoutSeconds));
                            _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                            {
                                type = "auth_locked",
                                seconds = LockoutSeconds
                            }), ct);
                        }
                        else
                        {
                            _authFailures[remoteIp] = new AuthFailEntry(newCount, DateTime.MinValue);
                            _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                            {
                                type = "auth_fail",
                                remaining = MaxAuthFailures - newCount,
                                nonce = authNonce
                            }), ct);
                        }
                    }
                }
                return;
            }

            if (type == "hello")
            {
                if (!notifiedDevice)
                {
                    notifiedDevice = true;
                    string deviceName = SanitizeDeviceName(root.TryGetProperty("device", out var dP) ? dP.GetString() : null);
                    ClientAuthenticated?.Invoke(deviceName, remoteIp.ToString());
                }
                return;
            }

            switch (type)
            {
                case "move":
                    int dx = root.TryGetProperty("dx", out var dxP) ? dxP.GetInt32() : 0;
                    int dy = root.TryGetProperty("dy", out var dyP) ? dyP.GetInt32() : 0;
                    _smoother.AddDelta(dx, dy);
                    break;

                case "mouse":
                    string btn = root.TryGetProperty("button", out var bP) ? bP.GetString() ?? "left" : "left";
                    string act = root.TryGetProperty("action", out var aP) ? aP.GetString() ?? "click" : "click";
                    _smoother.FlushImmediate();
                    WinInput.MouseButton(btn, act);
                    break;

                case "scroll":
                    int sdx = root.TryGetProperty("dx", out var sdxP) ? sdxP.GetInt32() : 0;
                    int sdy = root.TryGetProperty("dy", out var sdyP) ? sdyP.GetInt32() : 0;
                    WinInput.Scroll(sdx, sdy);
                    break;

                case "text":
                    string txt = root.TryGetProperty("text", out var tP) ? tP.GetString() ?? "" : "";
                    WinInput.TypeText(txt);
                    break;

                case "key":
                    string key = root.TryGetProperty("key", out var kP) ? kP.GetString() ?? "" : "";
                    string[]? mods = null;
                    if (root.TryGetProperty("mods", out var mP) && mP.ValueKind == JsonValueKind.Array)
                    {
                        mods = mP.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                    }
                    WinInput.SendKey(key, mods);
                    break;

                case "media":
                    string mAct = root.TryGetProperty("action", out var maP) ? maP.GetString() ?? "" : "";
                    if (mAct is "media_play_pause" or "media_next" or "media_prev" or "media_stop"
                        or "vol_up" or "vol_down" or "vol_mute")
                    {
                        WinInput.SendKey(mAct);
                        if (mAct is "vol_up" or "vol_down" or "vol_mute")
                        {
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(50, ct);
                                await SendAudioStateAsync(stream, writeLock, ct);
                            }, ct);
                        }
                    }
                    break;

                case "get_audio":
                    _ = SendAudioStateAsync(stream, writeLock, ct);
                    break;

                case "set_volume":
                    if (root.TryGetProperty("level", out var lvlP))
                        AudioController.SetVolume(lvlP.GetInt32());
                    break;

                case "toggle_mute":
                    AudioController.ToggleMute();
                    _ = SendAudioStateAsync(stream, writeLock, ct);
                    break;

                case "set_audio_device":
                    string devId = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                    AudioController.SetDefaultOutputDevice(devId);
                    _ = SendAudioStateAsync(stream, writeLock, ct);
                    break;

                case "get_pc_settings":
                    _ = SendPcSettingsAsync(stream, writeLock, ct);
                    break;

                case "set_autostart":
                    bool enabled = root.TryGetProperty("enabled", out var enP) && enP.ValueKind == JsonValueKind.True;
                    AutostartHelper.SetEnabled(enabled);
                    AutostartChanged?.Invoke();
                    _ = SendPcSettingsAsync(stream, writeLock, ct);
                    break;

                case "get_ghelper":
                    _ = SendGHelperStateAsync(stream, writeLock, ct);
                    break;

                case "cycle_ghelper_mode":
                    int beforeId = GHelperController.GetState().ModeId;
                    GHelperController.CycleMode();
                    _ = Task.Run(async () =>
                    {
                        for (int i = 0; i < 18; i++)
                        {
                            await Task.Delay(80, ct);
                            var st = GHelperController.GetState();
                            if (st.ModeId != beforeId)
                            {
                                await SendGHelperStateAsync(stream, writeLock, ct);
                                return;
                            }
                        }
                        await SendGHelperStateAsync(stream, writeLock, ct);
                    }, ct);
                    break;

                case "screen_start":
                    int maxW = root.TryGetProperty("maxWidth", out var mwP) ? mwP.GetInt32() : 1280;
                    int qual = root.TryGetProperty("quality", out var qP) ? qP.GetInt32() : 55;
                    int fps = root.TryGetProperty("fps", out var fP) ? fP.GetInt32() : 25;
                    screenStreamer.Start(
                        maxW,
                        qual,
                        fps,
                        (frameBytes, token) => SendWsFrameAsync(stream, writeLock, 0x2, frameBytes, token),
                        ct,
                        allowTestFallback: _testMode);
                    break;

                case "screen_stop":
                    screenStreamer.Stop();
                    break;

                case "touch_abs":
                    double nx = root.TryGetProperty("x", out var txP) ? txP.GetDouble() : 0.5;
                    double ny = root.TryGetProperty("y", out var tyP) ? tyP.GetDouble() : 0.5;
                    string tAct = root.TryGetProperty("action", out var taP) ? taP.GetString() ?? "click" : "click";
                    _smoother.FlushImmediate();
                    WinInput.MoveMouseAbsolute(nx, ny);
                    switch (tAct)
                    {
                        case "down":
                            WinInput.MouseButton("left", "down");
                            break;
                        case "up":
                            WinInput.MouseButton("left", "up");
                            break;
                        case "click":
                            WinInput.MouseButton("left", "click");
                            break;
                        case "right_click":
                            WinInput.MouseButton("right", "click");
                            break;
                        case "double_click":
                            WinInput.MouseButton("left", "click");
                            WinInput.MouseButton("left", "click");
                            break;
                    }
                    break;

                case "get_brightness":
                    _ = Task.Run(() => SendBrightnessStateAsync(stream, writeLock, ct), ct);
                    break;

                case "set_brightness":
                    if (root.TryGetProperty("level", out var bLvlP))
                    {
                        BrightnessController.SetBrightness(
                            bLvlP.GetInt32(),
                            st => _ = SendBrightnessStateAsync(stream, writeLock, ct, st));
                    }
                    break;

                case "step_brightness":
                    if (root.TryGetProperty("delta", out var bDelP))
                    {
                        BrightnessController.StepBrightness(
                            bDelP.GetInt32(),
                            st => _ = SendBrightnessStateAsync(stream, writeLock, ct, st));
                    }
                    break;

                case "clipboard_set":
                    string clipText = root.TryGetProperty("text", out var ctP) ? ctP.GetString() ?? "" : "";
                    bool clipPaste = root.TryGetProperty("paste", out var cpP) && cpP.ValueKind == JsonValueKind.True;
                    _ = Task.Run(async () =>
                    {
                        bool ok = ClipboardController.SetText(clipText);
                        if (ok && clipPaste)
                        {
                            await Task.Delay(35, ct);
                            WinInput.SendKey("v", ["ctrl"]);
                        }
                        await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "clipboard_ack",
                            ok,
                            pasted = ok && clipPaste
                        }), ct);
                    }, ct);
                    break;

                case "clipboard_get":
                    _ = Task.Run(async () =>
                    {
                        string text = ClipboardController.GetText();
                        await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "clipboard_state",
                            text,
                            empty = string.IsNullOrEmpty(text)
                        }), ct);
                    }, ct);
                    break;

                case "power":
                    string pAction = root.TryGetProperty("action", out var paP) ? paP.GetString() ?? "" : "";
                    int delayMins = root.TryGetProperty("delayMinutes", out var dmP) ? dmP.GetInt32() : 0;
                    _ = Task.Run(async () =>
                    {
                        var (ok, msg) = PowerController.Execute(pAction, delayMins, dryRun: _testMode);
                        await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "power_state",
                            ok,
                            action = pAction,
                            message = msg,
                            shutdownRemainingSec = PowerController.GetShutdownRemainingSeconds()
                        }), ct);
                    }, ct);
                    break;

                case "get_power_state":
                    _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                    {
                        type = "power_state",
                        ok = true,
                        action = "",
                        message = "",
                        shutdownRemainingSec = PowerController.GetShutdownRemainingSeconds()
                    }), ct);
                    break;

                case "launch_app":
                    string appId = root.TryGetProperty("id", out var liP) ? liP.GetString() ?? "" : "";
                    _ = Task.Run(async () =>
                    {
                        var (ok, label) = AppLauncher.Launch(appId, dryRun: _testMode);
                        await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "launch_ack",
                            ok,
                            id = appId,
                            label
                        }), ct);
                    }, ct);
                    break;

                case "get_system_status":
                    _ = Task.Run(() => SendSystemStatusAsync(stream, writeLock, ct), ct);
                    break;

                case "check_apk_update":
                    _ = Task.Run(() => SendApkUpdateStateAsync(stream, writeLock, ct, force: false, notifyIfNone: true), ct);
                    break;

                case "request_apk_download":
                    _ = Task.Run(async () =>
                    {
                        var info = ApkUpdateHelper.FindLatestApk();
                        if (info == null)
                        {
                            await SendWsTextAsync(stream, writeLock, "{\"type\":\"apk_update_none\"}", ct);
                            return;
                        }
                        string dlToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                        _apkDownloadTokens[dlToken] = (remoteIp, DateTime.UtcNow.AddMinutes(5));
                        await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "apk_download_ready",
                            path = $"/apk?token={dlToken}",
                            size = info.Size,
                            sha256 = info.Sha256,
                            versionName = info.VersionName
                        }), ct);
                    }, ct);
                    break;

                case "set_agy_approval":
                    bool agyEn = root.TryGetProperty("enabled", out var aeP) && aeP.ValueKind == JsonValueKind.True;
                    AgyPhoneApprovalEnabled = agyEn;
                    AgySettingsChanged?.Invoke();
                    _ = Task.Run(() => SendPcSettingsAsync(stream, writeLock, ct), ct);
                    break;

                case "agy_respond":
                    string rId = root.TryGetProperty("id", out var ridP) ? ridP.GetString() ?? "" : "";
                    string rDec = root.TryGetProperty("decision", out var rdP) ? rdP.GetString() ?? "ask" : "ask";
                    string rAns = root.TryGetProperty("answer", out var raP) ? raP.GetString() ?? "" : "";
                    if (rId.Length > 0 && _pendingAgyApprovals.TryRemove(rId, out var pendingTcs))
                    {
                        string hookResp = rDec switch
                        {
                            "allow" => "{\"decision\":\"allow\"}",
                            "deny" => JsonSerializer.Serialize(new { decision = "deny", reason = "Kullanıcı telefondan reddetti." }),
                            "answer" => JsonSerializer.Serialize(new { decision = "deny", reason = $"Kullanıcı telefondan yanıtladı: {rAns}" }),
                            _ => "{\"decision\":\"ask\"}"
                        };
                        pendingTcs.TrySetResult(hookResp);
                        BroadcastAgyJson(JsonSerializer.Serialize(new { type = "agy_prompt_resolved", id = rId }));
                    }
                    break;
            }
        }
        catch { /* ignore malformed JSON */ }
    }

    private static async Task<HttpRequestHead?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int total = 0;
        try
        {
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total), ct);
                if (read == 0) return null;
                total += read;
                string headerText = Encoding.ASCII.GetString(buffer, 0, total);
                int idx = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string[] lines = headerText[..idx].Split("\r\n");
                    if (lines.Length == 0) return null;

                    string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (reqParts.Length < 2 || (reqParts[0] != "GET" && reqParts[0] != "POST")) return null;

                    string? wsKey = null;
                    string? hookSecret = null;
                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        string line = lines[i];
                        if (line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase))
                        {
                            byte[] forbidden = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                            try { await stream.WriteAsync(forbidden, ct); } catch { /* ignore */ }
                            return null;
                        }
                        if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                        {
                            wsKey = line.Split(':', 2)[1].Trim();
                        }
                        else if (line.StartsWith("X-Hook-Secret:", StringComparison.OrdinalIgnoreCase))
                        {
                            hookSecret = line.Split(':', 2)[1].Trim();
                        }
                        else if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (int.TryParse(line.Split(':', 2)[1].Trim(), out int cl))
                                contentLength = cl;
                        }
                    }

                    int bodyStart = idx + 4;
                    int initialLen = total - bodyStart;
                    byte[] initialBody = initialLen > 0 ? buffer[bodyStart..total] : [];
                    return new HttpRequestHead(reqParts[0], reqParts[1], wsKey, hookSecret, contentLength, initialBody);
                }
            }
        }
        catch { /* timeout or disconnect */ }
        return null;
    }

    private static async Task<(byte opcode, byte[] payload)?> ReadWsFrameAsync(
        Stream stream, byte[] hdr, byte[] mask, CancellationToken ct)
    {
        if (!await ReadExactAsync(stream, hdr, ct)) return null;

        byte opcode = (byte)(hdr[0] & 0x0F);
        bool masked = (hdr[1] & 0x80) != 0;
        ulong len = (ulong)(hdr[1] & 0x7F);

        if (len == 126)
        {
            var ext = new byte[2];
            if (!await ReadExactAsync(stream, ext, ct)) return null;
            len = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (len == 127)
        {
            var ext = new byte[8];
            if (!await ReadExactAsync(stream, ext, ct)) return null;
            len = BinaryPrimitives.ReadUInt64BigEndian(ext);
        }

        if (len > 1_048_576) return null;

        if (masked && !await ReadExactAsync(stream, mask, ct)) return null;

        byte[] payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct)) return null;

        if (masked)
        {
            for (int i = 0; i < payload.Length; i++)
                payload[i] ^= mask[i & 3];
        }

        return (opcode, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    private static Task SendWsTextAsync(NetworkStream stream, SemaphoreSlim writeLock, string text, CancellationToken ct)
        => SendWsFrameAsync(stream, writeLock, 0x1, Encoding.UTF8.GetBytes(text), ct);

    private static async Task SendWsFrameAsync(NetworkStream stream, SemaphoreSlim writeLock, byte opcode, byte[] payload, CancellationToken ct)
    {
        var header = new List<byte>(10) { (byte)(0x80 | (opcode & 0x0F)) };
        if (payload.Length < 126)
        {
            header.Add((byte)payload.Length);
        }
        else if (payload.Length < 65536)
        {
            header.Add(126);
            header.Add((byte)(payload.Length >> 8));
            header.Add((byte)(payload.Length & 0xFF));
        }
        else
        {
            header.Add(127);
            var lenBytes = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(lenBytes, (ulong)payload.Length);
            header.AddRange(lenBytes);
        }

        try
        {
            await writeLock.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(header.ToArray(), ct);
                if (payload.Length > 0)
                    await stream.WriteAsync(payload, ct);
            }
            finally
            {
                writeLock.Release();
            }
        }
        catch { /* ignore on disconnect */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _ghelperWatcher?.Dispose();
        _apkWatcher?.Dispose();
        _tcpListener?.Stop();
        _udpDiscovery?.Dispose();
        _smoother.Dispose();
        _cts.Dispose();
    }
}
