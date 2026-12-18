using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcRemote;

internal sealed class RemoteServer : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private readonly int _port;
    private readonly int _discoveryPort;
    private readonly bool _testMode;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<uint, byte> _udpTokens = new();
    private readonly ConcurrentDictionary<uint, Func<string, Task>> _authenticatedSenders = new();
    private readonly CursorSmoother _smoother = new();
    private TcpListener? _tcpListener;
    private UdpClient? _udpDiscovery;
    private IDisposable? _ghelperWatcher;
    private int _clientCount;

    public string? Pin { get; set; }
    public int ClientCount => Volatile.Read(ref _clientCount);
    public event Action? ClientsChanged;
    public event Action? AutostartChanged;

    public RemoteServer(int port = 8765, int discoveryPort = 8766, string? pin = null, bool testMode = false)
    {
        _port = port;
        _discoveryPort = discoveryPort;
        _testMode = testMode;
        Pin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();
    }

    public void Start()
    {
        _tcpListener = new TcpListener(IPAddress.Any, _port);
        _tcpListener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

        _udpDiscovery = new UdpClient(_discoveryPort);
        _ = Task.Run(() => DiscoveryLoopAsync(_cts.Token));

        _ghelperWatcher = GHelperController.WatchChanges(BroadcastGHelperState);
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
                byte[] buf = result.Buffer;
                if (buf.Length == 10 && buf[0] == 0xFE)
                {
                    uint token = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(1, 4));
                    if (_udpTokens.ContainsKey(token))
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
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch { /* ignore */ }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            string? wsKey = await ReadHttpUpgradeKeyAsync(stream, ct);
            if (wsKey == null) return;

            byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsGuid));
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
            var hdrBuf = new byte[2];
            var maskBuf = new byte[4];
            using var writeLock = new SemaphoreSlim(1, 1);
            using var screenStreamer = new ScreenStreamer();

            try
            {
                using var readStream = new BufferedStream(stream, 8192);
                bool authenticated = string.IsNullOrEmpty(Pin);
                if (authenticated)
                {
                    _udpTokens[udpToken] = 1;
                    _authenticatedSenders[udpToken] = text => SendWsTextAsync(stream, writeLock, text, ct);
                    await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                    {
                        type = "auth_required",
                        required = false,
                        version = "1.5.0",
                        udpToken,
                        udpPort = _discoveryPort
                    }), ct);
                    await SendGHelperStateAsync(stream, writeLock, ct);
                    await SendAudioStateAsync(stream, writeLock, ct);
                    _ = Task.Run(() => SendPcSettingsAsync(stream, writeLock, ct), ct);
                    _ = Task.Run(() => SendBrightnessStateAsync(stream, writeLock, ct), ct);
                }
                else
                {
                    await SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                    {
                        type = "auth_required",
                        required = true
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

                    HandleMessage(payload, ref authenticated, udpToken, stream, writeLock, screenStreamer, ct);
                }
            }
            finally
            {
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

    private static async Task SendPcSettingsAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken ct)
    {
        try
        {
            string json = JsonSerializer.Serialize(new
            {
                type = "pc_settings",
                autostart = AutostartHelper.IsEnabled()
            });
            await SendWsTextAsync(stream, writeLock, json, ct);
        }
        catch { /* ignore on disconnect */ }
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

    private void HandleMessage(byte[] payload, ref bool authenticated, uint udpToken, NetworkStream stream, SemaphoreSlim writeLock, ScreenStreamer screenStreamer, CancellationToken ct)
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
                    string provided = root.TryGetProperty("pin", out var p) ? p.GetString() ?? "" : "";
                    if (provided == Pin)
                    {
                        authenticated = true;
                        _udpTokens[udpToken] = 1;
                        _authenticatedSenders[udpToken] = text => SendWsTextAsync(stream, writeLock, text, ct);
                        _ = SendWsTextAsync(stream, writeLock, JsonSerializer.Serialize(new
                        {
                            type = "auth_ok",
                            version = "1.5.0",
                            udpToken,
                            udpPort = _discoveryPort
                        }), ct);
                        _ = SendGHelperStateAsync(stream, writeLock, ct);
                        _ = SendAudioStateAsync(stream, writeLock, ct);
                        _ = Task.Run(() => SendPcSettingsAsync(stream, writeLock, ct), ct);
                        _ = Task.Run(() => SendBrightnessStateAsync(stream, writeLock, ct), ct);
                    }
                    else
                    {
                        _ = SendWsTextAsync(stream, writeLock, "{\"type\":\"auth_fail\"}", ct);
                    }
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
            }
        }
        catch { /* ignore malformed JSON */ }
    }

    private static async Task<string?> ReadHttpUpgradeKeyAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0) return null;
            total += read;
            string headerText = Encoding.ASCII.GetString(buffer, 0, total);
            int idx = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0)
            {
                foreach (var line in headerText[..idx].Split("\r\n"))
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                        return line.Split(':', 2)[1].Trim();
                }
                return null;
            }
        }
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
        _tcpListener?.Stop();
        _udpDiscovery?.Dispose();
        _smoother.Dispose();
        _cts.Dispose();
    }
}
