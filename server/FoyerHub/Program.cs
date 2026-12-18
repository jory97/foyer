// FoyerHub: management server for Foyer kiosks (Docs/agent-design.md §8, phase 3).
//   /kiosk          WebSocket that each kiosk dials out to (Bearer device token + X-Kiosk-Id)
//   /mcp            MCP endpoint for operator agents; every kiosk tool gains a kioskId argument
//   /console        human console: kiosk list, pending confirmations, audit feed (HTTP Basic)
// Kiosks still enforce their own policy; the hub only routes calls and collects approvals.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

var app = WebApplication.CreateBuilder(args).Build();
var cfg = app.Configuration;
var kioskTokens = cfg.GetSection("Kiosks").GetChildren().ToDictionary(c => c.Key, c => c.Value ?? "");
string operatorToken = cfg["OperatorToken"] ?? "";
string consoleUser = cfg["Console:User"] ?? "admin";
string consolePassword = cfg["Console:Password"] ?? "";
if (operatorToken.Length < 16 || consolePassword.Length < 8)
    throw new InvalidOperationException("Set OperatorToken (16+ chars) and Console:Password (8+ chars) in appsettings.json, environment or command line.");

var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var kiosks = new ConcurrentDictionary<string, KioskConnection>();
var confirms = new ConcurrentDictionary<string, PendingConfirm>();
var audit = new ConcurrentQueue<JsonObject>();
const int AuditKeep = 500; // ponytail: in-memory only, lost on restart; persist when the hub needs history
var callTimeout = TimeSpan.FromSeconds(120);      // covers the kiosk's 90 s confirmation wait + tool time
var confirmTimeout = TimeSpan.FromSeconds(85);    // answer before the kiosk gives up at 90 s

app.UseWebSockets();

// ── kiosks ──────────────────────────────────────────────────────────────────
app.Map("/kiosk", async (HttpContext ctx) =>
{
    string id = ctx.Request.Headers["X-Kiosk-Id"].ToString();
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!kioskTokens.TryGetValue(id, out var expected) || expected.Length == 0 || !SameText(ctx.Request.Headers.Authorization, "Bearer " + expected))
    {
        ctx.Response.StatusCode = 401;
        return;
    }

    var kiosk = new KioskConnection(id, await ctx.WebSockets.AcceptWebSocketAsync(), json);
    if (kiosks.TryGetValue(id, out var old)) old.Abort(); // a reconnect replaces the stale socket
    kiosks[id] = kiosk;
    app.Logger.LogInformation("kiosk {Id} connected", id);
    try
    {
        await kiosk.ReceiveLoopAsync(msg => OnKioskMessage(kiosk, msg));
    }
    catch (Exception ex) { app.Logger.LogInformation("kiosk {Id} dropped: {Msg}", id, ex.Message); }
    finally
    {
        kiosks.TryRemove(new KeyValuePair<string, KioskConnection>(id, kiosk));
        kiosk.FailPending();
        app.Logger.LogInformation("kiosk {Id} disconnected", id);
    }
});

void OnKioskMessage(KioskConnection kiosk, JsonElement msg)
{
    string? method = msg.TryGetProperty("method", out var m) ? m.GetString() : null;
    if (method == "audit" && msg.TryGetProperty("params", out var entry))
    {
        var e = JsonNode.Parse(entry.GetRawText())!.AsObject();
        e["kioskId"] = kiosk.Id;
        audit.Enqueue(e);
        while (audit.Count > AuditKeep) audit.TryDequeue(out _);
    }
    else if (method == "confirm" && msg.TryGetProperty("id", out var id))
    {
        _ = AskHumanAsync(kiosk, id.Clone(), msg.GetProperty("params").Clone());
    }
}

async Task AskHumanAsync(KioskConnection kiosk, JsonElement requestId, JsonElement p)
{
    var pending = new PendingConfirm(Guid.NewGuid().ToString("N")[..12], kiosk.Id, p, DateTime.Now);
    confirms[pending.Id] = pending;
    bool approved = false;
    try { approved = await pending.Answer.Task.WaitAsync(confirmTimeout); }
    catch (TimeoutException) { }
    finally { confirms.TryRemove(pending.Id, out _); }
    await kiosk.SendAsync(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = JsonNode.Parse(requestId.GetRawText()),
        ["result"] = new JsonObject { ["approved"] = approved, ["by"] = pending.DecidedBy },
    });
}

