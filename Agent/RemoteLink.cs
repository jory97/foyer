using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FoyerApp
{
    /// <summary>
    /// Outbound link from this kiosk to the management server (Docs/agent-design.md §8, phase 3).
    /// The kiosk dials out, so it opens no inbound port. Over one WebSocket, JSON-RPC both ways:
    ///   server → kiosk: tools/list, tools/call   (run as the "operator" principal, policy still enforced here)
    ///   kiosk → server: confirm (human approval), audit (notification)
    /// </summary>
    public sealed class RemoteLink : IDisposable
    {
        private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(90);

        private readonly AgentHost _agent;
        private readonly Uri _server;
        private readonly string _kioskId;
        private readonly string _token;
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
        private ClientWebSocket? _ws;
        private int _seq;

        public RemoteLink(AgentHost agent, string serverUrl, string kioskId, string token)
        {
            _agent = agent;
            _server = new Uri(serverUrl);
            _kioskId = kioskId;
            _token = token;
        }

        public void Start() => _ = Task.Run(RunAsync);

        public bool Connected => _ws?.State == WebSocketState.Open;

        private async Task RunAsync()
        {
            var delay = TimeSpan.FromSeconds(1);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + _token);
                    ws.Options.SetRequestHeader("X-Kiosk-Id", _kioskId);
                    await ws.ConnectAsync(_server, _stop.Token);
                    _ws = ws;
                    _agent.Confirmer = ConfirmAsync;
                    _agent.Audited += ForwardAudit;
                    delay = TimeSpan.FromSeconds(1);
                    Console.WriteLine($"   🛰️ 已連線管理伺服器 {_server}（{_kioskId}）");
                    await ReceiveLoopAsync(ws);
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    Console.WriteLine($"   ⚠️ 管理伺服器連線中斷: {ex.Message}，{delay.TotalSeconds:0} 秒後重試");
                }
                finally
                {
                    _agent.Confirmer = null;
                    _agent.Audited -= ForwardAudit;
                    _ws = null;
                    foreach (var p in _pending.Values) p.TrySetCanceled();
                    _pending.Clear();
                }
                try { await Task.Delay(delay, _stop.Token); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws)
        {
            var buffer = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer, _stop.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);

                var msg = JsonDocument.Parse(message.ToArray()).RootElement.Clone();
                bool hasId = msg.TryGetProperty("id", out var id);
                if (msg.TryGetProperty("method", out var method))
                {
                    if (hasId) _ = AnswerAsync(id.Clone(), method.GetString(), msg.TryGetProperty("params", out var p) ? p : default);
                }
                else if (hasId && _pending.TryRemove(id.ToString(), out var waiter))
                {
                    waiter.TrySetResult(msg);
                }
            }
        }

        /// <summary>Handles a request from the server; the caller is the "operator" principal.</summary>
        private async Task AnswerAsync(JsonElement id, string? method, JsonElement p)
        {
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
            try
            {
                reply["result"] = method switch
                {
                    "tools/list" => new JsonObject { ["tools"] = _agent.ToolsFor("operator") },
                    "tools/call" => await CallAsync(p),
                    _ => throw new NotSupportedException($"method not found: {method}"),
                };
            }
            catch (Exception ex)
            {
                reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
            }
            await SendAsync(reply);
        }

        private async Task<JsonNode> CallAsync(JsonElement p)
        {
            string name = p.GetProperty("name").GetString() ?? "";
            var args = p.TryGetProperty("arguments", out var a) ? a : JsonDocument.Parse("{}").RootElement;
            var (ok, result) = await _agent.CallAsync("operator", name, args);
            return AgentHost.McpResult(ok, result);
        }

        /// <summary>Asks the operator console to approve a call. No answer within the timeout counts as "no".</summary>
        private async Task<bool> ConfirmAsync(string principal, AgentTool tool, JsonElement args)
        {
            string id = $"k{Interlocked.Increment(ref _seq)}";
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = answer;
            try
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "confirm",
                    ["params"] = new JsonObject
                    {
                        ["principal"] = principal,
                        ["tool"] = tool.Name,
                        ["risk"] = tool.Risk,
                        ["description"] = tool.Description,
                        ["args"] = JsonNode.Parse(args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText()),
                    },
                });
                var r = await answer.Task.WaitAsync(ConfirmTimeout);
                return r.TryGetProperty("result", out var res) && res.TryGetProperty("approved", out var ok) && ok.ValueKind == JsonValueKind.True;
            }
            catch (Exception) { return false; } // timeout, disconnect: fail closed
            finally { _pending.TryRemove(id, out _); }
        }

        private void ForwardAudit(JsonObject entry) =>
            _ = SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "audit", ["params"] = entry.DeepClone() });

        private async Task SendAsync(JsonObject msg)
        {
            var ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString(AgentHost.Json));
            await _sendLock.WaitAsync();
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _stop.Token); }
            catch (Exception ex) { Console.WriteLine($"   ⚠️ 傳送到管理伺服器失敗: {ex.Message}"); }
            finally { _sendLock.Release(); }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _ws?.Abort(); } catch { }
        }
    }
}
