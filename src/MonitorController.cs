using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace CouchRemote;

internal sealed record Display(string Id, int Number, string Name, bool Primary, int X, int Y, int Width, int Height, int? Brightness)
{
    internal Rectangle Bounds => new(X, Y, Width, Height);
    internal string Surface => $"{X}:{Y}:{Width}:{Height}";
}

internal sealed class MonitorController
{
    private readonly object sync = new();
    private readonly Dictionary<string, (DateTimeOffset At, int? Value)> cache = new();
    private int identifying;

    public Display[] Read()
    {
        lock (sync)
        {
            var result = new List<Display>();
            Visit((display, handle) =>
            {
                if (!cache.TryGetValue(display.Id, out var state) || DateTimeOffset.UtcNow - state.At > TimeSpan.FromSeconds(15))
                {
                    int? level = null;
                    if (ReadBrightness(handle) is { } reading)
                        level = reading.Percentage;
                    state = (DateTimeOffset.UtcNow, level);
                    cache[display.Id] = state;
                }
                result.Add(display with { Brightness = state.Value });
            });
            var attached = result.Select(display => display.Id).ToHashSet();
            foreach (var id in cache.Keys.Where(id => !attached.Contains(id)).ToArray())
                cache.Remove(id);
            return result.ToArray();
        }
    }

    public int Set(string id, int percentage)
    {
        lock (sync)
        {
            var changed = 0;
            Visit((display, handle) =>
            {
                if (id != "all" && id != display.Id)
                    return;
                if (ReadBrightness(handle) is { } reading)
                {
                    var value = reading.Minimum + (uint)Math.Round((reading.Maximum - reading.Minimum) * percentage / 100.0);
                    if (reading.Direct ? SetVCPFeature(handle, 0x10, value) : SetMonitorBrightness(handle, value))
                        changed++;
                }
                cache.Remove(display.Id);
            });
            return changed;
        }
    }

    public Display? Find(string id)
    {
        lock (sync)
        {
            Display? match = null;
            Visit((display, _) =>
            {
                if (display.Id == id)
                    match = display;
            });
            return match;
        }
    }

    public Display[] Layout()
    {
        var screens = new List<Display>();
        Visit((display, _) => screens.Add(display));
        return screens.DistinctBy(display => display.Bounds).ToArray();
    }

    private static BrightnessReading? ReadBrightness(nint handle)
    {
        if (handle == 0)
            return null;
        const byte luminance = 0x10;
        const uint setParameter = 1;
        if (GetVCPFeatureAndVCPFeatureReply(handle, luminance, out var type, out var value, out var maximum)
            && type == setParameter && maximum > 0 && value <= maximum)
            return new BrightnessReading(0, value, maximum, Direct: true);
        if (GetMonitorBrightness(handle, out var minimum, out value, out maximum) &&
            minimum < maximum && value >= minimum && value <= maximum)
            return new BrightnessReading(minimum, value, maximum, Direct: false);
        return null;
    }

