using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace CouchRemote;

internal sealed class RemoteHost : IDisposable
{
    public const int Port = 8765;
    private const string Cookie = "__Host-CouchRemote";
    private readonly WebApplication app;
    private readonly string deviceFile;
    private readonly object pairingLock = new();
    private readonly SemaphoreSlim controller = new(1, 1);
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly bool testMode;
    private readonly string? testJumpFile;
    private readonly MediaController media;
    private string? code;
    private int attempts;
    private DateTimeOffset expires;
    private string? deviceHash;
    private CancellationTokenSource authorization = new();
    private readonly MonitorController monitors = new();

    public RemoteHost(Network[] networks, string storage, X509Certificate2 certificate, ScreenDimmer dimmer,
        bool testMode = false)
    {
        this.testMode = testMode;
        testJumpFile = testMode ? Path.Combine(storage, "test-jump") : null;
        media = new MediaController(testMode ? Path.Combine(storage, "test-media") : null);
        deviceFile = Path.Combine(storage, "device.sha256");
        if (File.Exists(deviceFile))
            deviceHash = File.ReadAllText(deviceFile);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 4096;
            server.Limits.MaxConcurrentConnections = 32;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            foreach (var address in networks.Select(network => network.Address).Prepend(IPAddress.Loopback))
            {
                server.Listen(address, testMode ? 0 : Port, options =>
                {
                    options.Protocols = HttpProtocols.Http1;
                    options.UseHttps(certificate);
                });
            }
        });

        app = builder.Build();
        app.Use(async (context, next) =>
        {
            var local = context.Connection.LocalIpAddress;
            var remote = context.Connection.RemoteIpAddress;
            var loopback = local is not null && IPAddress.IsLoopback(local);
            var validHost = context.Request.Host.Port == context.Connection.LocalPort
                && (context.Request.Host.Host == local?.ToString() || (loopback && context.Request.Host.Host == "localhost"));
            if (!validHost || local is null || remote is null || (!loopback &&
                !networks.Any(network => network.Address.Equals(local) && network.Contains(remote))))
            {
                context.Response.StatusCode = 403;
                return;
            }

            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "accelerometer=(self), gyroscope=(self)";
            headers.ContentSecurityPolicy = "default-src 'self'; connect-src 'self' wss://" + context.Request.Host.Value +
                "; script-src 'self'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.UseWebSockets();
        app.MapGet("/api/session", (HttpContext context) => Results.Json(new { paired = GetAuthorization(context) is not null }));
        app.MapGet("/api/media", async (HttpContext context) =>
        {
            if (GetAuthorization(context) is null)
                return Results.Unauthorized();
            return Results.Json(await media.ReadAsync());
        });
        app.MapPost("/api/pair", Pair);
        app.MapGet("/api/displays", (HttpContext context) => WithDevice(context, () => Results.Json(
            monitors.Read().Select(display => new { display.Id, display.Number, display.Name, display.Primary,
                display.X, display.Y, display.Width, display.Height, display.Brightness, dimming = dimmer.GetLevel(display.Surface) }))));
        app.MapGet("/api/displays/layout", (HttpContext context) => WithDevice(context, () => Results.Json(
            monitors.Layout().Select(display => new { display.Id, display.Number, display.Name, display.Primary }))));
        app.MapPost("/api/displays/identify", (HttpContext context) => WithDevice(context, () =>
        {
            if (!testMode)
                monitors.Identify();
            return Results.NoContent();
        }, requireOrigin: true));
        app.MapPost("/api/displays/brightness", (HttpContext context, BrightnessCommand request) => WithDevice(context,
            () =>
            {
                if (request.Level is < 0 or > 100 || string.IsNullOrEmpty(request.Id) || request.Id.Length > 120)
                    return Results.BadRequest();
                var result = testMode ? 0 : monitors.Set(request.Id, request.Level);
                return Results.Json(new { changed = result });
            }, requireOrigin: true));
        app.MapPost("/api/displays/dimming", async (HttpContext context, BrightnessCommand request) =>
        {
            if (!SameOrigin(context))
                return Results.StatusCode(403);
            var authorized = GetAuthorization(context);
            if (authorized is null)
                return Results.Unauthorized();
            if (request.Level is < ScreenDimmer.MinimumLevel or > 100 || request.Id is not { Length: 24 })
                return Results.BadRequest();
            var display = monitors.Find(request.Id);
            if (display is null)
                return Results.NotFound();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(authorized.Value, context.RequestAborted);
            var level = await dimmer.SetAsync(display.Surface, display.Bounds, request.Level, lifetime.Token);
            return Results.Json(new { level });
        });
        app.MapPost("/api/displays/dimming/reset", async (HttpContext context) =>
        {
            if (!SameOrigin(context))
                return Results.StatusCode(403);
            var authorized = GetAuthorization(context);
            if (authorized is null)
                return Results.Unauthorized();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(authorized.Value, context.RequestAborted);
            await dimmer.ResetAsync(lifetime.Token);
            return Results.NoContent();
        });
        app.Map("/control", Control);
        app.Start();
    }

    public bool HasDevice { get { lock (pairingLock) return deviceHash is not null; } }
    public bool PairingOpen { get { lock (pairingLock) return code is not null && expires > DateTimeOffset.UtcNow && attempts < 8; } }

    public string OpenPairing()
    {
        lock (pairingLock)
        {
            expires = DateTimeOffset.UtcNow.AddMinutes(2);
            attempts = 0;
            return code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8");
        }
    }

    public void Revoke()
    {
        lock (pairingLock)
        {
            File.Delete(deviceFile);
            code = null;
            deviceHash = null;
            ReplaceAuthorization();
        }
    }

    private IResult Pair(HttpContext context, PairingRequest request)
    {
        if (!SameOrigin(context))
            return Results.StatusCode(403);

        lock (pairingLock)
        {
            if (code is null || DateTimeOffset.UtcNow >= expires || attempts >= 8)
                return Results.StatusCode(409);
            attempts++;
            if (request.Code is not { Length: 8 } || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(request.Code), Encoding.ASCII.GetBytes(code)))
                return Results.Unauthorized();

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var hash = Hash(token);
            File.WriteAllText(deviceFile + ".tmp", hash);
            File.Move(deviceFile + ".tmp", deviceFile, true);
            deviceHash = hash;
            code = null;
            ReplaceAuthorization();
            context.Response.Cookies.Append(Cookie, token, new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(90)
            });
            return Results.NoContent();
        }
    }

    private CancellationToken? GetAuthorization(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(Cookie, out var token) || token.Length != 64)
            return null;
        lock (pairingLock)
            return deviceHash is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Hash(token)), Encoding.ASCII.GetBytes(deviceHash)) ? authorization.Token : null;
    }

    private void ReplaceAuthorization()
    {
        authorization.Cancel();
        authorization.Dispose();
        authorization = new CancellationTokenSource();
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool SameOrigin(HttpContext context) =>
        context.Request.Headers.Origin == "https://" + context.Request.Host.Value;

    private IResult WithDevice(HttpContext context, Func<IResult> action, bool requireOrigin = false)
    {
        if (requireOrigin && !SameOrigin(context))
            return Results.StatusCode(403);
        return GetAuthorization(context) is null ? Results.Unauthorized() : action();
    }

    private async Task Control(HttpContext context)
    {
        var authorized = GetAuthorization(context);
        if (!context.WebSockets.IsWebSocketRequest || !SameOrigin(context) || authorized is null)
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (!await controller.WaitAsync(0, context.RequestAborted))
        {
            context.Response.StatusCode = 409;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(authorized.Value, context.RequestAborted);
            using var input = new RemoteInput(testMode);
            var buffer = new byte[8192];
            await socket.SendAsync("ready"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
            while (!lifetime.IsCancellationRequested)
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(7));
                var length = 0;
                WebSocketReceiveResult result;
                do
                {
                    if (length == buffer.Length)
                        return;
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), lifetime.Token);
                    if (result.MessageType != WebSocketMessageType.Text)
                        return;
                    length += result.Count;
                } while (!result.EndOfMessage);

                InputCommand? command;
                try { command = JsonSerializer.Deserialize<InputCommand>(buffer.AsSpan(0, length), json); }
                catch (JsonException) { return; }
                if (command?.Type == "ping")
                    await socket.SendAsync("pong"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
                else if (command is not null)
                {
                    try
                    {
                        if (command.Type == "media")
                            await media.ApplyAsync(command.Action, input);
                        else if (command.Type == "displayJump" && command.DisplayId is { Length: 24 } id)
                        {
                            if (monitors.Find(id) is { } display)
                            {
                                input.JumpTo(display);
                                if (testJumpFile is not null)
                                    await File.WriteAllTextAsync(testJumpFile, JsonSerializer.Serialize(new
                                    {
                                        display.Id, x = display.X + display.Width / 2, y = display.Y + display.Height / 2
                                    }, json), lifetime.Token);
                            }
                            else
                                await socket.SendAsync("display-missing"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
                        }
                        else
                            input.Apply(command);
                    }
                    catch (InvalidOperationException)
                    {
                        await socket.SendAsync("input-error"u8.ToArray(), WebSocketMessageType.Text, true, lifetime.Token);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally { controller.Release(); }
    }

    public void Dispose()
    {
        authorization.Cancel();
        app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        authorization.Dispose();
    }

    internal static void RunTest()
    {
        var directory = Environment.GetEnvironmentVariable("COUCHREMOTE_TEST_DIR") ??
            throw new InvalidOperationException("Set COUCHREMOTE_TEST_DIR for the loopback test host.");
        Directory.CreateDirectory(directory);
        using var certificate = Certificates.CreateServer(directory, []);
        using var dimmer = new ScreenDimmer(dryRun: true);
        using var host = new RemoteHost([], directory, certificate, dimmer, testMode: true);
        File.WriteAllText(Path.Combine(directory, "test-port"), new Uri(host.app.Urls.Single()).Port.ToString());
        File.WriteAllText(Path.Combine(directory, "test-code"), host.OpenPairing());
        using var timer = new System.Windows.Forms.Timer { Interval = 180_000 };
        timer.Tick += (_, _) => Application.ExitThread();
        timer.Start();
        Application.Run();
    }

    private sealed record PairingRequest(string? Code);
    private sealed record BrightnessCommand(string Id, int Level);
}
