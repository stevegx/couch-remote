using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CouchRemote;

internal static unsafe class SpotifyPlayback
{
    private static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid DeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid SessionManager = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid SessionControl = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");

    public static bool IsPlaying()
    {
        var processes = RunningIds();
        if (processes.Count == 0)
            return false;
        var init = CoInitializeEx(0, 0);
        if (init < 0 && init != unchecked((int)0x80010106))
            return false;
        try
        {
            Check(CoCreateInstance(DeviceEnumeratorClass, 0, 23, DeviceEnumerator, out var enumeratorPointer));
            using var enumerator = new ComReference(enumeratorPointer);
            nint collectionPointer = 0;
            // IMMDeviceEnumerator.EnumAudioEndpoints: active playback endpoints, including per-app routing.
            Check(((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)Slot(enumerator.Value, 3))
                (enumerator.Value, 0, 1, &collectionPointer));
            using var devices = new ComReference(collectionPointer);
            var count = Math.Min(Get<uint>(devices.Value, 3), 32);
            for (uint index = 0; index < count; index++)
            {
                nint devicePointer = 0;
                var result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(devices.Value, 4))
                    (devices.Value, index, &devicePointer);
                using var device = new ComReference(devicePointer);
                if (result >= 0 && DeviceHasSpotify(device.Value, processes))
                    return true;
            }
            return false;
        }
        catch (Exception exception) when (AudioUnavailable(exception))
        {
            return false;
        }
        finally { if (init >= 0) CoUninitialize(); }
    }

    private static bool DeviceHasSpotify(nint device, HashSet<uint> pids)
    {
        if (device == 0)
            return false;
        try
        {
            var iid = SessionManager;
            nint managerPointer = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Slot(device, 3))
                (device, &iid, 23, 0, &managerPointer));
            using var manager = new ComReference(managerPointer);
            using var sessions = new ComReference(Get<nint>(manager.Value, 5));
            var count = Math.Min(Get<int>(sessions.Value, 3), 256);
            for (var index = 0; index < count; index++)
            {
                nint pointer = 0;
                var result = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Slot(sessions.Value, 4))
                    (sessions.Value, index, &pointer);
                using var session = new ComReference(pointer);
                if (result >= 0 && IsRunningSession(session.Value, pids))
                    return true;
            }
        }
        catch (Exception exception) when (AudioUnavailable(exception)) { }
        return false;
    }

    private static bool AudioUnavailable(Exception exception) => exception is ExternalException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or NotSupportedException;

    private static bool IsRunningSession(nint session, HashSet<uint> pids)
    {
        int state = 0;
        if (session == 0 || ((delegate* unmanaged[Stdcall]<nint, void*, int>)Slot(session, 3))(session, &state) < 0 ||
            state != 1 || Marshal.QueryInterface(session, SessionControl, out var extendedPointer) < 0)
            return false;
        using var extended = new ComReference(extendedPointer);
        uint pid = 0;
        var result = ((delegate* unmanaged[Stdcall]<nint, void*, int>)Slot(extended.Value, 14))(extended.Value, &pid);
        return result >= 0 && pids.Contains(pid);
    }

    public static bool HasWindow() => FindWindow() != 0;

    public static bool TryCommand(string action)
    {
        var command = action switch { "back" => 12, "forward" => 11, "playPause" => 14, _ => 0 };
        if (command == 0)
            return false;
        var target = FindWindow();
        // WM_APPCOMMAND delivers directly to the player without activating its window.
        return target != 0 && SendMessageTimeout(target, 0x0319, target, command << 16, 0x0002, 160, out _) != 0;
    }

    private static nint FindWindow()
    {
        var pids = RunningIds();
        if (pids.Count == 0)
            return 0;
        nint target = 0;
        var bestScore = -1;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            if (!pids.Contains(pid) || GetWindow(window, 4) != 0)
                return true;
            var className = new StringBuilder(128);
            GetClassName(window, className, className.Capacity);
            var chromeWindow = className.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal);
            var named = GetWindowTextLength(window) > 0;
            if (!chromeWindow && !named)
                return true;
            var score = (chromeWindow ? 2 : 0) + (named ? 4 : 0) + (IsWindowVisible(window) ? 1 : 0);
            if (score > bestScore)
            {
                target = window;
                bestScore = score;
            }
            return true;
        }, 0);
        return target;
    }

    private static HashSet<uint> RunningIds()
    {
        var ids = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName("Spotify"))
        {
            using (process)
                ids.Add((uint)process.Id);
        }
        return ids;
    }

    private static void* Slot(nint instance, int index) => (*(void***)instance)[index];
    private static T Get<T>(nint instance, int slot) where T : unmanaged
    {
        if (instance == 0)
            throw new InvalidOperationException("The audio session is unavailable.");
        T value = default;
        Check(((delegate* unmanaged[Stdcall]<nint, void*, int>)Slot(instance, slot))(instance, &value));
        return value;
    }

    private static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result, new nint(-1));
    }

    private readonly struct ComReference(nint value) : IDisposable
    {
        public nint Value => value;
        public void Dispose() { if (value != 0) Marshal.Release(value); }
    }

    private delegate bool WindowVisitor(nint window, nint value);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint value);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, nint value);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int maximum);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SendMessageTimeout(nint window, uint message, nint parameter,
        nint code, uint flags, uint timeout, out nuint result);
}
