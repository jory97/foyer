using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FoyerApp
{
    /// <summary>
    /// External-program tools (Docs/agent-design.md §6.3). A local program (UE, Unity, a player...) connects to
    /// \\.\pipe\foyer-tools and speaks newline-delimited JSON-RPC 2.0:
    ///   program → Foyer  {"jsonrpc":"2.0","id":1,"method":"tools/register","params":{"app":"avatar","tools":[{name,description,risk,inputSchema}]}}
    ///   Foyer → program  {"jsonrpc":"2.0","id":"f1","method":"tools/call","params":{"name":"play_gesture","arguments":{...}}}
    ///   program → Foyer  {"jsonrpc":"2.0","id":"f1","result":...}  or  {"jsonrpc":"2.0","id":"f1","error":{"message":"..."}}
    /// Tools appear as app_&lt;app&gt;_&lt;name&gt; and go through the same policy and audit as every other tool.
    /// They disappear when the program disconnects. The pipe only accepts the user Foyer runs as.
    /// </summary>
    public sealed class AppToolPipe : IDisposable
    {
        public const string PipeName = "foyer-tools";
        private static readonly Regex AppName = new("^[a-z0-9]{1,24}$");
        private static readonly Regex ToolName = new("^[A-Za-z0-9_]{1,40}$");
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

        private readonly AgentHost _agent;
        private readonly ConcurrentDictionary<string, Connection> _apps = new();
        private readonly CancellationTokenSource _stop = new();

        public AppToolPipe(AgentHost agent) => _agent = agent;

        public IEnumerable<string> ConnectedApps => _apps.Keys;

        public void Start() => _ = Task.Run(AcceptLoopAsync);

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(_stop.Token); }
                catch { pipe.Dispose(); return; }
                _ = Task.Run(() => ServeAsync(pipe));
            }
        }

        private async Task ServeAsync(NamedPipeServerStream pipe)
        {
            var conn = new Connection(pipe);
            try
            {
                string? line;
                while ((line = await conn.Reader.ReadLineAsync()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonElement msg;
                    try { msg = JsonDocument.Parse(line).RootElement.Clone(); }
                    catch (JsonException) { continue; }

                    if (!msg.TryGetProperty("method", out var method))
                    {
                        if (msg.TryGetProperty("id", out var rid) && conn.Pending.TryRemove(rid.ToString(), out var waiter)) waiter.TrySetResult(msg);
                        continue;
                    }
                    if (method.GetString() == "tools/register" && msg.TryGetProperty("id", out var id))
                        await conn.SendAsync(Reply(id, Register(conn, msg.GetProperty("params"))));
                }
            }
            catch (IOException) { }
            finally
            {
                if (conn.App != null)
                {
                    _apps.TryRemove(new KeyValuePair<string, Connection>(conn.App, conn));
                    _agent.Unregister(n => n.StartsWith($"app_{conn.App}_", StringComparison.Ordinal));
                    Console.WriteLine($"   🔌 外部程式工具已離線：{conn.App}");
                }
                foreach (var p in conn.Pending.Values) p.TrySetException(new InvalidOperationException("program disconnected"));
                pipe.Dispose();
            }
        }

        /// <summary>Returns {result} or {error}. A connection registers one app name; re-registering replaces its tools.</summary>
        private JsonObject Register(Connection conn, JsonElement p)
        {
            string app = p.TryGetProperty("app", out var a) ? a.GetString() ?? "" : "";
            if (!AppName.IsMatch(app)) return Error("app must be 1-24 lowercase letters or digits");
            if (conn.App != null && conn.App != app) return Error("this connection already registered as " + conn.App);
            string prefix = $"app_{app}_";
            if (conn.App == null)
            {
                // e.g. app "sync" would own app_sync_window, a core tool
                if (_agent.Names.Any(n => n.StartsWith(prefix, StringComparison.Ordinal))) return Error($"app name '{app}' clashes with built-in tools");
                if (!_apps.TryAdd(app, conn)) return Error($"app '{app}' is already connected");
            }
            conn.App = app;

            var tools = new List<AgentTool>();
            foreach (var t in p.TryGetProperty("tools", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Empty<JsonElement>())
            {
                string shortName = t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!ToolName.IsMatch(shortName)) return Error($"bad tool name '{shortName}'");
                string risk = t.TryGetProperty("risk", out var r) ? r.GetString() ?? "low" : "low";
                if (risk is not ("low" or "medium" or "high")) return Error($"bad risk '{risk}'");
                var schema = t.TryGetProperty("inputSchema", out var s) && s.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(s.GetRawText())!.AsObject() : new JsonObject { ["type"] = "object" };
                string description = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                tools.Add(new AgentTool(prefix + shortName, description, risk, schema, args => conn.CallAsync(shortName, args)));
            }
            _agent.Unregister(n => n.StartsWith(prefix, StringComparison.Ordinal));
            foreach (var t in tools) _agent.Register(t);
            Console.WriteLine($"   🔌 外部程式工具：{app} 登記 {tools.Count} 個");
            return new JsonObject { ["result"] = new JsonObject { ["registered"] = new JsonArray(tools.Select(t => (JsonNode)t.Name).ToArray()) } };
        }

        private static JsonObject Error(string message) => new() { ["error"] = new JsonObject { ["code"] = -32602, ["message"] = message } };

        private static JsonObject Reply(JsonElement id, JsonObject body)
        {
            body["jsonrpc"] = "2.0";
            body["id"] = JsonNode.Parse(id.GetRawText());
            return body;
        }

        public void Dispose() => _stop.Cancel();

        private sealed class Connection
        {
            private readonly Stream _stream;
            private readonly SemaphoreSlim _sendLock = new(1, 1);
            private int _seq;

            public Connection(Stream stream)
            {
                _stream = stream;
                Reader = new StreamReader(stream, new UTF8Encoding(false));
            }

            public StreamReader Reader { get; }
            public string? App { get; set; }
            public ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> Pending { get; } = new();

            public async Task SendAsync(JsonObject msg)
            {
                var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString(AgentHost.Json) + "\n");
                await _sendLock.WaitAsync();
                try { await _stream.WriteAsync(bytes); await _stream.FlushAsync(); }
                finally { _sendLock.Release(); }
            }

            public async Task<object?> CallAsync(string name, JsonElement args)
            {
                string id = $"f{Interlocked.Increment(ref _seq)}";
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                Pending[id] = tcs;
                try
                {
                    await SendAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["method"] = "tools/call",
                        ["params"] = new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText()) },
                    });
                    var reply = await tcs.Task.WaitAsync(CallTimeout);
                    if (reply.TryGetProperty("error", out var err))
                        throw new InvalidOperationException(err.TryGetProperty("message", out var m) ? m.GetString() : err.GetRawText());
                    return reply.TryGetProperty("result", out var result) ? result.Clone() : null;
                }
                finally { Pending.TryRemove(id, out _); }
            }
        }
    }
}
