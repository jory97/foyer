using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Utils;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace FoyerApp
{
    /// <summary>
    /// Optional built-in visitor agent (Docs/agent-design.md §11, phase 4), run against local models:
    ///   microphone → speech-to-text (OpenAI-compatible /audio/transcriptions, e.g. whisper.cpp, faster-whisper)
    ///   → LLM with tools (OpenAI-compatible /chat/completions, e.g. Ollama, llama.cpp, LM Studio)
    ///   → Windows speech synthesis.
    /// Tools run as the "visitor" principal, so the visitor policy bounds what the model can do.
    /// </summary>
    public sealed class Assistant
    {
        private readonly AgentHost _agent;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
        private readonly SemaphoreSlim _busy = new(1, 1);
        private readonly List<JsonObject> _history = new();
        private DateTime _lastTurn = DateTime.MinValue;

        private readonly string _llmUrl, _model, _apiKey, _sttUrl, _sttModel, _language, _voice, _systemPrompt, _greeting;
        private readonly bool _speak, _toTraditional;
        private readonly JsonNode? _keepAlive;
        private readonly int _maxToolRounds, _idleSeconds;
        // Microphone tuning: rooms and mics differ, so these stay in config.
        private readonly double _speechLevel;
        private readonly int _silenceMs, _waitForSpeechMs, _maxRecordMs;

        /// <summary>state: listening | thinking | speaking | idle, plus details (heard, reply, error).</summary>
        public event Action<string, JsonObject>? StateChanged;

        public Assistant(AgentHost agent, JsonElement c)
        {
            _agent = agent;
            string S(string k, string d) => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : d;
            int I(string k, int d) => c.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : d;
            _llmUrl = S("LlmUrl", "http://localhost:11434/v1").TrimEnd('/');
            _model = S("Model", "");
            _apiKey = S("ApiKey", "");
            _sttUrl = S("SttUrl", "").TrimEnd('/');
            _sttModel = S("SttModel", "whisper-1");
            _language = S("Language", "zh");
            _voice = S("Voice", "zh-TW");
            _systemPrompt = S("SystemPrompt", "你是這台展示機的接待助理。一律使用台灣繁體中文，不要使用簡體字。回答簡短口語，一到兩句，不要使用 Markdown 或表情符號（回答會被唸出來）。不知道的事就說不知道，不要編造地點或資訊。需要操作畫面時使用提供的工具。");
            // Small local models leak simplified characters into Traditional Chinese replies; map them back.
            _toTraditional = !c.TryGetProperty("ToTraditional", out var tt) || tt.ValueKind != JsonValueKind.False;
            // Ollama: how long the model stays loaded (-1 = forever) so visitors never wait for a cold load.
            _keepAlive = c.TryGetProperty("KeepAlive", out var ka) ? JsonNode.Parse(ka.GetRawText()) : null;
            _speak = !c.TryGetProperty("Speak", out var sp) || sp.ValueKind != JsonValueKind.False;
            _greeting = S("Greeting", "");
            WakeOnPresence = c.TryGetProperty("WakeOnPresence", out var wp) && wp.ValueKind == JsonValueKind.True;
            _maxToolRounds = I("MaxToolRounds", 5);
            _idleSeconds = I("IdleSeconds", 60);
            _speechLevel = c.TryGetProperty("SpeechLevel", out var lv) && lv.TryGetDouble(out var d) ? d : 0.02;
            _silenceMs = I("SilenceMs", 800);
            _waitForSpeechMs = I("WaitForSpeechMs", 5000);
            _maxRecordMs = I("MaxRecordMs", 15000);
        }

        /// <summary>Load the model now (first load from disk can take minutes) instead of on the first visitor.</summary>
        public async Task WarmUpAsync()
        {
            try
            {
                // Not holding _busy: a visitor arriving meanwhile just queues behind this at the model server.
                await ChatAsync(new[] { new JsonObject { ["role"] = "user", ["content"] = "你好" } }, withTools: false);
                Console.WriteLine("   🗣️ 本機模型已載入");
            }
            catch (Exception ex) { Console.WriteLine($"   ⚠️ 本機模型預熱失敗：{ex.Message}"); }
        }

        /// <summary>One text turn. Returns the reply, or throws when busy or the model fails.</summary>
        public async Task<string> AskAsync(string text)
        {
            if (!await _busy.WaitAsync(0)) throw new InvalidOperationException("assistant is busy");
            try { return await TurnAsync(text); }
            catch (Exception ex) { Notify("idle", new JsonObject { ["error"] = ex.Message }); throw; }
            finally { _busy.Release(); }
        }

        /// <summary>Records one utterance, transcribes it and answers. heard is null when nobody spoke.</summary>
        /// <summary>Start a conversation when a visitor walks up (Agent.Presence): greet, then listen once.</summary>
        public bool WakeOnPresence { get; }

        public async Task WakeAsync()
        {
            if (!await _busy.WaitAsync(0)) return;
            try
            {
                _history.Clear();
                if (_greeting.Length > 0)
                {
                    _history.Add(new JsonObject { ["role"] = "assistant", ["content"] = _greeting });
                    _lastTurn = DateTime.Now;
                    Notify("speaking", new JsonObject { ["reply"] = _greeting });
                    if (_speak) await SpeakAsync(_greeting);
                    Notify("idle", new JsonObject { ["reply"] = _greeting });
                }
            }
            catch (Exception ex) { Notify("idle", new JsonObject { ["error"] = ex.Message }); }
            finally { _busy.Release(); }
            if (_sttUrl.Length > 0)
                try { await ListenAsync(); } catch { /* already reported through StateChanged */ }
        }

        /// <summary>The visitor left: drop the conversation.</summary>
        public void Forget()
        {
            if (_busy.Wait(0)) try { _history.Clear(); } finally { _busy.Release(); }
        }

        public async Task<(string? Heard, string? Reply)> ListenAsync()
        {
            if (string.IsNullOrEmpty(_sttUrl)) throw new InvalidOperationException("Assistant.SttUrl is not set");
            if (!await _busy.WaitAsync(0)) throw new InvalidOperationException("assistant is busy");
            try
            {
                Notify("listening", new JsonObject());
                var wav = await RecordAsync();
                string? heard = wav == null ? null : (await TranscribeAsync(wav)).Trim();
                if (string.IsNullOrEmpty(heard)) { Notify("idle", new JsonObject { ["heard"] = null }); return (null, null); }
                return (heard, await TurnAsync(heard));
            }
            catch (Exception ex) { Notify("idle", new JsonObject { ["error"] = ex.Message }); throw; }
            finally { _busy.Release(); }
        }

        private async Task<string> TurnAsync(string text)
        {
            if ((DateTime.Now - _lastTurn).TotalSeconds > _idleSeconds) _history.Clear();
            _lastTurn = DateTime.Now;
            _history.Add(new JsonObject { ["role"] = "user", ["content"] = text });
            Notify("thinking", new JsonObject { ["heard"] = text });

            string reply = "抱歉，這個問題需要的步驟太多，請換個方式再問一次。";
            for (int round = 0; round <= _maxToolRounds; round++)
            {
                var message = await ChatAsync(_history);
                _history.Add(message);
                if (message["tool_calls"] is not JsonArray calls || calls.Count == 0)
                {
                    reply = Traditional(message["content"]?.GetValue<string>() ?? "");
                    break;
                }
                foreach (var call in calls)
                {
                    string name = call?["function"]?["name"]?.GetValue<string>() ?? "";
                    var rawArgs = call?["function"]?["arguments"];
                    string argsText = Traditional(rawArgs is JsonValue v && v.TryGetValue<string>(out var s) ? s : rawArgs?.ToJsonString() ?? "{}");
                    string content;
                    try
                    {
                        using var args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsText) ? "{}" : argsText);
                        var (ok, result) = await _agent.CallAsync("visitor", name, args.RootElement);
                        content = ok
                            ? (result is PngImage ? "(image)" : result as string ?? JsonSerializer.Serialize(result, AgentHost.Json))
                            : "error: " + result;
                    }
                    catch (JsonException) { content = "error: arguments are not valid JSON"; }
                    _history.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = call?["id"]?.GetValue<string>() ?? "", ["content"] = content });
                }
            }
            _lastTurn = DateTime.Now;

            if (_speak && reply.Length > 0)
            {
                Notify("speaking", new JsonObject { ["heard"] = text, ["reply"] = reply });
                await SpeakAsync(reply);
            }
            Notify("idle", new JsonObject { ["heard"] = text, ["reply"] = reply });
            return reply;
        }

        private async Task<JsonObject> ChatAsync(IEnumerable<JsonObject> history, bool withTools = true)
        {
            var tools = new JsonArray(_agent.ToolsFor("visitor").Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t!["name"]!.DeepClone(), ["description"] = t["description"]!.DeepClone(), ["parameters"] = t["inputSchema"]!.DeepClone() },
            }).ToArray());
            var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = _systemPrompt });
            foreach (var m in history) messages.Add(m.DeepClone());
            var body = new JsonObject { ["model"] = _model, ["messages"] = messages, ["stream"] = false };
            if (withTools && tools.Count > 0) body["tools"] = tools;
            if (_keepAlive != null) body["keep_alive"] = _keepAlive.DeepClone();

            using var req = new HttpRequestMessage(HttpMethod.Post, _llmUrl + "/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(AgentHost.Json), Encoding.UTF8, "application/json"),
            };
            if (_apiKey.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            using var res = await _http.SendAsync(req);
            string json = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"LLM {(int)res.StatusCode}: {json}");
            var msg = JsonNode.Parse(json)?["choices"]?[0]?["message"]?.AsObject() ?? throw new InvalidOperationException("LLM reply has no message");
            var clean = new JsonObject { ["role"] = "assistant", ["content"] = msg["content"]?.DeepClone() };
            if (msg["tool_calls"] is JsonArray calls && calls.Count > 0) clean["tool_calls"] = calls.DeepClone();
            return clean;
        }

        private async Task<string> TranscribeAsync(byte[] wav)
        {
            using var form = new MultipartFormDataContent
            {
                { new ByteArrayContent(wav) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "speech.wav" },
                { new StringContent(_sttModel), "model" },
                { new StringContent(_language), "language" },
            };
            using var res = await _http.PostAsync(_sttUrl + "/audio/transcriptions", form);
            string json = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"speech-to-text {(int)res.StatusCode}: {json}");
            return JsonNode.Parse(json)?["text"]?.GetValue<string>() ?? "";
        }

        /// <summary>Default microphone, 16 kHz mono. Starts at the first loud frame, stops after a pause. Null if nobody spoke.</summary>
        private Task<byte[]?> RecordAsync()
        {
            var done = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var buffer = new MemoryStream();
            var mic = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 100 };
            var writer = new WaveFileWriter(new IgnoreDisposeStream(buffer), mic.WaveFormat);
            int elapsed = 0, quiet = 0;
            bool heardSpeech = false;

            mic.DataAvailable += (_, e) =>
            {
                double sum = 0;
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2) { double x = BitConverter.ToInt16(e.Buffer, i) / 32768.0; sum += x * x; }
                double rms = Math.Sqrt(sum / Math.Max(1, e.BytesRecorded / 2));
                elapsed += 100;
                if (rms >= _speechLevel) { heardSpeech = true; quiet = 0; } else quiet += 100;
                if (heardSpeech) writer.Write(e.Buffer, 0, e.BytesRecorded);
                if ((!heardSpeech && elapsed >= _waitForSpeechMs) || (heardSpeech && quiet >= _silenceMs) || elapsed >= _maxRecordMs)
                    mic.StopRecording();
            };
            mic.RecordingStopped += (_, e) =>
            {
                writer.Dispose();
                mic.Dispose();
                if (e.Exception != null) done.TrySetException(e.Exception);
                else done.TrySetResult(heardSpeech ? buffer.ToArray() : null);
            };
            mic.StartRecording();
            return done.Task;
        }

        private async Task SpeakAsync(string text)
        {
            using var synth = new SpeechSynthesizer();
            var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.DisplayName.Contains(_voice, StringComparison.OrdinalIgnoreCase))
                        ?? SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith(_voice, StringComparison.OrdinalIgnoreCase));
            if (voice != null) synth.Voice = voice;
            using var speech = await synth.SynthesizeTextToStreamAsync(text);
            using var reader = new WaveFileReader(speech.AsStreamForRead());
            using var output = new WaveOutEvent();
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, _) => finished.TrySetResult();
            output.Init(reader);
            output.Play();
            await finished.Task;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int LCMapStringEx(string locale, uint flags, string src, int srcLength, char[]? dest, int destLength, IntPtr a, IntPtr b, IntPtr c);

        /// <summary>Simplified → Traditional, character by character (Windows LCMAP_TRADITIONAL_CHINESE). Leaves ambiguous ones such as 么 / 里 / 后.</summary>
        private string Traditional(string text)
        {
            if (!_toTraditional || text.Length == 0) return text;
            const uint LCMAP_TRADITIONAL_CHINESE = 0x04000000;
            var dest = new char[text.Length * 2];
            int n = LCMapStringEx("zh-TW", LCMAP_TRADITIONAL_CHINESE, text, text.Length, dest, dest.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return n > 0 ? new string(dest, 0, n) : text;
        }

        private void Notify(string state, JsonObject details) => StateChanged?.Invoke(state, details);
    }
}
