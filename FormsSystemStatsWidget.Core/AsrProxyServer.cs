using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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
    /// request to the llama-server with a 1:1 response pass-through.
    /// No Ollama API translation - pure OpenAI-to-OpenAI gateway.
    ///
    /// Implemented on a raw TcpListener instead of HttpListener: HttpListener runs on
    /// HTTP.sys, whose TLS certificates must be bound machine-wide via
    /// "netsh http add sslcert" (admin rights), and whose "+" prefixes need URL ACLs.
    /// A raw socket needs neither, so the proxy can serve HTTPS straight from the same
    /// PEM cert/key files the ASR llama-server uses (--ssl-cert-file/--ssl-key-file).
    /// </summary>
    public sealed class AsrProxyServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly HttpClient _httpClient;
        private readonly CancellationTokenSource _cts;
        private Task? _runTask;
        private readonly int _listenPort;
        private readonly string? _targetApiKey;
        private readonly X509Certificate2? _certificate;
        private volatile bool _disposed;
        private volatile bool _listening;

        /// <summary>
        /// Optional directory with the llama.cpp web UI static files
        /// (index.html, bundle.js, bundle.css, loading.html). When set, the proxy
        /// serves them so the browser can open the UI at the proxy base URL and
        /// talk to the main llama-server through this proxy.
        /// </summary>
        private readonly string? _webUiDir;

        /// <summary>Set when the background listen loop could not bind its port.</summary>
        public string? StartError { get; private set; }

        /// <summary>True once the listener has successfully bound and is accepting requests.</summary>
        public bool IsListening => _listening && !_disposed;

        public AsrProxyServer(int listenPort, string targetBaseUrl = "http://127.0.0.1:9931", string? targetApiKey = null)
        {
            _listenPort = listenPort;
            _listener = new TcpListener(IPAddress.Any, listenPort);
            _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            TargetBaseUrl = targetBaseUrl;
            _targetApiKey = string.IsNullOrWhiteSpace(targetApiKey) ? null : targetApiKey.Trim();
            _cts = new CancellationTokenSource();
            // Default web UI directory: the llama.cpp build output inside this repo
            // (tools/ui/dist). Falls back to null when the build does not exist.
            _webUiDir = FindDefaultWebUiDir();
        }

        /// <summary>
        /// Locates the llama.cpp web UI build output (index.html + bundle.js).
        /// Search order:
        /// 1. %LocalAppData%\FormsSystemStatsWidget\llama-ui (user-deployed, always writable)
        /// 2. Repository layout (llama.cpp/build/tools/ui/dist), walking up from the executable
        /// Returns null when no UI build is available anywhere.
        /// </summary>
        private static string? FindDefaultWebUiDir()
        {
            string?[] candidates =
            [
                // User-deployed UI copy in AppData (writable without admin rights).
                System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FormsSystemStatsWidget", "llama-ui"),
                // Repository checkout: <repo>/llama.cpp/build/tools/ui/dist
                System.IO.Path.Combine(AppContext.BaseDirectory, "llama.cpp", "build", "tools", "ui", "dist"),
                // Walk up from the executable towards the repo root looking for it.
                SearchUpwardsForWebUi(AppContext.BaseDirectory),
            ];

            foreach (string? candidate in candidates)
            {
                if (candidate is not null && File.Exists(System.IO.Path.Combine(candidate, "index.html")))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static string? SearchUpwardsForWebUi(string startDirectory)
        {
            DirectoryInfo? dir = new(startDirectory);
            while (dir != null)
            {
                string candidate = System.IO.Path.Combine(dir.FullName, "llama.cpp", "build", "tools", "ui", "dist");
                if (File.Exists(System.IO.Path.Combine(candidate, "index.html")))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }

            return null;
        }

        /// <summary>
        /// Starts the proxy with HTTPS enabled when a PEM certificate/key pair is
        /// available (same cert files the ASR llama-server uses). The port then
        /// speaks TLS; clients connect with https://.
        /// </summary>
        public AsrProxyServer(int listenPort, string targetBaseUrl, string? targetApiKey, string certPemPath, string keyPemPath)
            : this(listenPort, targetBaseUrl, targetApiKey)
        {
            try
            {
                string certPem = File.ReadAllText(certPemPath);
                string keyPem = File.ReadAllText(keyPemPath);
                X509Certificate2 loaded = X509Certificate2.CreateFromPem(certPem, keyPem);

                // Round-trip through PKCS#12: CreateFromPem hands back an ephemeral
                // key that SslStream cannot always use for server authentication on
                // Windows; the PFX round-trip materializes a usable key handle.
                _certificate = new X509Certificate2(loaded.Export(X509ContentType.Pfx, string.Empty));
                loaded.Dispose();
                Logger.Log($"[AsrProxy] HTTPS enabled with certificate '{_certificate.Subject}'.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[AsrProxy] Could not load SSL certificate ({certPemPath}, {keyPemPath}): {ex.Message} - continuing with plain HTTP.");
            }
        }

        /// <summary>Binds the listen port and starts accepting connections. Must be called once after construction.</summary>
        public void Start()
        {
            _runTask = Task.Run(() => RunAsync(_cts.Token));
        }

        public string TargetBaseUrl { get; }

        /// <summary>The scheme clients must use for this proxy ("https" when a certificate is configured).</summary>
        public string ListenScheme => _certificate is null ? "http" : "https";

        public void Stop()
        {
            _listening = false;
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                _listener.Start();
                _listening = true;
                Logger.Log($"[AsrProxy] Listening on {(_certificate is null ? "http" : "https")}://+:{_listenPort} -> forwarding chat completions to {TargetBaseUrl}{(_targetApiKey != null ? " (configured API key)" : string.Empty)}");
            }
            catch (Exception ex)
            {
                StartError = ex.Message;
                Logger.LogError($"[AsrProxy] Could not bind port {_listenPort}: {ex.Message}");
                return;
            }

            while (!ct.IsCancellationRequested && !_disposed)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Listener stopped while accepting - shut down.
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleConnectionAsync(client, ct), ct);
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
        {
            try
            {
                using (client)
                {
                    Stream stream = client.GetStream();

                    if (_certificate is not null)
                    {
                        // NOTE: the SslStream must stay alive for the whole request
                        // handling, so it is disposed here (not via 'using var' in an
                        // inner block that would end before HandleHttpAsync runs).
                        using var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(_certificate, clientCertificateRequired: false,
                            enabledSslProtocols: SslProtocols.Tls12 | SslProtocols.Tls13, checkCertificateRevocation: false);
                        await HandleHttpAsync(ssl, ct);
                    }
                    else
                    {
                        await HandleHttpAsync(stream, ct);
                    }
                }
            }
            catch (AuthenticationException ex)
            {
                Logger.LogWarning($"[AsrProxy] TLS handshake failed: {ex.Message}");
            }
            catch (IOException)
            {
                // Client hung up mid-request - nothing to do.
            }
            catch (OperationCanceledException)
            {
                // Shutdown.
            }
            catch (Exception ex)
            {
                Logger.LogException(ex, "[AsrProxy] Connection error");
            }
        }

        private async Task HandleHttpAsync(Stream stream, CancellationToken ct)
        {
            // Request line + headers, terminated by the blank CRLF line.
            List<string> headerLines = [];
            byte[]? body = null;

            while (true)
            {
                string line = await ReadLineAsync(stream, ct);
                if (line is null)
                {
                    return; // Client closed before finishing the headers.
                }

                if (line.Length == 0)
                {
                    break; // End of headers.
                }

                headerLines.Add(line);
            }

            if (headerLines.Count == 0)
            {
                return;
            }

            // A TLS ClientHello aimed at this plain-HTTP port shows up as binary
            // garbage starting with the TLS handshake record byte (0x16). That
            // happens when a client uses https:// against a port that was started
            // without an SSL certificate (e.g. wrong/missing Proxy SSL Cert/Key
            // paths) - log an actionable hint instead of a generic 400.
            if (headerLines[0].Length > 0 && headerLines[0][0] == '\u0016')
            {
                Logger.LogWarning("[AsrProxy] Client sent a TLS handshake (https://) to a plain-HTTP port - this port serves HTTP only. Set 'Proxy SSL Cert (PEM)' and 'Proxy SSL Key (PEM)' to existing files to serve HTTPS here, or use http:// on the client.");
                await WriteResponseAsync(stream, HttpStatusCode.BadRequest, "application/json", JsonSerializer.Serialize(new { error = "HTTPS is not configured on this port" }));
                return;
            }

            string[] requestParts = headerLines[0].Split(' ', 3);
            if (requestParts.Length < 2)
            {
                await WriteResponseAsync(stream, HttpStatusCode.BadRequest, "application/json", JsonSerializer.Serialize(new { error = "Malformed request line" }));
                return;
            }

            string method = requestParts[0];
            string path = requestParts[1];
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < headerLines.Count; i++)
            {
                int colon = headerLines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[headerLines[i][..colon].Trim()] = headerLines[i][(colon + 1)..].Trim();
                }
            }

            // Detailed request tracing: every proxied call is logged with its
            // method/path/content-length so the debug log shows the full call
            // graph (client -> proxy -> ASR -> target server).
            headers.TryGetValue("Content-Length", out string? contentLengthHeader);
            bool chunkedRequest = headers.TryGetValue("Transfer-Encoding", out string? transferEncoding)
                && transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase);
            Logger.LogCallWithArgs("[AsrProxy] Request received",
                ("method", method),
                ("path", path),
                ("contentLength", chunkedRequest ? "chunked" : contentLengthHeader ?? "0"),
                ("remote", "tcp"));

            if (chunkedRequest)
            {
                body = await ReadChunkedBodyAsync(stream, ct);
            }
            else if (int.TryParse(contentLengthHeader, out int length) && length > 0)
            {
                body = new byte[length];
                await stream.ReadExactlyAsync(body, ct);
            }

            string bodyText = body is null ? string.Empty : Encoding.UTF8.GetString(body);

            if (method == "OPTIONS")
            {
                await HandleOptionsAsync(stream);
                return;
            }

            if (method == "POST" && path == "/v1/chat/completions")
            {
                await HandleChatCompletionsAsync(stream, bodyText, headers, ct);
                return;
            }

            if (method == "GET" && path == "/health")
            {
                await HandleHealthAsync(stream);
                return;
            }

            // llama.cpp web UI: serve the static files (index.html, bundle.js,
            // bundle.css, loading.html) from the repo build output so the browser
            // can open the UI at the proxy base URL.
            if (method == "GET" && TryServeWebUiFileBytes(path, out byte[]? webUiBytes, out string webUiContentType))
            {
                await WriteResponseAsync(stream, HttpStatusCode.OK, webUiContentType, webUiBytes!);
                return;
            }

            // Friendly root page so a browser opening the base URL shows the
            // service info instead of a bare 404 JSON.
            if (method == "GET" && (path == "/" || path == string.Empty))
            {
                await WriteResponseAsync(stream, HttpStatusCode.OK, "text/html; charset=utf-8", """
                    <!DOCTYPE html>
                    <html><head><title>FSSWidget OpenAI Proxy</title></head>
                    <body style="font-family: sans-serif; margin: 2rem;">
                    <h1>FSSWidget OpenAI Proxy</h1>
                    <p>This proxy forwards OpenAI chat completions and transcribes audio payloads.</p>
                    <ul>
                      <li><code>GET /health</code> - health check</li>
                      <li><code>POST /v1/chat/completions</code> - chat completions (audio input is transcribed via the ASR server)</li>
                    </ul>
                    </body></html>
                    """);
                return;
            }

            // Everything else (llama.cpp UI endpoints like /props, /v1/models,
            // /tools, /metrics, /models, ... plus any future API) is forwarded
            // 1:1 to the target llama-server so the served web UI works
            // completely through the proxy.
            await HandleGenericForwardAsync(stream, method, path, body, headers, ct);
        }

        /// <summary>
        /// Forwards an arbitrary request (method + path + body) 1:1 to the target
        /// llama-server and passes the response through unchanged. Used for all
        /// endpoints the proxy does not handle itself - mainly the llama.cpp web
        /// UI API (/props, /v1/models, /tools, ...) so the UI works through the
        /// proxy without any special-casing.
        /// </summary>
        private async Task HandleGenericForwardAsync(Stream stream, string method, string path, byte[]? body, Dictionary<string, string> headers, CancellationToken ct)
        {
            Logger.LogCallWithArgs("[AsrProxy] Generic forward to target", ("method", method), ("path", path));

            using var request = new HttpRequestMessage(new HttpMethod(method), $"{TargetBaseUrl}{path}");

            if (body is not null && body.Length > 0)
            {
                string contentType = headers.GetValueOrDefault("Content-Type") ?? "application/json";
                request.Content = new ByteArrayContent(body);
                _ = request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }

            // Authorization: pass the client's header through when it sent one;
            // otherwise use the configured target API key.
            string? auth = headers.GetValueOrDefault("Authorization");
            if (!string.IsNullOrWhiteSpace(auth))
            {
                request.Headers.TryAddWithoutValidation("Authorization", auth);
            }
            else if (_targetApiKey != null)
            {
                string bearer = _targetApiKey.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? _targetApiKey
                    : "Bearer " + _targetApiKey;
                request.Headers.TryAddWithoutValidation("Authorization", bearer);
            }

            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                byte[] responseBody = await response.Content.ReadAsByteArrayAsync(ct);
                Logger.LogCallWithArgs("[AsrProxy] Target answered (generic)",
                    ("status", (int)response.StatusCode),
                    ("responseBytes", responseBody.Length));

                string responseContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
                await WriteResponseAsync(stream, response.StatusCode, responseContentType, responseBody);
            }
            catch (Exception ex)
            {
                Logger.LogError($"[AsrProxy] Generic forward to {TargetBaseUrl}{path} failed: {ex.Message}");
                await WriteResponseAsync(stream, HttpStatusCode.BadGateway, "application/json", JsonSerializer.Serialize(new { error = $"Target server unreachable: {ex.Message}" }));
            }
        }

        /// <summary>
        /// Maps a request path to a llama.cpp web UI file and returns its raw bytes
        /// plus MIME type. Byte-based so large/binary assets (bundle.js ~8 MB) are
        /// served without encoding assumptions. Path traversal is rejected.
        /// </summary>
        private bool TryServeWebUiFileBytes(string path, out byte[]? content, out string contentType)
        {
            content = null;
            contentType = "application/octet-stream";

            if (_webUiDir is null || !path.StartsWith('/'))
            {
                return false;
            }

            string relative = path.TrimStart('/');
            if (relative.Length == 0)
            {
                relative = "index.html";
            }

            string filePath = System.IO.Path.GetFullPath(System.IO.Path.Combine(_webUiDir, relative));
            if (!filePath.StartsWith(_webUiDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            {
                return false;
            }

            try
            {
                content = File.ReadAllBytes(filePath);
                contentType = GetWebUiContentType(System.IO.Path.GetExtension(filePath));
                Logger.Log($"[AsrProxy] Serving web UI file '{relative}' ({content.Length} bytes).");
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[AsrProxy] Failed to read web UI file '{relative}': {ex.Message}");
                return false;
            }
        }

        private static string GetWebUiContentType(string extension) => extension.ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".ico" => "image/x-icon",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream",
        };

        private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
        {
            List<byte> bytes = [];
            while (true)
            {
                int b = stream.ReadByte();
                if (b < 0)
                {
                    return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
                }

                if (b == '\n')
                {
                    // Strip a trailing CR before the LF.
                    if (bytes.Count > 0 && bytes[^1] == '\r')
                    {
                        bytes.RemoveAt(bytes.Count - 1);
                    }

                    return Encoding.UTF8.GetString([.. bytes]);
                }

                bytes.Add((byte)b);
            }
        }

        private static async Task<byte[]> ReadChunkedBodyAsync(Stream stream, CancellationToken ct)
        {
            MemoryStream result = new();
            while (true)
            {
                string sizeLine = await ReadLineAsync(stream, ct) ?? string.Empty;
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0)
                {
                    sizeLine = sizeLine[..semi];
                }

                if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int chunkSize) || chunkSize <= 0)
                {
                    break; // Last chunk (or malformed) - stop.
                }

                byte[] chunk = new byte[chunkSize];
                await stream.ReadExactlyAsync(chunk, ct);
                await result.WriteAsync(chunk, ct);
                _ = await ReadLineAsync(stream, ct); // Trailing CRLF after the chunk.
            }

            return result.ToArray();
        }

        private static async Task HandleOptionsAsync(Stream stream)
        {
            await WriteResponseAsync(stream, HttpStatusCode.OK, "text/plain", string.Empty, new Dictionary<string, string>
            {
                ["Access-Control-Allow-Origin"] = "*",
                ["Access-Control-Allow-Methods"] = "POST, GET, OPTIONS",
                ["Access-Control-Allow-Headers"] = "Content-Type, Authorization",
            });
        }

        private static async Task HandleHealthAsync(Stream stream)
        {
            await WriteResponseAsync(stream, HttpStatusCode.OK, "application/json", JsonSerializer.Serialize(new { status = "ok" }));
        }

        private async Task HandleChatCompletionsAsync(Stream stream, string body, Dictionary<string, string> headers, CancellationToken ct)
        {
            JsonNode? json = JsonNode.Parse(body);

            Logger.LogCallWithArgs("[AsrProxy] Chat completion parsed",
                ("bodyBytes", body.Length),
                ("model", json?["model"]?.ToString()),
                ("stream", json?["stream"]?.ToString() ?? "false"),
                ("messageCount", json?["messages"] is JsonArray incomingMessages ? incomingMessages.Count : 0));

            if (json?["messages"] is not JsonArray messages)
            {
                Logger.LogWarning("[AsrProxy] Request has no 'messages' array - answering 400.");
                await WriteResponseAsync(stream, HttpStatusCode.BadRequest, "application/json", JsonSerializer.Serialize(new { error = "Missing 'messages' array" }));
                return;
            }

            // ASR forwarding: transcribe audio payloads in place.
            AsrReplaceResult asrResult = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages, ct);
            if (!asrResult.Success)
            {
                Logger.LogError($"[AsrProxy] ASR replacement failed: {asrResult.Error}");
                await WriteResponseAsync(stream, HttpStatusCode.BadGateway, "application/json", JsonSerializer.Serialize(new { error = asrResult.Error }));
                return;
            }

            Logger.LogCallWithArgs("[AsrProxy] ASR replacement done",
                ("audioPayloads", asrResult.AudioPayloadCount),
                ("transcribed", asrResult.TranscribedCount));

            // Forward the modified request to the llama-server. Deep-clone the whole
            // tree first, then re-attach the (in-place modified) messages array as a
            // clone - assigning the original node would fail because it already has
            // a parent (the source document).
            JsonObject forward = (JsonObject)json.DeepClone();
            forward["messages"] = (JsonNode?)messages.DeepClone();

            string jsonForward = forward.ToJsonString();
            using var content = new StringContent(jsonForward, Encoding.UTF8, "application/json");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{TargetBaseUrl}/v1/chat/completions")
            {
                Content = content
            };

            // Authorization: pass the client's header through when it sent one;
            // otherwise use the configured target API key (so the proxy can bridge
            // to a protected OpenAI-compatible endpoint).
            string? auth = headers.GetValueOrDefault("Authorization");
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
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            // 1:1 response pass-through (buffered; the proxy is not a streaming gateway).
            byte[] responseBody = await response.Content.ReadAsByteArrayAsync(ct);
            Logger.LogCallWithArgs("[AsrProxy] Target answered",
                ("status", (int)response.StatusCode),
                ("responseBytes", responseBody.Length));

            string contentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            await WriteResponseAsync(stream, response.StatusCode, contentType, responseBody);
        }

        private static async Task WriteResponseAsync(Stream stream, HttpStatusCode status, string contentType, string body, Dictionary<string, string>? extraHeaders = null)
            => await WriteResponseAsync(stream, status, contentType, Encoding.UTF8.GetBytes(body), extraHeaders);

        private static async Task WriteResponseAsync(Stream stream, HttpStatusCode status, string contentType, byte[] body, Dictionary<string, string>? extraHeaders = null)
        {
            StringBuilder head = new();
            _ = head.Append("HTTP/1.1 ").Append((int)status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
            _ = head.Append("Content-Type: ").Append(contentType).Append("\r\n");
            _ = head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            _ = head.Append("Connection: close\r\n");
            if (extraHeaders is not null)
            {
                foreach (KeyValuePair<string, string> header in extraHeaders)
                {
                    _ = head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                }
            }

            _ = head.Append("\r\n");
            byte[] headBytes = Encoding.UTF8.GetBytes(head.ToString());
            await stream.WriteAsync(headBytes);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }

        private static string ReasonPhrase(HttpStatusCode status) => status switch
        {
            HttpStatusCode.OK => "OK",
            HttpStatusCode.BadRequest => "Bad Request",
            HttpStatusCode.NotFound => "Not Found",
            HttpStatusCode.BadGateway => "Bad Gateway",
            HttpStatusCode.InternalServerError => "Internal Server Error",
            _ => status.ToString(),
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();
            _cts.Dispose();
            _httpClient.Dispose();
            _certificate?.Dispose();
        }
    }
}
