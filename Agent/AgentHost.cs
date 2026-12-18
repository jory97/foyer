using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace FoyerApp
{
    /// <summary>A capability an agent can call. Risk: low | medium | high.</summary>
    public sealed record AgentTool(string Name, string Description, string Risk, JsonObject InputSchema, Func<JsonElement, Task<object?>> Run);

    /// <summary>Tool result returned to MCP clients as an image instead of text.</summary>
    public sealed record PngImage(string Base64);

    /// <summary>
    /// Tool registry, policy check, audit log and the local MCP endpoint (Docs/agent-design.md, phase 1).
    /// Every call goes through CallAsync, whatever interface it came from.
    /// </summary>
    public sealed class AgentHost : IDisposable
    {
        private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(15);
        private static readonly string[] McpVersions = { "2025-06-18", "2025-03-26" };
        // Output goes to logs and agents, never into HTML: keep non-ASCII (device names) readable.
        public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement;

        // Content tools come and go on the UI thread while MCP requests read from the thread pool.
        private readonly ConcurrentDictionary<string, AgentTool> _tools = new();
        private readonly Dictionary<string, Rules> _policy = new();

        /// <summary>One principal's policy. Limits: { tool: { arg: { min, max, allow[] } } }.</summary>
        private sealed record Rules(string[] Allow, string[] Confirm, JsonElement Limits, int RatePerMinute)
        {
            public readonly Queue<DateTime> Recent = new();
        }
        private readonly Dispatcher _ui;
        private readonly string _logDir;
        private readonly object _logLock = new();
        private HttpListener? _http;
        private string? _token;

        public AgentHost(Dispatcher ui, JsonElement agentConfig, string baseDir)
        {
            _ui = ui;
            _logDir = Path.Combine(baseDir, "logs");
            if (agentConfig.TryGetProperty("Policy", out var policy))
                foreach (var p in policy.EnumerateObject())
                    _policy[p.Name] = new Rules(
                        Strings(p.Value, "allow"),
                        Strings(p.Value, "confirm"),
                        p.Value.TryGetProperty("limits", out var lim) ? lim.Clone() : default,
                        p.Value.TryGetProperty("rateLimitPerMinute", out var rate) ? rate.GetInt32() : 0);

            Directory.CreateDirectory(_logDir);
            foreach (var f in Directory.GetFiles(_logDir, "agent-audit-*.jsonl"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-30)) File.Delete(f);
        }

        public void Register(AgentTool tool) => _tools[tool.Name] = tool;

        public IEnumerable<string> Names => _tools.Keys;

        /// <summary>Records a Foyer event (presence.changed, app.exited...) in the audit log, which also syncs it to the management server.</summary>
        public void Event(string name, JsonObject data) => Audit(new JsonObject
        {
            ["time"] = DateTime.Now.ToString("o"),
            ["principal"] = "system",
            ["tool"] = name,
            ["args"] = data.DeepClone(),
            ["decision"] = "event",
            ["ok"] = true,
            ["error"] = null,
            ["durationMs"] = 0,
        });

        /// <summary>Asks a human to approve a call (principal, tool, args). Set while the operator console is connected.</summary>
        public Func<string, AgentTool, JsonElement, Task<bool>>? Confirmer { get; set; }

        /// <summary>Raised after every audit entry is written (used to sync the audit log to the management server).</summary>
        public event Action<JsonObject>? Audited;

        public void Unregister(Func<string, bool> match)
        {
            foreach (var name in _tools.Keys.Where(match)) _tools.TryRemove(name, out _);
        }

        /// <summary>Tools the principal may call, in the MCP tools/list shape.</summary>
        public JsonArray ToolsFor(string principal) => new(_tools.Values
            .Where(t => Deny(principal, t) == null && (Confirmer != null || !NeedsConfirm(principal, t)))
            .OrderBy(t => t.Name)
            .Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.InputSchema.DeepClone() })
            .ToArray());

        /// <summary>Returns why the principal may not call the tool with these args, or null if it may. Args are checked against limits only when given.</summary>
        public string? Deny(string principal, AgentTool tool, JsonElement args = default)
        {
            if (!_policy.TryGetValue(principal, out var p)) return $"no policy for '{principal}'";
            if (!p.Allow.Any(a => Matches(a, tool))) return $"'{tool.Name}' is not allowed for {principal}";
            if (args.ValueKind == JsonValueKind.Object && p.Limits.ValueKind == JsonValueKind.Object && p.Limits.TryGetProperty(tool.Name, out var limits))
                foreach (var rule in limits.EnumerateObject())
                {
                    if (!args.TryGetProperty(rule.Name, out var v)) continue; // missing args are the tool's own validation
                    var r = rule.Value;
                    bool number = v.ValueKind == JsonValueKind.Number;
                    if (r.TryGetProperty("min", out var min) && !(number && v.GetDouble() >= min.GetDouble()) ||
                        r.TryGetProperty("max", out var max) && !(number && v.GetDouble() <= max.GetDouble()) ||
                        r.TryGetProperty("allow", out var allow) && !(v.ValueKind == JsonValueKind.String && Strings(allow).Any(g => Glob(g, v.GetString()!))))
                        return $"'{rule.Name}' = {v.GetRawText()} is outside the {principal} limit for '{tool.Name}'";
                }
            return null;
        }

        public bool NeedsConfirm(string principal, AgentTool tool) =>
            _policy.TryGetValue(principal, out var p) && p.Confirm.Any(c => Matches(c, tool));

        /// <summary>Sliding one-minute window per principal; 0 means unlimited.</summary>
        private bool TakeRate(string principal)
        {
            if (!_policy.TryGetValue(principal, out var p) || p.RatePerMinute <= 0) return true;
            lock (p.Recent)
            {
                var now = DateTime.UtcNow;
                while (p.Recent.Count > 0 && now - p.Recent.Peek() > TimeSpan.FromMinutes(1)) p.Recent.Dequeue();
                if (p.Recent.Count >= p.RatePerMinute) return false;
                p.Recent.Enqueue(now);
                return true;
            }
        }

        public async Task<(bool Ok, object? Result)> CallAsync(string principal, string name, JsonElement args)
        {
            var sw = Stopwatch.StartNew();
            string decision = "denied";
            bool ok = false;
            object? result;
            try
            {
                if (!_tools.TryGetValue(name, out var tool)) result = $"unknown tool '{name}'";
                else if (Deny(principal, tool, args) is string why) result = why;
                else if (!TakeRate(principal)) result = $"rate limit reached for {principal}";
                else if (NeedsConfirm(principal, tool) && Confirmer == null) result = $"'{name}' needs human confirmation and no operator console is connected";
                else if (NeedsConfirm(principal, tool) && !await Confirmer!(principal, tool, args)) { decision = "rejected"; result = $"'{name}' was not approved by an operator"; }
                else
                {
                    decision = NeedsConfirm(principal, tool) ? "confirmed" : "allowed";
                    var run = await _ui.InvokeAsync(() => tool.Run(args)); // tools touch WPF/WebView2: start on the UI thread
                    if (await Task.WhenAny(run, Task.Delay(ToolTimeout)) != run) result = $"timed out after {ToolTimeout.TotalSeconds}s";
                    else { result = await run; ok = true; }
                }
            }
            catch (Exception ex) { result = ex.Message; }

            Audit(new JsonObject
            {
                ["time"] = DateTime.Now.ToString("o"),
                ["principal"] = principal,
                ["tool"] = name,
                ["args"] = JsonNode.Parse(args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText()),
                ["decision"] = decision,
                ["ok"] = ok,
                ["error"] = ok ? null : result?.ToString(),
                ["durationMs"] = sw.ElapsedMilliseconds,
            });
            return (ok, result);
        }

        public string[] ReadAudit(int lines)
        {
            var f = AuditPath();
            lock (_logLock) return File.Exists(f) ? File.ReadLines(f).TakeLast(lines).ToArray() : Array.Empty<string>();
        }

        private string AuditPath() => Path.Combine(_logDir, $"agent-audit-{DateTime.Now:yyyyMMdd}.jsonl");

        private void Audit(JsonObject entry)
        {
            try { lock (_logLock) File.AppendAllText(AuditPath(), entry.ToJsonString(Json) + "\n"); }
            catch (Exception ex) { Debug.WriteLine($"agent audit write failed: {ex.Message}"); }
            Audited?.Invoke(entry);
        }

        /// <summary>MCP tools/call result shape for a CallAsync outcome.</summary>
        public static JsonObject McpResult(bool ok, object? result)
        {
            JsonNode content = result is PngImage img
                ? new JsonObject { ["type"] = "image", ["data"] = img.Base64, ["mimeType"] = "image/png" }
                : new JsonObject { ["type"] = "text", ["text"] = result as string ?? JsonSerializer.Serialize(result, Json) };
            return new JsonObject { ["content"] = new JsonArray(content), ["isError"] = !ok };
        }

        // ── Local MCP endpoint (Streamable HTTP, JSON responses only) ──────────────

        /// <summary>Serves MCP at http://localhost:{port}/mcp. Callers get the local-admin principal.</summary>
        public void StartMcp(int port, string? token)
        {
            _token = string.IsNullOrEmpty(token) ? null : token;
            _http = new HttpListener();
            _http.Prefixes.Add($"http://localhost:{port}/");
            _http.Start();
            _ = Task.Run(async () =>
            {
                while (_http.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _http.GetContextAsync(); } catch { break; }
                    _ = HandleAsync(ctx);
                }
            });
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                // Browsers send Origin: refuse web pages (DNS rebinding / drive-by calls).
                var origin = req.Headers["Origin"];
                if (origin != null && !Regex.IsMatch(origin, @"^https?://(localhost|127\.0\.0\.1)(:\d+)?$")) { res.StatusCode = 403; return; }
                if (_token != null && !SameText(req.Headers["Authorization"], "Bearer " + _token)) { res.StatusCode = 401; return; }
                if (req.Url?.AbsolutePath.TrimEnd('/') != "/mcp") { res.StatusCode = 404; return; }
                if (req.HttpMethod != "POST") { res.StatusCode = 405; return; } // no server-initiated SSE stream

                using var doc = await JsonDocument.ParseAsync(req.InputStream);
                var msg = doc.RootElement;
                if (!msg.TryGetProperty("id", out var id)) { res.StatusCode = 202; return; } // notification

                var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
                try
                {
                    var p = msg.TryGetProperty("params", out var pp) ? pp : EmptyArgs;
                    reply["result"] = await DispatchAsync(msg.GetProperty("method").GetString(), p);
                }
                catch (Exception ex)
                {
                    reply["error"] = new JsonObject { ["code"] = ex is NotSupportedException ? -32601 : -32602, ["message"] = ex.Message };
                }
                var body = Encoding.UTF8.GetBytes(reply.ToJsonString(Json));
                res.ContentType = "application/json";
                await res.OutputStream.WriteAsync(body);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MCP request failed: {ex.Message}");
                try { res.StatusCode = 400; } catch { }
            }
            finally { res.Close(); }
        }

        private async Task<JsonNode?> DispatchAsync(string? method, JsonElement p)
        {
            const string principal = "local-admin";
            switch (method)
            {
                case "initialize":
                    var asked = p.TryGetProperty("protocolVersion", out var v) ? v.GetString() : null;
                    return new JsonObject
                    {
                        ["protocolVersion"] = McpVersions.Contains(asked) ? asked : McpVersions[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "foyer", ["version"] = typeof(AgentHost).Assembly.GetName().Version?.ToString(3) },
                    };
                case "ping":
                    return new JsonObject();
                case "tools/list":
                    return new JsonObject { ["tools"] = ToolsFor(principal) };
                case "tools/call":
                    var name = p.GetProperty("name").GetString() ?? "";
                    var (ok, result) = await CallAsync(principal, name, p.TryGetProperty("arguments", out var a) ? a : EmptyArgs);
                    return McpResult(ok, result);
                default:
                    throw new NotSupportedException($"method not found: {method}");
            }
        }

        public void Dispose()
        {
            try { _http?.Close(); } catch { }
        }

        // ── helpers ────────────────────────────────────────────────────────────

        /// <summary>Pattern is a tool name with * wildcards, or "risk:low|medium|high".</summary>
        private static bool Matches(string pattern, AgentTool tool) =>
            pattern.StartsWith("risk:") ? pattern[5..] == tool.Risk : Glob(pattern, tool.Name);

        /// <summary>Whole-string match where * is any run of characters.</summary>
        public static bool Glob(string pattern, string text) =>
            Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.Singleline);

        private static string[] Strings(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var arr) ? Strings(arr) : Array.Empty<string>();

        private static string[] Strings(JsonElement arr) =>
            arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().Select(e => e.GetString() ?? "").ToArray() : Array.Empty<string>();

        private static bool SameText(string? a, string b) =>
            a != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}
