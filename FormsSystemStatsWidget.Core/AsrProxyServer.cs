using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FormsSystemStatsWidget.Core
{
    /// <summary>
    /// A lightweight OpenAI-compatible reverse proxy with ASR audio forwarding.
    /// Listens on a configurable port (default 9000), accepts POST /v1/chat/completions,
    /// transcribes any audio payloads via the ASR server, and forwards the modified
    /// request to the llama-server (default port 8080) with a 1:1 response pass-through.
    /// No Ollama API translation - pure OpenAI-to-OpenAI gateway.
    /// </summary>
    public sealed class AsrProxyServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly HttpClient _httpClient;
        private readonly CancellationTokenSource _cts;
        private readonly Task _runTask;
        private string _listenPrefix;
        private readonly int _listenPort;
        private readonly string? _targetApiKey;
        private bool _disposed;

        /// <summary>Set when the background listen loop could not bind its prefix.</summary>
        public string? StartError { get; private set; }

        /// <summary>True once the listener has successfully bound and is accepting requests.</summary>
        public bool IsListening => _listener.IsListening && !_disposed;

        public AsrProxyServer(int listenPort, string targetBaseUrl = "http://127.0.0.1:9931", string? targetApiKey = null)
        {
            _listener = new HttpListener();
            // Listen on all interfaces so the proxy is reachable from the LAN /
            // phone (the ASR server itself already binds 0.0.0.0 via --host).
            _listenPort = listenPort;
            _listenPrefix = $"http://+:{listenPort}/";
            _listener.Prefixes.Add(_listenPrefix);
            _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            TargetBaseUrl = targetBaseUrl;
            _targetApiKey = string.IsNullOrWhiteSpace(targetApiKey) ? null : targetApiKey.Trim();
            _cts = new CancellationTokenSource();
            _runTask = Task.Run(() => RunAsync(_cts.Token));
        }

        public string TargetBaseUrl { get; }
        public bool IsRunning => _listener.IsListening && !_disposed;

        public void Stop()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            // Try binding on all interfaces first (reachable from the LAN/phone);
            // HttpListener needs a URL ACL or admin rights for the '+' prefix, so
            // fall back to localhost-only when that fails. The fallback keeps the
            // proxy usable on the local machine even without elevated rights.
            try
            {
                _listener.Start();
                Logger.Log($"[AsrProxy] Listening on {_listenPrefix} -> forwarding chat completions to {TargetBaseUrl}{(_targetApiKey != null ? " (configured API key)" : string.Empty)}");
            }
            catch (HttpListenerException) when (_listenPrefix.StartsWith("http://+:", StringComparison.OrdinalIgnoreCase))
            {
                _listener.Prefixes.Clear();
                _listenPrefix = $"http://localhost:{_listenPort}/";
                _listener.Prefixes.Add(_listenPrefix);
                _listener.Start();
                Logger.Log($"[AsrProxy] '+' prefix not available (no URL ACL/admin rights) - listening on {_listenPrefix} only.");
            }
            catch (Exception ex)
            {
                StartError = ex.Message;
                Logger.LogError($"[AsrProxy] Listen loop failed on {_listenPrefix}: {ex.Message}");
                return;
            }

            try
            {
                while (!ct.IsCancellationRequested && _listener.IsListening)
                {
                    HttpListenerContext? ctx = null;
                    try
                    {
                        Task<HttpListenerContext> receiveTask = _listener.GetContextAsync();
                        ct.Register(() => _listener.Stop());
                        ctx = await receiveTask;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }

                    _ = Task.Run(() => HandleRequestAsync(ctx, ct), ct);
                }
            }
            catch (Exception ex)
            {
                StartError = ex.Message;
                Logger.LogError($"[AsrProxy] Listen loop failed on {_listenPrefix}: {ex.Message}");
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "";
                string method = ctx.Request.HttpMethod;

                // Detailed request tracing: every proxied call is logged with its
                // method/path/content-length so the debug log shows the full call
                // graph (client -> proxy -> ASR -> target server).
                Logger.LogCallWithArgs("[AsrProxy] Request received",
                    ("method", method),
                    ("path", path),
                    ("contentLength", ctx.Request.ContentLength64),
                    ("remote", ctx.Request.RemoteEndPoint?.ToString()));

                if (method == "OPTIONS")
                {
                    await HandleOptionsAsync(ctx);
                    return;
                }

                if (method == "POST" && path == "/v1/chat/completions")
                {
                    await HandleChatCompletionsAsync(ctx, ct);
                    return;
                }

                if (method == "GET" && path == "/health")
                {
                    await HandleHealthAsync(ctx);
                    return;
                }

                // Unknown endpoint - 404
                Logger.LogWarning($"[AsrProxy] Unknown endpoint {method} {path} - answering 404.");
                await WriteJsonAsync(ctx, HttpStatusCode.NotFound, new { error = "Not found" });
            }
            catch (Exception ex)
            {
                Logger.LogException(ex, "[AsrProxy] Request error");
                await WriteJsonAsync(ctx, HttpStatusCode.InternalServerError, new { error = ex.Message });
            }
        }

        private async Task HandleOptionsAsync(HttpListenerContext ctx)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
            ctx.Response.Headers.Add("Access-Control-Allow-Methods", "POST, GET, OPTIONS");
            ctx.Response.Headers.Add("Access-Control-Allow-Headers", "Content-Type, Authorization");
            ctx.Response.Close();
        }

        private async Task HandleHealthAsync(HttpListenerContext ctx)
        {
            await WriteJsonAsync(ctx, HttpStatusCode.OK, new { status = "ok" });
        }

        private async Task HandleChatCompletionsAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            string body = await ReadBodyAsync(ctx.Request);
            JsonNode? json = JsonNode.Parse(body);

            Logger.LogCallWithArgs("[AsrProxy] Chat completion parsed",
                ("bodyBytes", body.Length),
                ("model", json?["model"]?.ToString()),
                ("stream", json?["stream"]?.ToString() ?? "false"),
                ("messageCount", json?["messages"] is JsonArray incomingMessages ? incomingMessages.Count : 0));

            if (json?["messages"] is not JsonArray messages)
            {
                Logger.LogWarning("[AsrProxy] Request has no 'messages' array - answering 400.");
                await WriteJsonAsync(ctx, HttpStatusCode.BadRequest, new { error = "Missing 'messages' array" });
                return;
            }

            // ASR forwarding: transcribe audio payloads in place.
            AsrReplaceResult asrResult = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages, ct);
            if (!asrResult.Success)
            {
                Logger.LogError($"[AsrProxy] ASR replacement failed: {asrResult.Error}");
                await WriteJsonAsync(ctx, HttpStatusCode.BadGateway, new { error = asrResult.Error });
                return;
            }

            Logger.LogCallWithArgs("[AsrProxy] ASR replacement done",
                ("audioPayloads", asrResult.AudioPayloadCount),
                ("transcribed", asrResult.TranscribedCount));

            // Forward the modified request to the llama-server.
            JsonObject forward = (JsonObject)json.DeepClone();
            forward["messages"] = messages;

            string jsonForward = forward.ToJsonString();
            using var content = new StringContent(jsonForward, Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{TargetBaseUrl}/v1/chat/completions")
            {
                Content = content
            };

            // Authorization: pass the client's header through when it sent one;
            // otherwise use the configured target API key (so the proxy can bridge
            // to a protected OpenAI-compatible endpoint).
            string? auth = ctx.Request.Headers["Authorization"];
            if (!string.IsNullOrWhiteSpace(auth))
            {
                request.Headers.TryAddWithoutValidation("Authorization", auth);
                Logger.Log("[AsrProxy] Forwarding with the client's Authorization header.");
            }
            else if (_targetApiKey != null)
            {
                string bearer = _targetApiKey.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? _targetApiKey
                    : "Bearer " + _targetApiKey;
                request.Headers.TryAddWithoutValidation("Authorization", bearer);
                Logger.Log("[AsrProxy] Forwarding with the configured target API key (client sent none).");
            }
            else
            {
                Logger.Log("[AsrProxy] Forwarding without Authorization (client sent none, none configured).");
            }

            Logger.LogCallWithArgs("[AsrProxy] Forwarding to target", ("url", $"{TargetBaseUrl}/v1/chat/completions"));
            using HttpResponseMessage response = await _httpClient.SendAsync(request, ct);

            // 1:1 response pass-through.
            byte[] responseBody = await response.Content.ReadAsByteArrayAsync(ct);
            Logger.LogCallWithArgs("[AsrProxy] Target answered",
                ("status", (int)response.StatusCode),
                ("responseBytes", responseBody.Length));

            ctx.Response.StatusCode = (int)response.StatusCode;
            ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            foreach (var header in response.Content.Headers)
            {
                ctx.Response.Headers[header.Key] = string.Join(", ", header.Value);
            }

            await ctx.Response.OutputStream.WriteAsync(responseBody, ct);
            ctx.Response.Close();
        }

        private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
        {
            using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
            return await reader.ReadToEndAsync();
        }

        private static async Task WriteJsonAsync(HttpListenerContext ctx, HttpStatusCode status, object obj)
        {
            ctx.Response.StatusCode = (int)status;
            ctx.Response.ContentType = "application/json";
            string json = JsonSerializer.Serialize(obj);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            ctx.Response.Close();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();
            _cts.Dispose();
            _listener.Close();
            _httpClient.Dispose();
        }
    }
}