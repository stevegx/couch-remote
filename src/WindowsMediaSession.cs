using System.Runtime.InteropServices;

namespace CouchRemote;

internal sealed record SessionInfo(string AppId, int Status, bool Previous, bool Next, bool Seek, int PlaybackType, bool Current = false)
{
    public bool? Playing => Status == 4 ? true : Status is 3 or 5 ? false : null;
}

internal static unsafe class WindowsMediaSession
{
    private const string ManagerClass = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
    private static readonly Guid ManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");

    public static SessionInfo? Read() => ReadAll().FirstOrDefault();

    public static SessionInfo[] ReadAll() => WithManager(manager =>
    {
        var result = new List<SessionInfo>();
        ScanSessions(manager, (session, info) =>
        {
            if (info.Status != 0 && !result.Any(existing => existing.AppId == info.AppId &&
                existing.Status == info.Status && existing.PlaybackType == info.PlaybackType))
                result.Add(info);
            return false;
        });
        return result.ToArray();
    }, fallback: Array.Empty<SessionInfo>());

    public static bool TryControl(string action, SessionInfo expected, bool seek) => WithManager(manager =>
    {
        var attempted = false;
        var succeeded = false;
        ScanSessions(manager, (session, info) =>
        {
            if (info.AppId != expected.AppId || info.PlaybackType != expected.PlaybackType ||
                (!expected.Current && info.Current && info.Status != expected.Status))
                return false;
            attempted = true;
            succeeded = SendCommand(session, info, action, seek);
            return true;
        });
        return attempted && succeeded;
    }, fallback: false);

    private static bool SendCommand(nint session, SessionInfo current, string action, bool seek)
    {
        if (seek && action is "back" or "forward")
            return current.Seek && TrySeek(session, current, action == "back" ? -10 : 10);
        var slot = action switch
        {
            "playPause" => 20, // TryTogglePlayPauseAsync
            "back" when current.Previous => 17, // TrySkipPreviousAsync
            "forward" when current.Next => 16, // TrySkipNextAsync
            _ => 0
        };
        if (slot == 0)
            return false;
        using var operation = new ComReference(Get<nint>(session, slot));
        if (Await<byte>(operation.Value) != 0)
            return true;
        if (action != "playPause" || current.Playing is not { } playing)
            return false;
        using var explicitAction = new ComReference(Get<nint>(session, playing ? 11 : 10)); // TryPause/PlayAsync
        return Await<byte>(explicitAction.Value) != 0;
    }

