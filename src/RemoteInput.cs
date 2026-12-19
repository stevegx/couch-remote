using System.Runtime.InteropServices;

namespace CouchRemote;

internal sealed record InputCommand(string Type, int X, int Y, int Amount, int Key, string? Text, string? Action, string? DisplayId);

internal sealed class RemoteInput(bool dryRun) : IDisposable
{
    private readonly HashSet<int> heldKeys = [];
    private bool dragging;

    public void Apply(InputCommand command)
    {
        switch (command.Type)
        {
            case "move":
                Send(Mouse(0x0001, Math.Clamp(command.X, -240, 240), Math.Clamp(command.Y, -240, 240)));
                break;
            case "scroll":
                Send(Mouse(0x0800, data: Math.Clamp(command.Amount, -480, 480)));
                break;
            case "click":
                if (!dragging)
                    Send(Mouse(0x0002), Mouse(0x0004));
                break;
            case "right":
                Send(Mouse(0x0008), Mouse(0x0010));
                break;
            case "dragStart":
                if (!dragging)
                {
                    Send(Mouse(0x0002));
                    dragging = true;
                }
                break;
            case "dragEnd":
                EndDrag();
                break;
            case "text" when command.Text is { Length: > 0 and <= 1024 } text:
                WriteText(text);
                break;
            case "keyDown" when AllowedKey(command.Key):
                Send(Key(command.Key));
                heldKeys.Add(command.Key);
                break;
            case "keyUp" when heldKeys.Contains(command.Key):
                Send(Key(command.Key, up: true));
                heldKeys.Remove(command.Key);
                break;
            case "key" when AllowedKey(command.Key):
                Press(command.Key);
                break;
            case "release":
                Release();
                break;
        }
    }

    private void Press(int key)
    {
        if (heldKeys.Contains(key))
            Send(Key(key));
        else
            Send(Key(key), Key(key, up: true));
    }

    public void ApplyMediaKey(int key)
    {
        if (key != 0)
            Press(key);
    }

    public void JumpTo(Display display)
    {
        EndDrag();
        if (!dryRun && !SetCursorPos(display.X + display.Width / 2, display.Y + display.Height / 2))
            throw new InvalidOperationException("Windows could not move the cursor.");
    }

    private void EndDrag()
    {
        if (!dragging)
            return;
        Send(Mouse(0x0004));
        dragging = false;
    }

    private void WriteText(string value)
    {
        var packets = new List<NativeInput>(value.Length * 2);
        foreach (var character in value.Replace("\r\n", "\n"))
        {
            if (character is '\n' or '\r' or '\t')
            {
                var key = character == '\t' ? 0x09 : 0x0D;
                packets.Add(Key(key));
                packets.Add(Key(key, up: true));
            }
            else
            {
                packets.Add(Unicode(character, up: false));
                packets.Add(Unicode(character, up: true));
            }
        }
        Send(packets.ToArray());
    }

    private static bool AllowedKey(int key) => key is
        0x08 or 0x09 or 0x0D or 0x13 or 0x14 or 0x1B or >= 0x20 and <= 0x28 or 0x2C or 0x2D or 0x2E
        or >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5D or >= 0x60 and <= 0x7B or 0x90 or 0x91
        or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or >= 0xBA and <= 0xC0 or >= 0xDB and <= 0xDE or 0xE2;

    private static NativeInput Mouse(uint flags, int x = 0, int y = 0, int data = 0) => new()
    {
        Kind = 0, Data = new InputUnion { Mouse = new MouseData { X = x, Y = y, Flags = flags, Data = data } }
    };

    private static NativeInput Key(int key, bool up = false)
    {
        var extended = key is >= 0x21 and <= 0x28 or 0x2C or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F
            or 0x90 or 0xA3 or 0xA5 or >= 0xAD and <= 0xB3;
        return new NativeInput
        {
            Kind = 1, Data = new InputUnion { Keyboard = new KeyboardData
                { Code = (ushort)key, Flags = (extended ? 1u : 0u) | (up ? 2u : 0u) } }
        };
    }

    private static NativeInput Unicode(char character, bool up) => new()
    {
        Kind = 1, Data = new InputUnion { Keyboard = new KeyboardData
            { Scan = character, Flags = 4u | (up ? 2u : 0u) } }
    };

    private void Send(params NativeInput[] inputs)
    {
        if (!dryRun && inputs.Length > 0 && SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) != inputs.Length)
            throw new InvalidOperationException("Windows could not deliver input.");
    }

    private void Release()
    {
        var packets = heldKeys.Reverse().Select(key => Key(key, up: true)).ToList();
        if (dragging)
            packets.Add(Mouse(0x0004));
        Send(packets.ToArray());
        heldKeys.Clear();
        dragging = false;
    }

    public void Dispose()
    {
        try { Release(); }
        catch (InvalidOperationException) { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] NativeInput[] packets, int size);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput { public uint Kind; public InputUnion Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseData Mouse;
        [FieldOffset(0)] public KeyboardData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData { public int X, Y, Data; public uint Flags, Time; public UIntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData { public ushort Code, Scan; public uint Flags, Time; public UIntPtr Extra; }
}
