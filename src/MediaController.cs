using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace CouchRemote;

internal sealed record MediaState(string Label, string Navigation, bool Back, bool Forward, bool Fullscreen, bool? Playing,
    bool Background = false);

internal sealed class MediaController
{
    private static readonly MediaState SystemMedia = new("Windows Media", "track", true, true, false, null);
    private static readonly Provider YouTube = new("YouTube", 0x4B, 0x4A, 0x4C, 0x46);
    private static readonly Provider Netflix = new("Netflix", 0x20, 0x25, 0x27, 0x46);
    private static readonly Provider Prime = new("Prime Video", 0x20, 0x25, 0x27, 0x46);
    private static readonly Provider Hulu = new("Hulu", 0x20, FullscreenKey: 0x46);
    private static readonly Provider Spotify = new("Spotify", 0x20);
    private static readonly Provider YouTubeMusic = new("YouTube Music");
    private static readonly Provider[] OtherProviders =
    [
        new("Disney+"), new("HBO Max"), new("Twitch"), new("Apple TV"), new("Plex"), new("Amazon Music"),
        new("SoundCloud"), new("Deezer"), new("Tidal"), new("VLC"), new("Apple Music"), new("Media Player")
    ];
    private static readonly Provider[] TitleProviders = [YouTubeMusic, Prime, YouTube, Netflix, Hulu, Spotify, .. OtherProviders];
    private static readonly Dictionary<string, string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox",
        ["brave"] = "Brave", ["opera"] = "Opera", ["vivaldi"] = "Vivaldi"
    };

    private readonly object probeLock = new();
    private Task<BrowserProbe>? pendingProbe;
    private ForegroundWindow? pendingWindow;
    private BrowserProbe? cachedProbe;
    private readonly string? testFixture;
    private string? lastSession;
    private volatile bool lastSpotify;

    public MediaController(string? testFixture = null) => this.testFixture = testFixture;

    public async Task<MediaState> ReadAsync()
    {
        var context = await ReadContext();
        return Describe(context);
    }

    public async Task ApplyAsync(string? action, RemoteInput input)
    {
        if (action is not ("back" or "forward" or "playPause" or "fullscreen"))
        {
            input.ApplyMediaKey(action switch { "volumeDown" => 0xAE, "volumeUp" => 0xAF, "mute" => 0xAD, _ => 0 });
            return;
        }

        var context = await ReadContext();
        var state = Describe(context);
        if ((action == "back" && !state.Back) || (action == "forward" && !state.Forward)
            || (action == "fullscreen" && !state.Fullscreen))
            return;

        var key = context.Background || context.Editing ? 0 : context.Provider?.Key(action) ?? 0;
        var seek = state.Navigation == "seek";
        var spotify = context.Provider == Spotify || context.SpotifyFallback ||
            context.Session?.AppId.Contains("Spotify", StringComparison.OrdinalIgnoreCase) == true;
        if (testFixture is not null)
        {
            await File.WriteAllTextAsync(testFixture + "-command",
                $"{context.Session?.AppId ?? state.Label}|{action}|{(context.Background ? "background" : "foreground")}");
            return;
        }

        var useNativeFirst = action != "fullscreen" && (context.Background || spotify || key == 0);
        if (useNativeFirst && context.Session is { } primary &&
            await Task.Run(() => WindowsMediaSession.TryControl(action, primary, seek)))
            return;
        if (key != 0 && Foreground() == context.Window)
        {
            input.ApplyMediaKey(key);
            return;
        }
        if (!useNativeFirst && action != "fullscreen" && context.Session is { } secondary &&
            await Task.Run(() => WindowsMediaSession.TryControl(action, secondary, seek)))
            return;
        if (spotify && await Task.Run(() => SpotifyPlayback.TryCommand(action)))
            return;

        if (context.Session is { Current: false } || context.SpotifyFallback && context.HasOtherSession ||
            context.Provider is not null && context.Editing && context.Session is null)
            return;
        input.ApplyMediaKey(action switch
        {
            "playPause" => 0xB3,
            "back" when !seek => 0xB1,
            "forward" when !seek => 0xB0,
            _ => 0
        });
    }

    private async Task<MediaContext> ReadContext()
    {
        if (testFixture is not null)
        {
            var value = File.Exists(testFixture) ? await File.ReadAllTextAsync(testFixture) : "";
            var sections = value.Split('|', 3);
            var window = new ForegroundWindow(0, sections[0], sections.ElementAtOrDefault(1) ?? "");
            var host = sections.ElementAtOrDefault(2);
            var simulatedProvider = host is null ? FromTitle(window.Title) : FromAddress(host).Provider;
            var file = testFixture + "-sessions";
            var sessions = File.Exists(file)
                ? JsonSerializer.Deserialize<SessionInfo[]>(await File.ReadAllTextAsync(file),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? []
                : [];
            var spotify = File.Exists(testFixture + "-spotify");
            return Select(window, simulatedProvider ?? NativeProvider(window.Process), sessions, spotify, editing: false);
        }

        var active = Foreground();
        var system = Task.Run(WindowsMediaSession.ReadAll);
        var profile = NativeProvider(active.Process);
        var editing = false;
        if (Browsers.ContainsKey(active.Process))
        {
            var probe = await ProbeAsync(active);
            profile = probe?.AddressKnown == true ? probe.Provider : FromTitle(active.Title);
            editing = probe?.Editing == true;
        }
        else if (active.Process == "applicationframehost")
        {
            profile = FromTitle(active.Title);
        }

        var available = await system;
        var mayUseOpenSpotify = lastSpotify || profile is null && available.Length == 0;
        var fallback = !available.Any(session => session.Playing == true ||
            session.AppId.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) &&
            await Task.Run(() => SpotifyPlayback.IsPlaying() || mayUseOpenSpotify && SpotifyPlayback.HasWindow());
        return Select(active, profile, available, fallback, editing);
    }

    private MediaContext Select(ForegroundWindow active, Provider? profile, SessionInfo[] available, bool spotifyFallback, bool editing)
    {
        var selected = available.FirstOrDefault(session => session.Playing == true);
        if (selected is null && spotifyFallback)
        {
            lastSpotify = true;
            return new MediaContext(active, Spotify, null, available.Length > 0, editing, active.Process != "spotify", true);
        }

        var remembered = Volatile.Read(ref lastSession);
        selected ??= available.FirstOrDefault(session => session.AppId == remembered)
            ?? available.FirstOrDefault(session => profile is not null && SourceMatches(active.Process, profile, session.AppId));
        if (selected is null && profile is not null)
            return new MediaContext(active, profile, null, available.Length > 0, editing, false, false);
        selected ??= available.FirstOrDefault();
        if (selected is null)
        {
            lastSpotify = false;
            return new MediaContext(active, null, null, false, editing, false, false);
        }

        Volatile.Write(ref lastSession, selected.AppId);
        lastSpotify = selected.AppId.Contains("Spotify", StringComparison.OrdinalIgnoreCase);
        var music = selected.PlaybackType == 1;
        var mismatchedKind = music && profile is not null && profile != Spotify && profile != YouTubeMusic &&
            (profile.BackKey != 0 || profile == Hulu);
        var matchesForeground = !mismatchedKind && (profile is not null
            ? SourceMatches(active.Process, profile, selected.AppId)
            : active.Process.Length > 2 && selected.AppId.Contains(active.Process, StringComparison.OrdinalIgnoreCase));
        return new MediaContext(active, matchesForeground ? profile : null, selected, false, editing, !matchesForeground, false);
    }

    private static MediaState Describe(MediaContext context)
    {
        var provider = context.Provider;
        var session = context.Session;
        if (provider is null && session is null)
            return SystemMedia;
        var label = provider?.Name ?? LabelForSource(session!.AppId);
        var canUseKeys = !context.Editing && !context.Background;
        var profileSeek = canUseKeys && provider is { BackKey: not 0, ForwardKey: not 0 };
        var seek = profileSeek || (session is { Seek: true } && (session.PlaybackType == 2 || provider == Hulu));
        var systemTrack = context.SpotifyFallback || session is null && !context.HasOtherSession &&
            (provider == Spotify || provider == YouTubeMusic);
        var back = seek || systemTrack || session?.Previous == true;
        var forward = seek || systemTrack || session?.Next == true;
        return new MediaState(label, seek ? "seek" : "track", back, forward,
            canUseKeys && provider?.FullscreenKey is > 0,
            provider is null || context.Background || !Browsers.ContainsKey(context.Window.Process) ? session?.Playing : null,
            context.Background);
    }

    private async Task<BrowserProbe?> ProbeAsync(ForegroundWindow window)
    {
        Task<BrowserProbe> task;
        lock (probeLock)
        {
            if (cachedProbe is { } recent && recent.Window == window && Environment.TickCount64 - recent.Timestamp < 900)
                return recent;
            if (pendingProbe is null || pendingProbe.IsCompleted)
            {
                pendingWindow = window;
                pendingProbe = Task.Run(() => ProbeBrowser(window));
            }
            if (pendingWindow != window)
                return null;
            task = pendingProbe;
        }
        try
        {
            var result = await task.WaitAsync(TimeSpan.FromMilliseconds(240));
            lock (probeLock)
                cachedProbe = result;
            return result;
        }
        catch (TimeoutException) { return null; }
    }

    private static BrowserProbe ProbeBrowser(ForegroundWindow window)
    {
        var addressKnown = false;
        Provider? provider = null;
        var editing = false;
        try
        {
            var root = AutomationElement.FromHandle(window.Handle);
            var address = root.FindFirst(TreeScope.Descendants, AddressField);
            if (address?.TryGetCurrentPattern(ValuePattern.Pattern, out var value) == true && value is ValuePattern pattern)
                (addressKnown, provider) = FromAddress(pattern.Current.Value);
            var focus = AutomationElement.FocusedElement;
            if (focus?.Current.ControlType == ControlType.Edit)
                editing = true;
            else if (focus?.Current.ControlType == ControlType.Document && focus.TryGetCurrentPattern(ValuePattern.Pattern, out var documentPattern))
                editing = documentPattern is ValuePattern editable && !editable.Current.IsReadOnly;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException
            or ArgumentException or ExternalException or UnauthorizedAccessException) { }
        return new BrowserProbe(window, Environment.TickCount64, addressKnown, provider, editing);
    }

    private static readonly Condition AddressField = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "addressEditBox"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar-input"),
            new PropertyCondition(AutomationElement.NameProperty, "Address and search bar"),
            new PropertyCondition(AutomationElement.NameProperty, "Search or enter address"),
            new PropertyCondition(AutomationElement.NameProperty, "Search with Google or enter address"),
            new PropertyCondition(AutomationElement.NameProperty, "Γραμμή διευθύνσεων και αναζήτησης"),
            new PropertyCondition(AutomationElement.NameProperty, "Αναζήτηση ή εισαγωγή διεύθυνσης")));

    private static (bool Known, Provider? Provider) FromAddress(string value)
    {
        var address = value.Trim();
        if (!address.Contains("://", StringComparison.Ordinal))
            address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IdnHost.Contains('.'))
            return (false, null);
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        bool Is(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        if (host == "music.youtube.com") return (true, YouTubeMusic);
        if (Is("youtube.com") || Is("youtu.be") || Is("youtube-nocookie.com")) return (true, YouTube);
        if (Is("netflix.com")) return (true, Netflix);
        if (Is("primevideo.com") || (Is("amazon.com") || Is("amazon.co.uk") || Is("amazon.de")) &&
            (uri.AbsolutePath.StartsWith("/gp/video", StringComparison.OrdinalIgnoreCase) ||
             uri.AbsolutePath.StartsWith("/Amazon-Video", StringComparison.OrdinalIgnoreCase)))
            return (true, Prime);
        if (Is("hulu.com")) return (true, Hulu);
        if (Is("spotify.com")) return (true, Spotify);
        var name = host switch
        {
            "tv.apple.com" => "Apple TV",
            "music.apple.com" => "Apple Music",
            _ when Is("disneyplus.com") => "Disney+",
            _ when Is("max.com") || Is("hbomax.com") => "HBO Max",
            _ when Is("twitch.tv") => "Twitch",
            _ when Is("plex.tv") => "Plex",
            _ when host.StartsWith("music.amazon.", StringComparison.Ordinal) &&
                (Is("amazon.com") || Is("amazon.co.uk") || Is("amazon.de")) => "Amazon Music",
            _ when Is("soundcloud.com") => "SoundCloud",
            _ when Is("deezer.com") => "Deezer",
            _ when Is("tidal.com") => "Tidal",
            _ => ""
        };
        return (true, OtherProviders.FirstOrDefault(provider => provider.Name == name));
    }

    private static Provider? FromTitle(string title)
    {
        var text = title.Trim();
        var browserSeparator = text.LastIndexOf(" - ", StringComparison.Ordinal);
        if (browserSeparator > 0 && Browsers.Values.Any(browser =>
            text[(browserSeparator + 3)..].EndsWith(browser, StringComparison.OrdinalIgnoreCase)))
            text = text[..browserSeparator].Trim();
        return TitleProviders.FirstOrDefault(provider =>
            text.Equals(provider.Name, StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(" - " + provider.Name, StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(" | " + provider.Name, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(provider.Name + ":", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(provider.Name + " - ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(provider.Name + " | ", StringComparison.OrdinalIgnoreCase));
    }

    private static Provider? NativeProvider(string process) => process.ToLowerInvariant() switch
    {
        "spotify" => Spotify,
        "netflix" => Netflix,
        "hulu" => Hulu,
        "primevideo" => Prime,
        "vlc" => OtherProviders.Single(provider => provider.Name == "VLC"),
        "applemusic" => OtherProviders.Single(provider => provider.Name == "Apple Music"),
        "amazon music" => OtherProviders.Single(provider => provider.Name == "Amazon Music"),
        _ => null
    };

    private static bool SourceMatches(string process, Provider provider, string appId)
    {
        if (appId.Contains(process, StringComparison.OrdinalIgnoreCase) && process.Length > 2)
            return true;
        var compact = provider.Name.Replace(" ", "");
        return appId.Contains(compact, StringComparison.OrdinalIgnoreCase)
            || (process == "msedge" && appId.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase));
    }

    private static string LabelForSource(string appId)
    {
        if (appId.StartsWith("Microsoft.ZuneMusic", StringComparison.OrdinalIgnoreCase) ||
            appId.StartsWith("Microsoft.ZuneVideo", StringComparison.OrdinalIgnoreCase))
            return "Media Player";
        var known = TitleProviders.FirstOrDefault(provider => appId.Contains(provider.Name.Replace(" ", ""),
            StringComparison.OrdinalIgnoreCase));
        if (known is not null)
            return known.Name;
        if (appId.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase))
            return "Edge";
        var browserName = Browsers.FirstOrDefault(browser => appId.StartsWith(browser.Key, StringComparison.OrdinalIgnoreCase)).Value;
        if (browserName is not null)
            return browserName;
        if (appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var file = Path.GetFileNameWithoutExtension(appId);
            if (file.Length is > 1 and <= 36)
                return file;
        }
        var split = appId.IndexOf('_');
        if (split > 0)
        {
            var package = appId[..split];
            var product = package[(package.LastIndexOf('.') + 1)..];
            if (product.Length is > 2 and <= 32 && product.Any(char.IsAsciiLetter) &&
                product.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
                return product;
        }
        return "Windows Media";
    }

    private static ForegroundWindow Foreground()
    {
        var handle = GetForegroundWindow();
        var title = new StringBuilder(512);
        GetWindowText(handle, title, title.Capacity);
        GetWindowThreadProcessId(handle, out var pid);
        var processName = "";
        try
        {
            if (pid != 0)
            {
                using var process = Process.GetProcessById((int)pid);
                processName = process.ProcessName.ToLowerInvariant();
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { }
        return new ForegroundWindow(handle, processName, title.ToString());
    }

    private sealed record Provider(string Name, int PlayKey = 0, int BackKey = 0, int ForwardKey = 0, int FullscreenKey = 0)
    {
        public int Key(string action) => action switch
        {
            "playPause" => PlayKey, "back" => BackKey, "forward" => ForwardKey, "fullscreen" => FullscreenKey, _ => 0
        };
    }
    private sealed record ForegroundWindow(nint Handle, string Process, string Title);
    private sealed record BrowserProbe(ForegroundWindow Window, long Timestamp, bool AddressKnown, Provider? Provider, bool Editing);
    private sealed record MediaContext(ForegroundWindow Window, Provider? Provider, SessionInfo? Session, bool HasOtherSession,
        bool Editing, bool Background, bool SpotifyFallback);

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder title, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
}