// ── operator agents (MCP Streamable HTTP, JSON responses only) ────────────────
app.MapMethods("/mcp", new[] { "GET", "DELETE" }, () => Results.StatusCode(405));
app.MapPost("/mcp", async (HttpContext ctx) =>
{
    if (ctx.Request.Headers.Origin.Count > 0) return Results.StatusCode(403); // not for browsers
    if (!SameText(ctx.Request.Headers.Authorization, "Bearer " + operatorToken)) return Results.StatusCode(401);

    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
    var msg = doc.RootElement;
    if (!msg.TryGetProperty("id", out var id)) return Results.StatusCode(202);

    var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
    try
    {
        var p = msg.TryGetProperty("params", out var pp) ? pp : default;
        reply["result"] = await McpAsync(msg.GetProperty("method").GetString(), p);
    }
    catch (Exception ex)
    {
        reply["error"] = new JsonObject { ["code"] = ex is NotSupportedException ? -32601 : -32602, ["message"] = ex.Message };
    }
    return Results.Text(reply.ToJsonString(json), "application/json");
});

async Task<JsonNode?> McpAsync(string? method, JsonElement p)
{
    switch (method)
    {
        case "initialize":
            var asked = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("protocolVersion", out var v) ? v.GetString() : null;
            return new JsonObject
            {
                ["protocolVersion"] = asked is "2025-06-18" or "2025-03-26" ? asked : "2025-06-18",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "foyer-hub", ["version"] = typeof(KioskConnection).Assembly.GetName().Version?.ToString(3) },
            };
        case "ping":
            return new JsonObject();
        case "tools/list":
            return new JsonObject { ["tools"] = await ListToolsAsync() };
        case "tools/call":
            string name = p.GetProperty("name").GetString() ?? "";
            var args = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? JsonNode.Parse(a.GetRawText())!.AsObject() : new JsonObject();
            if (name == "list_kiosks")
                return TextResult(true, KioskList().ToJsonString(json));
            string kioskId = args["kioskId"]?.GetValue<string>() ?? throw new ArgumentException("kioskId is required");
            if (!kiosks.TryGetValue(kioskId, out var kiosk)) return TextResult(false, $"kiosk '{kioskId}' is not connected");
            args.Remove("kioskId");
            var result = await kiosk.RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args }, callTimeout);
            return JsonNode.Parse(result.GetRawText());
        default:
            throw new NotSupportedException($"method not found: {method}");
    }
}

