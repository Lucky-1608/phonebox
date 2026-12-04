using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public static class TrackpadHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private const int MaxMovementDelta = 500;
    private const int MaxScrollDelta = 1000;

    /// <summary>The multi-finger gestures the phone sends: <c>swipe3up</c>, <c>swipe4left</c>, <c>spread</c>, <c>pinch</c>.</summary>
    internal static readonly Regex GestureName = new("^(?:swipe(?<n>[34])(?<dir>up|down|left|right)|(?<pinch>spread|pinch))$", RegexOptions.Compiled);

    public static bool IsAllowed(AgentConfig config) =>
        (config.QuickBar.Enabled && config.QuickBar.AllowInput)
        || config.Widgets(enabledPagesOnly: true).Any(w => w.Type == "trackpad" && w.Bool("control") == true);

    private static volatile bool _executionErrorLogged;

    /// <summary>The first failure to act on the phone's input (macOS refusing without the Accessibility permission, say) is logged; the phone gets no answer.</summary>
    private static void ReportFailure(ILogger? log, Exception ex)
    {
        if (_executionErrorLogged) return;
        _executionErrorLogged = true;
        log?.LogWarning(ex, "Trackpad execution failed");
    }

    public static void ProcessPayload(ReadOnlySpan<byte> utf8, ConfigStore config, ILogger? log = null)
    {
        var snapshot = config.Get();
        if (!IsAllowed(snapshot))
        {
            log?.LogDebug("Trackpad payload ignored: widget not enabled with control=true");
            return;
        }

        try
        {
            var msg = JsonSerializer.Deserialize<TrackpadPayload>(utf8, JsonOpts);
            if (msg is not null)
            {
                try
                {
                    Execute(msg, ex => ReportFailure(log, ex));
                }
                catch (Exception ex)
                {
                    ReportFailure(log, ex);
                }
            }
        }
        catch (JsonException ex)
        {
            log?.LogDebug(ex, "Failed to parse trackpad payload");
        }
    }

    public static void Execute(TrackpadPayload msg, Action<Exception>? onFailure = null)
    {
        var action = (msg.Type ?? msg.Action)?.ToLowerInvariant();
        switch (action)
        {
            case "move":
            {
                var dxVal = msg.Dx;
                var dyVal = msg.Dy;
                var dx = dxVal is not null && double.IsFinite(dxVal.Value)
                    ? Math.Clamp((int)Math.Round(dxVal.Value), -MaxMovementDelta, MaxMovementDelta) : 0;
                var dy = dyVal is not null && double.IsFinite(dyVal.Value)
                    ? Math.Clamp((int)Math.Round(dyVal.Value), -MaxMovementDelta, MaxMovementDelta) : 0;
                if (dx != 0 || dy != 0) KeySender.MouseMove(dx, dy);
                break;
            }
            case "click":
                _leftButtonDown = false;
                KeySender.MouseClick();
                break;
            case "mousedown" or "down":
                _leftButtonDown = true;
                KeySender.MouseDown();
                break;
            case "mouseup" or "up":
                _leftButtonDown = false;
                KeySender.MouseUp();
                break;
            case "rightclick":
                KeySender.MouseRightClick();
                break;
            case "scroll":
            {
                var deltaVal = msg.Delta ?? msg.Dy;
                var delta = deltaVal is not null && double.IsFinite(deltaVal.Value)
                    ? Math.Clamp((int)Math.Round(deltaVal.Value), -MaxScrollDelta, MaxScrollDelta) : 0;
                var scrollDx = msg.Dx;
                var hDelta = scrollDx is not null && double.IsFinite(scrollDx.Value)
                    ? Math.Clamp((int)Math.Round(scrollDx.Value), -MaxScrollDelta, MaxScrollDelta) : 0;
                if (hDelta != 0) KeySender.MouseHorizontalScroll(hDelta);
                if (delta != 0) KeySender.MouseScroll(delta);
                break;
            }
            case "hscroll":
            {
                var hVal = msg.Delta ?? msg.Dx;
                var hDelta = hVal is not null && double.IsFinite(hVal.Value)
                    ? Math.Clamp((int)Math.Round(hVal.Value), -MaxScrollDelta, MaxScrollDelta) : 0;
                if (hDelta != 0) KeySender.MouseHorizontalScroll(hDelta);
                break;
            }
            case "zoom":
            {
                var zVal = msg.Steps ?? msg.Delta ?? msg.Dy;
                var steps = zVal is not null && double.IsFinite(zVal.Value)
                    ? Math.Clamp((int)Math.Round(zVal.Value), -8, 8) : 0;
                if (steps != 0) KeySender.MouseZoom(steps);
                break;
            }
            case "release":
                if (_leftButtonDown)
                {
                    _leftButtonDown = false;
                    KeySender.MouseUp();
                }
                break;
            case "ping" or "focus-subscribe":
                break;
            case "text":
                if (!string.IsNullOrEmpty(msg.Text) && msg.Text.Length <= 1024)
                    KeySender.TypeText(msg.Text);
                break;
            case "key":
                if (!string.IsNullOrEmpty(msg.Key))
                    KeySender.PressNavigationKey(msg.Key);
                break;
            case "paste":
                if (!string.IsNullOrEmpty(msg.Text) && msg.Text.Length <= 32_768)
                    KeySender.PasteText(msg.Text);
                break;
            default:
                // swipe3up, swipe4left, spread, pinch...: macOS only; anything else is ignored
                if (action is not null && GestureName.IsMatch(action)) KeySender.MouseGesture(action, onFailure);
                break;
        }
    }

    private static volatile bool _leftButtonDown;

    public static Task HandleWebSocketAsync(WebSocket ws, ConfigStore config, ILogger? log, CancellationToken ct) =>
        HandleWebSocketAsync(ws, config, null, log, ct);

    public static async Task HandleWebSocketAsync(WebSocket ws, ConfigStore config, RemoteKeyboardFocus? focus, ILogger? log, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sendLock = new SemaphoreSlim(1, 1);
        IDisposable? focusSub = null;
        var lastActivity = Environment.TickCount64;

        async Task SendJsonAsync(object payload)
        {
            if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            catch { }
            finally { sendLock.Release(); }
        }

        // 2-second watchdog: releases held mouse button if phone stalls or disconnects mid-drag
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdog = Task.Run(async () =>
        {
            while (!watchdogCts.IsCancellationRequested)
            {
                try { await Task.Delay(500, watchdogCts.Token); } catch { break; }
                if (_leftButtonDown && Environment.TickCount64 - Volatile.Read(ref lastActivity) > 2000)
                {
                    _leftButtonDown = false;
                    try { KeySender.MouseUp(); } catch { }
                }
            }
        });

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                Volatile.Write(ref lastActivity, Environment.TickCount64);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (ws.State == WebSocketState.CloseReceived)
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                    break;
                }
                if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                {
                    try
                    {
                        var span = buffer.AsSpan(0, result.Count);
                        var msg = JsonSerializer.Deserialize<TrackpadPayload>(span, JsonOpts);
                        if (msg is null) continue;
                        var act = (msg.Type ?? msg.Action)?.ToLowerInvariant();
                        if (act == "focus-subscribe" && focus is not null && focusSub is null)
                        {
                            focusSub = focus.Subscribe(f => _ = SendJsonAsync(new { type = "focus", target = f.Target, editable = f.Editable, password = f.Password }));
                            continue;
                        }
                        if (act == "paste")
                        {
                            if (!IsAllowed(config.Get())) continue;
                            if (focus is not null && !focus.Accepts(msg.Target))
                            {
                                await SendJsonAsync(new { type = "paste-result", ok = false, error = "Focus changed on PC" });
                                continue;
                            }
                            var ok = !string.IsNullOrEmpty(msg.Text) && KeySender.PasteText(msg.Text);
                            await SendJsonAsync(new { type = "paste-result", ok });
                            continue;
                        }
                        if (act == "text" && focus is not null && !focus.Accepts(msg.Target))
                        {
                            await SendJsonAsync(new { type = "input-error", error = "Focus changed on PC" });
                            continue;
                        }
                        ProcessPayload(span, config, log);
                    }
                    catch (Exception ex)
                    {
                        log?.LogDebug(ex, "Trackpad payload processing error");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            log?.LogDebug(ex, "Trackpad WebSocket connection closed");
        }
        catch (Exception ex)
        {
            log?.LogDebug(ex, "Trackpad WebSocket error");
        }
        finally
        {
            watchdogCts.Cancel();
            try { await watchdog; } catch { }
            focusSub?.Dispose();
            sendLock.Dispose();
            if (_leftButtonDown)
            {
                _leftButtonDown = false;
                try { KeySender.MouseUp(); } catch { }
            }
        }
    }

    public static async Task HandleEndpoint(HttpContext ctx)
    {
        var config = ctx.RequestServices?.GetService<ConfigStore>();
        var focus = ctx.RequestServices?.GetService<RemoteKeyboardFocus>();
        var log = ctx.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("PhoneBox.Agent.Trackpad");

        // Fail closed: ConfigStore is required and must have the widget or QuickBar input enabled
        if (config is null || !IsAllowed(config.Get()))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (ctx.WebSockets.IsWebSocketRequest)
        {
            try
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                await HandleWebSocketAsync(ws, config, focus, log, ctx.RequestAborted);
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException ex)
            {
                log?.LogDebug(ex, "Trackpad WebSocket accept failed");
            }
            catch (Exception ex)
            {
                log?.LogDebug(ex, "Trackpad endpoint error");
            }
            return;
        }

        // Side effects require POST with a JSON body; GET or other methods do nothing
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            if (ctx.Request.ContentLength is > 0)
            {
                using var mem = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(mem, ctx.RequestAborted);
                ProcessPayload(mem.ToArray(), config, log);
            }
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
    }
}

public record TrackpadPayload(
    string? Type,
    string? Action,
    double? Dx,
    double? Dy,
    double? Delta,
    double? Steps = null,
    string? Text = null,
    string? Key = null,
    string? Target = null);
