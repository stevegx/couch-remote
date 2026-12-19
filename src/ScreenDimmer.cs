using System.Collections.Concurrent;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CouchRemote;

internal sealed class ScreenDimmer : IDisposable
{
    public const int MinimumLevel = 25;
    private readonly Control dispatcher = new();
    private readonly Dictionary<string, ShadeWindow> windows = new();
    private readonly ConcurrentDictionary<string, int> levels = new();
    private readonly bool dryRun;

    public ScreenDimmer(bool dryRun = false)
    {
        this.dryRun = dryRun;
        _ = dispatcher.Handle;
        if (!dryRun)
            SystemEvents.DisplaySettingsChanged += LayoutChanged;
    }

    public int GetLevel(string surface) => levels.GetValueOrDefault(surface, 100);

    public Task<int> SetAsync(string surface, Rectangle bounds, int level, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync(() =>
        {
            if (level == 100)
            {
                if (windows.Remove(surface, out var old))
                    old.Dispose();
                levels.TryRemove(surface, out _);
                return level;
            }

            if (!dryRun)
            {
                if (!windows.TryGetValue(surface, out var shade))
                {
                    shade = new ShadeWindow();
                    windows.Add(surface, shade);
                }
                shade.Bounds = bounds;
                shade.Opacity = (100 - level) / 100.0;
                if (!shade.Visible)
                    shade.Show();
            }
            levels[surface] = level;
            return level;
        }, cancellationToken);

    public Task ResetAsync(CancellationToken cancellationToken = default) =>
        dispatcher.InvokeAsync(Reset, cancellationToken);

    public void Reset()
    {
        foreach (var shade in windows.Values)
            shade.Dispose();
        windows.Clear();
        levels.Clear();
    }

    private void LayoutChanged(object? sender, EventArgs e)
    {
        if (!dispatcher.IsDisposed)
            _ = ResetAsync();
    }

    public void Dispose()
    {
        if (!dryRun)
            SystemEvents.DisplaySettingsChanged -= LayoutChanged;
        Reset();
        dispatcher.Dispose();
    }

    private sealed class ShadeWindow : Form
    {
        public ShadeWindow()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_TRANSPARENT. Opacity enables WS_EX_LAYERED.
                parameters.ExStyle |= 0x08000020;
                return parameters;
            }
        }
    }
}
