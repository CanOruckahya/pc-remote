using System.Runtime.InteropServices;

namespace PcRemote;

internal static class WinInput
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int WHEEL_DELTA = 120;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT_UNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUT_UNION union;
    }

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

    private static readonly Dictionary<string, ushort> VkCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["backspace"] = 0x08,
        ["tab"] = 0x09,
        ["enter"] = 0x0D,
        ["shift"] = 0x10,
        ["ctrl"] = 0x11,
        ["alt"] = 0x12,
        ["pause"] = 0x13,
        ["capslock"] = 0x14,
        ["esc"] = 0x1B,
        ["space"] = 0x20,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["end"] = 0x23,
        ["home"] = 0x24,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["printscreen"] = 0x2C,
        ["insert"] = 0x2D,
        ["delete"] = 0x2E,
        ["win"] = 0x5B,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["vol_mute"] = 0xAD,
        ["vol_down"] = 0xAE,
        ["vol_up"] = 0xAF,
        ["media_next"] = 0xB0,
        ["media_prev"] = 0xB1,
        ["media_stop"] = 0xB2,
        ["media_play_pause"] = 0xB3,
    };

    private static readonly HashSet<ushort> ExtendedVks =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2D, 0x2E, 0x5B, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3
    ];

    private static void Send(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        SendInput((uint)inputs.Count, inputs.ToArray(), InputSize);
    }

    private static INPUT MouseInput(int dx = 0, int dy = 0, uint data = 0, uint flags = 0) => new()
    {
        type = INPUT_MOUSE,
        union = new INPUT_UNION
        {
            mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags }
        }
    };

    private static INPUT KeyInput(ushort vk = 0, ushort scan = 0, uint flags = 0) => new()
    {
        type = INPUT_KEYBOARD,
        union = new INPUT_UNION
        {
            ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
        }
    };

    public static void MoveMouse(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        var input = MouseInput(dx: dx, dy: dy, flags: MOUSEEVENTF_MOVE);
        SendInput(1, ref input, InputSize);
    }

    public static void MoveMouseAbsoluteRaw(ushort absX, ushort absY)
    {
        var input = MouseInput(dx: absX, dy: absY, flags: MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE);
        SendInput(1, ref input, InputSize);
    }

    public static void MoveMouseAbsolute(double normX, double normY)
    {
        int ax = (int)Math.Clamp(Math.Round(normX * 65535.0), 0, 65535);
        int ay = (int)Math.Clamp(Math.Round(normY * 65535.0), 0, 65535);
        var input = MouseInput(dx: ax, dy: ay, flags: MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE);
        SendInput(1, ref input, InputSize);
    }

    public static void MouseButton(string button, string action)
    {
        (uint down, uint up) = button switch
        {
            "left" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (0u, 0u)
        };
        if (down == 0) return;

        switch (action)
        {
            case "down":
                Send([MouseInput(flags: down)]);
                break;
            case "up":
                Send([MouseInput(flags: up)]);
                break;
            case "click":
                Send([MouseInput(flags: down), MouseInput(flags: up)]);
                break;
        }
    }

    public static void ScrollRaw(int dx, int dy)
    {
        if (dy != 0)
        {
            var input = MouseInput(data: unchecked((uint)dy), flags: MOUSEEVENTF_WHEEL);
            SendInput(1, ref input, InputSize);
        }
        if (dx != 0)
        {
            var input = MouseInput(data: unchecked((uint)dx), flags: MOUSEEVENTF_HWHEEL);
            SendInput(1, ref input, InputSize);
        }
    }

    public static void Scroll(int dx, int dy)
        => ScrollRaw(dx * WHEEL_DELTA, dy * WHEEL_DELTA);

    private static ushort? ResolveVk(string key)
    {
        if (VkCodes.TryGetValue(key, out ushort vk)) return vk;
        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
                return c;
        }
        return null;
    }

    public static void SendVk(ushort vk, ushort[]? modVks = null)
    {
        int modCount = modVks?.Length ?? 0;
        var events = new List<INPUT>(modCount * 2 + 2);
        if (modVks != null)
        {
            foreach (var mv in modVks)
                events.Add(KeyInput(vk: mv, flags: ExtendedVks.Contains(mv) ? KEYEVENTF_EXTENDEDKEY : 0));
        }

        uint kFlag = ExtendedVks.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0;
        events.Add(KeyInput(vk: vk, flags: kFlag));
        events.Add(KeyInput(vk: vk, flags: kFlag | KEYEVENTF_KEYUP));

        if (modVks != null)
        {
            for (int i = modVks.Length - 1; i >= 0; i--)
            {
                ushort mv = modVks[i];
                events.Add(KeyInput(vk: mv, flags: (ExtendedVks.Contains(mv) ? KEYEVENTF_EXTENDEDKEY : 0) | KEYEVENTF_KEYUP));
            }
        }

        Send(events);
    }

    public static void SendKey(string key, string[]? mods = null)
    {
        ushort? vkOpt = ResolveVk(key);
        if (vkOpt is not ushort vk) return;

        var modVks = new List<ushort>();
        if (mods != null)
        {
            foreach (var m in mods)
            {
                if (ResolveVk(m) is ushort mv) modVks.Add(mv);
            }
        }

        SendVk(vk, modVks.Count > 0 ? modVks.ToArray() : null);
    }

    public static void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var events = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                events.Add(KeyInput(vk: 0x0D));
                events.Add(KeyInput(vk: 0x0D, flags: KEYEVENTF_KEYUP));
                continue;
            }
            if (ch == '\r') continue;
            if (ch == '\t')
            {
                events.Add(KeyInput(vk: 0x09));
                events.Add(KeyInput(vk: 0x09, flags: KEYEVENTF_KEYUP));
                continue;
            }

            ushort code = ch;
            events.Add(KeyInput(scan: code, flags: KEYEVENTF_UNICODE));
            events.Add(KeyInput(scan: code, flags: KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
        Send(events);
    }
}