    private static void ScanSessions(nint manager, Func<nint, SessionInfo, bool> visitor)
    {
        using var current = new ComReference(Get<nint>(manager, 6)); // GetCurrentSession
        if (Visit(current.Value, current: true, visitor))
            return;

        try
        {
            using var sessions = new ComReference(Get<nint>(manager, 7)); // GetSessions
            var count = Math.Min(Get<uint>(sessions.Value, 7), 64); // IVectorView.Size
            for (uint index = 0; index < count; index++)
            {
                nint pointer = 0;
                var result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(sessions.Value, 6))(sessions.Value, index, &pointer);
                using var session = new ComReference(pointer);
                if (result >= 0 && session.Value != current.Value && Visit(session.Value, current: false, visitor))
                    return;
            }
        }
        catch (Exception exception) when (IsUnavailable(exception)) { }
    }

    private static bool Visit(nint session, bool current, Func<nint, SessionInfo, bool> visitor)
    {
        if (session == 0)
            return false;
        SessionInfo info;
        try { info = ReadInfo(session) with { Current = current }; }
        catch (Exception exception) when (IsUnavailable(exception)) { return false; }
        return visitor(session, info);
    }

    private static SessionInfo ReadInfo(nint session)
    {
        var appId = ReadString(Get<nint>(session, 6));
        using var info = new ComReference(Get<nint>(session, 9));
        using var controls = new ComReference(Get<nint>(info.Value, 6));
        using var playbackType = new ComReference(Get<nint>(info.Value, 8));
        return new SessionInfo(appId, Get<int>(info.Value, 7),
            Get<byte>(controls.Value, 13) != 0, Get<byte>(controls.Value, 12) != 0,
            Get<byte>(controls.Value, 20) != 0, playbackType.Value == 0 ? 0 : Get<int>(playbackType.Value, 6));
    }

    private static bool TrySeek(nint session, SessionInfo info, int seconds)
    {
        using var timeline = new ComReference(Get<nint>(session, 8));
        var minimum = Get<long>(timeline.Value, 8);
        var maximum = Get<long>(timeline.Value, 9);
        if (minimum >= maximum)
            return false;
        var position = Get<long>(timeline.Value, 10);
        var updated = Get<long>(timeline.Value, 11);
        if (info.Playing == true && updated > 0)
            position += Math.Clamp(DateTime.UtcNow.ToFileTimeUtc() - updated, 0, TimeSpan.FromHours(4).Ticks);
        var target = Math.Clamp(position + TimeSpan.FromSeconds(seconds).Ticks, minimum, maximum);
        nint pointer = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, long, nint*, int>)Slot(session, 24))(session, target, &pointer));
        using var operation = new ComReference(pointer);
        return Await<byte>(operation.Value) != 0;
    }

    private static T WithManager<T>(Func<nint, T> action, T fallback)
    {
        var initialized = RoInitialize(1);
        if (initialized < 0 && initialized != unchecked((int)0x80010106)) // already in an STA
            return fallback;
        nint className = 0;
        try
        {
            Check(WindowsCreateString(ManagerClass, ManagerClass.Length, out className));
            Check(RoGetActivationFactory(className, ManagerStatics, out var factoryPointer));
            using var factory = new ComReference(factoryPointer);
            using var request = new ComReference(Get<nint>(factory.Value, 6)); // RequestAsync
            using var manager = new ComReference(Await<nint>(request.Value));
            if (manager.Value == 0)
                return fallback;
            return action(manager.Value);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            return fallback;
        }
        finally
        {
            if (className != 0)
                WindowsDeleteString(className);
            if (initialized >= 0)
                RoUninitialize();
        }
    }

    private static bool IsUnavailable(Exception exception) => exception is ExternalException or InvalidOperationException
        or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private static T Await<T>(nint operation) where T : unmanaged
    {
        if (operation == 0)
            return default;
        Check(Marshal.QueryInterface(operation, AsyncInfo, out var infoPointer));
        using var info = new ComReference(infoPointer);
        var deadline = Environment.TickCount64 + 240;
        while (true)
        {
            var status = Get<int>(info.Value, 7); // IAsyncInfo.Status
            if (status == 1)
                return Get<T>(operation, 8); // IAsyncOperation<T>.GetResults
            if (status != 0 || Environment.TickCount64 >= deadline)
                return default;
            Thread.Sleep(9);
        }
    }

    // The Windows.Media.Control WinRT interfaces inherit the six IInspectable slots.
    private static void* Slot(nint instance, int index) => (*(void***)instance)[index];

    private static T Get<T>(nint instance, int slot) where T : unmanaged
    {
        if (instance == 0)
            throw new InvalidOperationException("The media session was closed.");
        T value = default;
        Check(((delegate* unmanaged[Stdcall]<nint, void*, int>)Slot(instance, slot))(instance, &value));
        return value;
    }

    private static string ReadString(nint value)
    {
        if (value == 0)
            return "";
        try
        {
            var pointer = WindowsGetStringRawBuffer(value, out var length);
            return Marshal.PtrToStringUni(pointer, (int)length) ?? "";
        }
        finally { WindowsDeleteString(value); }
    }

    private static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result, new nint(-1));
    }

    private readonly struct ComReference(nint value) : IDisposable
    {
        public nint Value => value;
        public void Dispose()
        {
            if (value != 0)
                Marshal.Release(value);
        }
    }

    [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint className, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string source, int length, out nint value);
    [DllImport("combase.dll")] private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
}