/// <summary>list_kiosks plus every tool any connected kiosk offers its operator, each with a required kioskId.</summary>
async Task<JsonArray> ListToolsAsync()
{
    var tools = new JsonArray
    {
        new JsonObject
        {
            ["name"] = "list_kiosks",
            ["description"] = "List configured kiosks and whether each is connected. Every other tool takes the kioskId to run on.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        },
    };
    var lists = await Task.WhenAll(kiosks.Values.Select(async k =>
    {
        try { return await k.RequestAsync("tools/list", new JsonObject(), TimeSpan.FromSeconds(5)); }
        catch { return default; }
    }));
    var seen = new HashSet<string>();
    foreach (var list in lists.Where(l => l.ValueKind == JsonValueKind.Object))
        foreach (var t in list.GetProperty("tools").EnumerateArray())
        {
            var tool = JsonNode.Parse(t.GetRawText())!.AsObject();
            if (!seen.Add(tool["name"]!.GetValue<string>())) continue;
            var schema = tool["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
            (schema["properties"] ??= new JsonObject()).AsObject()["kioskId"] = new JsonObject { ["type"] = "string", ["description"] = "Target kiosk (see list_kiosks)." };
            (schema["required"] ??= new JsonArray()).AsArray().Add("kioskId");
            tool["inputSchema"] = schema;
            tools.Add(tool);
        }
    return tools;
}

JsonArray KioskList() => new(kioskTokens.Keys.Order().Select(id => (JsonNode)new JsonObject
{
    ["kioskId"] = id,
    ["online"] = kiosks.TryGetValue(id, out var k),
    ["connectedAt"] = k?.ConnectedAt.ToString("o"),
}).ToArray());

static JsonObject TextResult(bool ok, string text) =>
    new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = !ok };

// ── human console ───────────────────────────────────────────────────────────
bool ConsoleAuthorized(HttpContext ctx)
{
    string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{consoleUser}:{consolePassword}"));
    if (SameText(ctx.Request.Headers.Authorization, expected)) return true;
    ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"Foyer Hub\"";
    return false;
}

app.MapGet("/console", (HttpContext ctx) => ConsoleAuthorized(ctx)
    ? Results.File(Path.Combine(AppContext.BaseDirectory, "console.html"), "text/html; charset=utf-8")
    : Results.StatusCode(401));

app.MapGet("/console/api/state", (HttpContext ctx) => ConsoleAuthorized(ctx)
    ? Results.Text(new JsonObject
    {
        ["kiosks"] = KioskList(),
        ["confirms"] = new JsonArray(confirms.Values.OrderBy(c => c.Created).Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id,
            ["kioskId"] = c.KioskId,
            ["created"] = c.Created.ToString("o"),
            ["request"] = JsonNode.Parse(c.Request.GetRawText()),
        }).ToArray()),
        ["audit"] = new JsonArray(audit.Reverse().Take(100).Select(e => e.DeepClone()).ToArray()),
    }.ToJsonString(json), "application/json")
    : Results.StatusCode(401));

app.MapPost("/console/api/confirm/{id}", (HttpContext ctx, string id, bool approve) =>
{
    if (!ConsoleAuthorized(ctx)) return Results.StatusCode(401);
    // Basic auth is sent by the browser automatically; a custom header blocks cross-site form posts.
    if (ctx.Request.Headers["X-Foyer-Console"] != "1") return Results.StatusCode(403);
    if (!confirms.TryGetValue(id, out var c)) return Results.NotFound();
    c.DecidedBy = consoleUser;
    c.Answer.TrySetResult(approve);
    return Results.Ok();
});

app.Run();

static bool SameText(string? a, string b) =>
    a != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

sealed class PendingConfirm(string id, string kioskId, JsonElement request, DateTime created)
{
    public string Id { get; } = id;
    public string KioskId { get; } = kioskId;
    public JsonElement Request { get; } = request;
    public DateTime Created { get; } = created;
    public string? DecidedBy { get; set; }
    public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>One kiosk's socket: JSON-RPC requests out (with replies matched by id), messages in.</summary>
sealed class KioskConnection(string id, WebSocket ws, JsonSerializerOptions json)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private int _seq;

    public string Id { get; } = id;
    public DateTime ConnectedAt { get; } = DateTime.Now;

    public async Task<JsonElement> RequestAsync(string method, JsonObject p, TimeSpan timeout)
    {
        string reqId = $"h{Interlocked.Increment(ref _seq)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;
        try
        {
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = reqId, ["method"] = method, ["params"] = p });
            var reply = await tcs.Task.WaitAsync(timeout);
            if (reply.TryGetProperty("error", out var err)) throw new InvalidOperationException(err.GetProperty("message").GetString());
            return reply.GetProperty("result");
        }
        finally { _pending.TryRemove(reqId, out _); }
    }

    public async Task SendAsync(JsonObject msg)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString(json));
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sendLock.Release(); }
    }

    public async Task ReceiveLoopAsync(Action<JsonElement> onMessage)
    {
        var buffer = new byte[64 * 1024];
        while (ws.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            var msg = JsonDocument.Parse(message.ToArray()).RootElement.Clone();
            if (!msg.TryGetProperty("method", out _) && msg.TryGetProperty("id", out var rid) && _pending.TryRemove(rid.ToString(), out var waiter))
                waiter.TrySetResult(msg);
            else
                onMessage(msg);
        }
    }

    public void FailPending()
    {
        foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException($"kiosk '{Id}' disconnected"));
    }

    public void Abort() => ws.Abort();
}