    public void Identify()
    {
        if (Interlocked.Exchange(ref identifying, 1) != 0)
            return;
        var thread = new Thread(() =>
        {
            var overlays = new List<Form>();
            try
            {
                var displays = new List<Display>();
                lock (sync)
                    Visit((display, _) => displays.Add(display));
                foreach (var group in displays.GroupBy(display => (display.X, display.Y, display.Width, display.Height)))
                {
                    var bounds = group.Key;
                    var overlay = new IdentificationOverlay(string.Join(" / ", group.Select(display => display.Number)))
                    {
                        Location = new Point(bounds.X + 26, bounds.Y + 26)
                    };
                    overlays.Add(overlay);
                    overlay.Show();
                }
                using var timer = new System.Windows.Forms.Timer { Interval = 2400 };
                timer.Tick += (_, _) => Application.ExitThread();
                timer.Start();
                Application.Run();
            }
            finally
            {
                foreach (var overlay in overlays)
                    overlay.Dispose();
                Volatile.Write(ref identifying, 0);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void Visit(Action<Display, nint> visit)
    {
        var identities = ActiveTargets();
        var screens = Screen.AllScreens.OrderBy(screen => screen.Bounds.Left).ThenBy(screen => screen.Bounds.Top).ToArray();
        var number = 0;
        foreach (var screen in screens)
        {
            var bounds = screen.Bounds;
            var monitor = MonitorFromPoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), 0);
            identities.TryGetValue(screen.DeviceName, out var targets);
            targets ??= [];
            var handles = Array.Empty<PhysicalMonitor>();
            if (monitor != 0 && GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) && count is > 0 and <= 32)
            {
                var physical = new PhysicalMonitor[count];
                if (GetPhysicalMonitorsFromHMONITOR(monitor, count, physical))
                    handles = physical;
            }

            try
            {
                var total = Math.Max(1, Math.Max(handles.Length, targets.Count));
                for (var index = 0; index < total; index++)
                {
                    var physical = index < handles.Length ? handles[index] : default;
                    var target = index < targets.Count ? targets[index] : null;
                    var name = target?.Name;
                    if (string.IsNullOrWhiteSpace(name))
                        name = string.IsNullOrWhiteSpace(physical.Description) ? $"Οθόνη {number + 1}" : physical.Description;
                    var identity = string.IsNullOrWhiteSpace(target?.Path)
                        ? $"{screen.DeviceName}|{physical.Description}|{index}"
                        : target.Path;
                    // Mirrored outputs may have multiple physical panels sharing one desktop rectangle.
                    // Only offer brightness where the Windows physical handle maps unambiguously.
                    var handle = total == 1 ? physical.Handle : 0;
                    var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
                    visit(new Display(id, ++number, name, screen.Primary, bounds.X, bounds.Y, bounds.Width, bounds.Height, null), handle);
                }
            }
            finally
            {
                if (handles.Length > 0)
                    DestroyPhysicalMonitors((uint)handles.Length, handles);
            }
        }
    }

    private static Dictionary<string, List<Target>> ActiveTargets()
    {
        const uint activePaths = 2;
        var targets = new Dictionary<string, List<Target>>(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(activePaths, out var pathCount, out var modeCount) != 0)
                break;
            var paths = new DisplayPath[pathCount];
            var modes = new ModeInfo[modeCount];
            var status = QueryDisplayConfig(activePaths, ref pathCount, paths, ref modeCount, modes, 0);
            if (status == 122)
                continue;
            if (status != 0)
                break;
            foreach (var path in paths.Take((int)pathCount))
            {
                var source = new SourceName { Header = Header<SourceName>(1, path.Source.Adapter, path.Source.Id) };
                var target = new TargetName { Header = Header<TargetName>(2, path.Target.Adapter, path.Target.Id) };
                if (DisplayConfigGetDeviceInfo(ref source) != 0 || DisplayConfigGetDeviceInfo(ref target) != 0 ||
                    string.IsNullOrEmpty(source.Name))
                    continue;
                if (!targets.TryGetValue(source.Name, out var list))
                    targets[source.Name] = list = [];
                list.Add(new Target(target.Name, target.Path));
            }
            break;
        }
        return targets;
    }

    private static DeviceHeader Header<T>(uint type, Luid adapter, uint id) =>
        new() { Type = type, Size = (uint)Marshal.SizeOf<T>(), Adapter = adapter, Id = id };

    private sealed record Target(string Name, string Path);
    private sealed record BrightnessReading(uint Minimum, uint Value, uint Maximum, bool Direct)
    {
        public int Percentage => (int)Math.Round((Value - Minimum) * 100.0 / (Maximum - Minimum));
    }

    private sealed class IdentificationOverlay : Form
    {
        public IdentificationOverlay(string text)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(190, 114);
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(22, 27, 24);
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = text,
                ForeColor = Color.FromArgb(212, 245, 106), Font = new Font("Segoe UI", 38, FontStyle.Bold)
            });
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000020;
                return parameters;
            }
        }
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint monitor, out uint count);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(nint monitor, uint count, [Out] PhysicalMonitor[] handles);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, [In] PhysicalMonitor[] handles);
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(nint monitor, byte code, out uint type, out uint current, out uint maximum);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(nint monitor, byte code, uint value);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(nint monitor, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(nint monitor, uint brightness);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, nint topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceName source);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref TargetName target);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public nint Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Description;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceHeader { public uint Type, Size; public Luid Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PathSource { public Luid Adapter; public uint Id, Mode, Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct PathTarget
    {
        public Luid Adapter;
        public uint Id, Mode, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, ScanLine, Available, Flags;
    }
    [StructLayout(LayoutKind.Sequential)] private struct DisplayPath { public PathSource Source; public PathTarget Target; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, Size = 64)] private struct ModeInfo { public long Alignment; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SourceName
    {
        public DeviceHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TargetName
    {
        public DeviceHeader Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
    }
}
