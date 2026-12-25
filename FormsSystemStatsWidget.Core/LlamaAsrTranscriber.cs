using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FormsSystemStatsWidget.Core
{
    /// <summary>
    /// A base64 audio payload extracted from a chat request (OpenAI input_audio part,
    /// Ollama 'audio' field, or a data:audio entry inside 'images').
    /// </summary>
    public sealed record AsrAudioPayload(byte[] Data, string Format, string Source)
    {
        public override string ToString() => $"{Source}: {Format}, {Data.Length:N0} bytes";
    }

    /// <summary>Outcome of an audio replacement pass over a chat request's messages.</summary>
    public sealed record AsrReplaceResult(
        bool Success,
        int AudioPayloadCount,
        int TranscribedCount,
        string? Error,
        IReadOnlyList<string> Transcripts)
    {
        public static AsrReplaceResult NoAudio() => new(true, 0, 0, null, Array.Empty<string>());
    }

    /// <summary>
    /// Audio front-end of the LlamaOllamaBridge: detects audio payloads inside chat
    /// requests (both wire formats), transcribes them against the ASR llama-server
    /// instance (OpenAI /v1/audio/transcriptions first, chat-completion fallback for
    /// mtmd Omni models), and replaces the audio with plain transcript text so the
    /// main model never sees the audio.
    /// </summary>
    public static class LlamaAsrTranscriber
    {
        public const string DefaultTranscriptionModel = "whisper-1";

        public const string ChatFallbackPrompt =
            "Transcribe the audio verbatim. Output only the transcription: no commentary, no quotes, no language hints.";

        /// <summary>
        /// Prompt for the LFM3 audio family: the documented ASR system instruction
        /// followed by the &lt;__media__&gt; placeholder tag that the llama.cpp chat
        /// template expands to the audio embedding (see the LFM3-Audio-2B model card).
        /// </summary>
        public const string Lfm3Prompt = "Perform ASR in <lang>.";

        /// <summary>
        /// ASR model family override ("lfm3" for the LFM3 audio family). Set by the
        /// widget from the detected <see cref="AsrModelKind"/> of the loaded model.
        /// </summary>
        public static string? AsrModelFamily { get; set; }

        /// <summary>Port of the ASR llama-server instance. 0 (or negative) disables audio forwarding.</summary>
        public static int AsrPort { get; set; }

        /// <summary>
        /// Set by the widget when the (attached or started) ASR server answers via HTTPS
        /// instead of plain HTTP - the transcriber then builds its base URL with the
        /// https scheme. Defaults to false (llama-server speaks plain http).
        /// </summary>
        public static bool AsrUseHttps { get; set; }

        public static bool Enabled => AsrPort > 0;

        public static string AsrBaseUrl => $"http{(AsrUseHttps ? "s" : "")}://localhost:{AsrPort}";

        /// <summary>Test seam: injected into the transient HttpClient.</summary>
        internal static HttpMessageHandler? HandlerOverrideForTest { get; set; }

        private static HttpClient CreateClient() =>
            HandlerOverrideForTest is not null
                ? new HttpClient(HandlerOverrideForTest)
                : new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        // ------------------------------------------------------------------
        // Detection
        // ------------------------------------------------------------------

        /// <summary>True when any message of the (OpenAI or Ollama shaped) request carries audio.</summary>
        public static bool MessagesContainAudio(JsonNode? root)
        {
            return root?["messages"] is JsonArray messages &&
                messages.OfType<JsonObject>().Any(ContainsAudioInMessage);
        }

        internal static bool ContainsAudioInMessage(JsonObject message)
        {
            if (message["content"] is JsonArray parts &&
                parts.OfType<JsonObject>().Any(IsAudioContentPart))
            {
                return true;
            }

            if (TryCollectAudioFieldPayloads(message).Count > 0)
            {
                return true;
            }

            return TryCollectImagesAudioPayloads(message).Count > 0;
        }

        /// <summary>OpenAI-style audio content part: {"type":"input_audio"|"audio", ...}.</summary>
        internal static bool IsAudioContentPart(JsonObject part)
        {
            string type = part["type"]?.ToString() ?? string.Empty;
            return string.Equals(type, "input_audio", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------
        // Payload extraction
        // ------------------------------------------------------------------

        private static readonly Regex DataUriAudioRegex = new(
            @"^data:audio/(?<ext>[a-z0-9.+-]+);base64,",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Extracts the payload of an OpenAI-style audio content part, or null for other parts.</summary>
        internal static AsrAudioPayload? ExtractPayloadFromContentPart(JsonObject part)
        {
            if (!IsAudioContentPart(part))
            {
                return null;
            }

            JsonNode? payload = part["input_audio"] ?? part["audio"];
            string? data;
            string? format;
            if (payload is JsonValue)
            {
                // Bare base64 string directly on the part (rare client quirk).
                data = payload.ToString();
                format = null;
            }
            else
            {
                data = payload?["data"]?.ToString();
                format = payload?["format"]?.ToString();
            }

            return BuildPayload(data, format, "content-part");
        }

        /// <summary>
        /// Collects payloads from the Ollama-style 'audio' field (string or array of base64 strings).
        /// </summary>
        private static List<(JsonObject Message, string Field, AsrAudioPayload Payload)> TryCollectAudioFieldPayloads(
            JsonObject message)
        {
            var result = new List<(JsonObject, string, AsrAudioPayload)>();
            if (message["audio"] is not JsonNode audioNode)
            {
                return result;
            }

            if (audioNode is JsonArray audioArray)
            {
                int index = 0;
                foreach (JsonNode? entry in audioArray)
                {
                    AsrAudioPayload? payload = BuildPayload(entry?.ToString(), null, $"audio-field[{index}]");
                    if (payload != null)
                    {
                        result.Add((message, "audio", payload));
                    }

                    index++;
                }
            }
            else
            {
                AsrAudioPayload? single = BuildPayload(audioNode.ToString(), null, "audio-field");
                if (single != null)
                {
                    result.Add((message, "audio", single));
                }
            }

            return result;
        }

        /// <summary>
        /// Collects payloads from 'images' entries that are data:audio URIs
        /// (Ollama clients sometimes smuggle audio through the images field).
        /// </summary>
        private static List<(JsonObject Message, int Index, AsrAudioPayload Payload)> TryCollectImagesAudioPayloads(
            JsonObject message)
        {
            var result = new List<(JsonObject, int, AsrAudioPayload)>();
            if (message["images"] is not JsonArray images)
            {
                return result;
            }

            for (int i = 0; i < images.Count; i++)
            {
                string? entry = images[i]?.ToString();
                if (entry == null || !entry.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AsrAudioPayload? payload = BuildPayload(entry, null, $"images[{i}]");
                if (payload != null)
                {
                    result.Add((message, i, payload));
                }
            }

            return result;
        }

        private static AsrAudioPayload? BuildPayload(string? data, string? declaredFormat, string source)
        {
            if (string.IsNullOrWhiteSpace(data))
            {
                return null;
            }

            string format = string.Empty;
            string base64 = data.Trim();

            var dataUri = DataUriAudioRegex.Match(base64);
            if (dataUri.Success)
            {
                format = dataUri.Groups["ext"].Value;
                base64 = base64[dataUri.Length..];
            }

            if (string.IsNullOrWhiteSpace(format))
            {
                format = declaredFormat?.Trim().ToLowerInvariant() switch
                {
                    "wav" or "wave" => "wav",
                    "mp3" or "mpeg" => "mp3",
                    "m4a" => "m4a",
                    "mp4" => "m4a",
                    "ogg" or "opus" => "ogg",
                    "flac" => "flac",
                    "webm" => "webm",
                    _ => string.Empty
                };
            }

            if (string.IsNullOrWhiteSpace(format))
            {
                format = "wav";
            }

            try
            {
                byte[] bytes = Convert.FromBase64String(Regex.Replace(base64, @"\s+", string.Empty));
                if (bytes.Length == 0)
                {
                    Logger.Log($"[AsrBridge] Empty audio payload from {source}; skipping.");
                    return null;
                }

                return new AsrAudioPayload(bytes, format, source);
            }
            catch (FormatException)
            {
                Logger.Log($"[AsrBridge] Audio payload from {source} is not valid base64; skipping.");
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Replacement pass (called by the bridge before sanitization)
        // ------------------------------------------------------------------

        /// <summary>
        /// Walks all messages, transcribes every audio payload and replaces it in place:
        /// audio content parts become text parts, the Ollama 'audio' field is removed and
        /// data:audio image entries are dropped - the transcript is appended to the message
        /// content in both cases. Fails (Success=false) when any payload cannot be
        /// transcribed, so the bridge can answer with a clear error instead of silently
        /// dropping audio.
        /// </summary>
        public static async Task<AsrReplaceResult> ReplaceAudioWithTranscriptsAsync(
            JsonArray messages, CancellationToken ct = default)
        {
            Logger.LogCallWithArgs("[AsrBridge] Replacing audio payloads",
                ("messageCount", messages.Count),
                ("asrServer", AsrBaseUrl),
                ("modelFamily", AsrModelFamily ?? "<generic>"));

            var transcripts = new List<string>();
            var errors = new List<string>();
            int payloadCount = 0;

            // 1) OpenAI-style audio content parts inside message.content arrays.
            foreach (JsonNode? node in messages)
            {
                if (node is not JsonObject message || message["content"] is not JsonArray parts)
                {
                    continue;
                }

                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i] is not JsonObject part || !IsAudioContentPart(part))
                    {
                        continue;
                    }

                    payloadCount++;
                    AsrAudioPayload? payload = ExtractPayloadFromContentPart(part);
                    if (payload == null)
                    {
                        errors.Add($"Audio content part at message index could not be decoded.");
                        continue;
                    }

                    string? text = await TranscribeAsync(payload, ct);
                    if (text == null)
                    {
                        errors.Add($"Transcription failed for {payload}.");
                        continue;
                    }

                    parts[i] = new JsonObject { ["type"] = "text", ["text"] = text };
                    transcripts.Add(text);
                }
            }

            // 2) Ollama-style 'audio' field (string or array of base64 strings).
            foreach (JsonObject message in messages.OfType<JsonObject>().ToList())
            {
                var fieldPayloads = TryCollectAudioFieldPayloads(message);
                if (fieldPayloads.Count == 0)
                {
                    continue;
                }

                payloadCount += fieldPayloads.Count;
                var messageTranscripts = new List<string>();
                foreach ((_, _, AsrAudioPayload payload) in fieldPayloads)
                {
                    string? text = await TranscribeAsync(payload, ct);
                    if (text == null)
                    {
                        errors.Add($"Transcription failed for {payload}.");
                        continue;
                    }

                    messageTranscripts.Add(text);
                    transcripts.Add(text);
                }

                if (messageTranscripts.Count > 0)
                {
                    AppendTranscriptToContent(message, string.Join(Environment.NewLine, messageTranscripts));
                }

                _ = message.Remove("audio");
            }

            // 3) data:audio entries smuggled through 'images'.
            foreach (JsonObject message in messages.OfType<JsonObject>().ToList())
            {
                var imagePayloads = TryCollectImagesAudioPayloads(message);
                if (imagePayloads.Count == 0)
                {
                    continue;
                }

                payloadCount += imagePayloads.Count;
                var messageTranscripts = new List<string>();
                foreach ((_, int index, AsrAudioPayload payload) in imagePayloads.OrderByDescending(p => p.Index))
                {
                    string? text = await TranscribeAsync(payload, ct);
                    if (text == null)
                    {
                        errors.Add($"Transcription failed for {payload}.");
                        continue;
                    }

                    messageTranscripts.Add(text);
                    transcripts.Add(text);

                    // Remove the audio entry (highest index first so indices stay valid).
                    if (message["images"] is JsonArray images && index < images.Count)
                    {
                        images.RemoveAt(index);
                    }
                }

                if (messageTranscripts.Count > 0)
                {
                    AppendTranscriptToContent(message, string.Join(Environment.NewLine, messageTranscripts));
                }
            }

            if (payloadCount == 0)
            {
                return AsrReplaceResult.NoAudio();
            }

            if (errors.Count > 0)
            {
                string error = errors.Count == 1
                    ? errors[0]
                    : $"{errors.Count} of {payloadCount} audio payloads failed to transcribe: {errors[0]}";
                Logger.Log($"[AsrBridge] Audio replacement incomplete: {error}");
                return new AsrReplaceResult(false, payloadCount, transcripts.Count, error, transcripts);
            }

            Logger.Log($"[AsrBridge] Replaced {payloadCount} audio payload(s) with {transcripts.Count} transcript(s).");
            return new AsrReplaceResult(true, payloadCount, transcripts.Count, null, transcripts);
        }

        private static void AppendTranscriptToContent(JsonObject message, string transcript)
        {
            string existing = message["content"]?.ToString() ?? string.Empty;
            message["content"] = string.IsNullOrWhiteSpace(existing)
                ? transcript
                : existing.TrimEnd() + Environment.NewLine + transcript;
        }

        // ------------------------------------------------------------------
        // Transcription against the ASR server
        // ------------------------------------------------------------------

        /// <summary>
        /// Transcribes one payload. LFM3 audio models go straight to the documented
        /// media-tag route; everything else tries /v1/audio/transcriptions first
        /// (Whisper-family and recent llama-server builds), then falls back to a
        /// non-streaming chat completion with the audio content part (mtmd Omni
        /// models; the Gemma-4 family additionally sends enable_thinking=false and
        /// a max_tokens cap). Returns null when all routes fail.
        /// </summary>
        public static async Task<string?> TranscribeAsync(AsrAudioPayload audio, CancellationToken ct = default)
        {
            Logger.Log($"[AsrBridge] Transcribing {audio} via {AsrBaseUrl} ...");

            if (string.Equals(AsrModelFamily, "lfm3", StringComparison.OrdinalIgnoreCase))
            {
                string? lfm3Text = await TryChatFallbackAsync(audio, ct, Lfm3Prompt);
                if (!string.IsNullOrWhiteSpace(lfm3Text))
                {
                    LogTranscript("lfm3-media-tag", audio, lfm3Text);
                    return lfm3Text;
                }

                Logger.Log($"[AsrBridge] LFM3 media-tag route failed for {audio}; trying generic routes.");
            }

            string? text = await TryTranscriptionsEndpointAsync(audio, ct);
            if (!string.IsNullOrWhiteSpace(text))
            {
                LogTranscript("transcriptions-endpoint", audio, text);
                return text;
            }

            text = await TryChatFallbackAsync(audio, ct);
            if (!string.IsNullOrWhiteSpace(text))
            {
                LogTranscript("chat-fallback", audio, text);
                return text;
            }

            Logger.Log($"[AsrBridge] All transcription routes failed for {audio}.");
            return null;
        }

        private static void LogTranscript(string route, AsrAudioPayload audio, string text)
        {
            string preview = text.Replace('\r', ' ').Replace('\n', ' ');
            if (preview.Length > 160)
            {
                preview = string.Concat(preview.AsSpan(0, 160), "...");
            }

            Logger.Log($"[AsrBridge] Transcribed via {route} ({audio.Format}, {audio.Data.Length:N0} B): \"{preview}\"");
        }

        private static async Task<string?> TryTranscriptionsEndpointAsync(AsrAudioPayload audio, CancellationToken ct)
        {
            try
            {
                using HttpClient client = CreateClient();
                using var form = new MultipartFormDataContent();

                var fileContent = new ByteArrayContent(audio.Data);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(MimeFor(audio.Format));
                form.Add(fileContent, "file", $"audio.{audio.Format}");
                form.Add(new StringContent(DefaultTranscriptionModel), "model");
                form.Add(new StringContent("0"), "temperature");

                using HttpResponseMessage response = await client.PostAsync(
                    $"{AsrBaseUrl}/v1/audio/transcriptions", form, ct);

                if (!response.IsSuccessStatusCode)
                {
                    Logger.Log($"[AsrBridge] /v1/audio/transcriptions answered HTTP {(int)response.StatusCode}; trying chat fallback.");
                    return null;
                }

                string body = await response.Content.ReadAsStringAsync(ct);
                JsonNode? parsed = JsonNode.Parse(body);
                string? text = parsed?["text"]?.ToString();
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            catch (Exception ex)
            {
                Logger.Log($"[AsrBridge] /v1/audio/transcriptions failed: {ex.Message}");
                return null;
            }
        }

        private static Task<string?> TryChatFallbackAsync(AsrAudioPayload audio, CancellationToken ct) =>
            TryChatFallbackAsync(audio, ct, ChatFallbackPrompt);

        private static async Task<string?> TryChatFallbackAsync(AsrAudioPayload audio, CancellationToken ct, string prompt)
        {
            try
            {
                using HttpClient client = CreateClient();

                // LFM3 expects the <__media__> placeholder tag in the text prompt
                // (the chat template expands it to the audio embedding), so the audio
                // rides in an input_audio part but the text carries the tag.
                string textPrompt = string.Equals(prompt, Lfm3Prompt, StringComparison.Ordinal)
                    ? prompt + " <__media__>"
                    : prompt;

                bool gemmaFamily = string.Equals(AsrModelFamily, "gemma4", StringComparison.OrdinalIgnoreCase);

                JsonObject request = new()
                {
                    ["model"] = "asr",
                    ["stream"] = false,
                    ["temperature"] = 0.0,
                    ["messages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            // Audio part first, instruction second: chat models with a
                            // native audio encoder (Gemma 4 & friends) otherwise tend to
                            // answer the spoken question instead of transcribing it.
                            ["content"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "input_audio",
                                    ["input_audio"] = new JsonObject
                                    {
                                        ["data"] = Convert.ToBase64String(audio.Data),
                                        ["format"] = audio.Format,
                                    }
                                },
                                new JsonObject { ["type"] = "text", ["text"] = textPrompt }
                            }
                        }
                    }
                };

                if (gemmaFamily)
                {
                    // Gemma 4 is a thinking model: without this switch the reply lands
                    // in reasoning_content and "content" stays empty (finish_reason:
                    // length). Templates without the switch simply ignore it. The token
                    // cap stops the model from rambling on after the transcript
                    // (~3 words/s of speech; 64 + 8 tokens per second is generous).
                    request["chat_template_kwargs"] = new JsonObject
                    {
                        ["enable_thinking"] = false
                    };
                    request["max_tokens"] = EstimateTranscriptionMaxTokens(audio);
                }

                Logger.LogCallWithArgs("[AsrBridge] Chat fallback request",
                    ("url", $"{AsrBaseUrl}/v1/chat/completions"),
                    ("audioBytes", audio.Data.Length),
                    ("format", audio.Format),
                    ("gemmaFamily", gemmaFamily),
                    ("maxTokens", gemmaFamily ? request["max_tokens"]?.ToString() : "<none>"),
                    ("promptChars", textPrompt.Length));

                using StringContent content = new(request.ToJsonString(), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.PostAsync(
                    $"{AsrBaseUrl}/v1/chat/completions", content, ct);

                if (!response.IsSuccessStatusCode)
                {
                    string errorBody = await response.Content.ReadAsStringAsync(ct);
                    Logger.LogError($"[AsrBridge] Chat fallback answered HTTP {(int)response.StatusCode}: {TruncateForLog(errorBody)}");
                    return null;
                }

                string body = await response.Content.ReadAsStringAsync(ct);
                JsonNode? parsed = JsonNode.Parse(body);
                JsonNode? messageContent = parsed?["choices"]?[0]?["message"]?["content"];
                string? finishReason = parsed?["choices"]?[0]?["finish_reason"]?.ToString();

                // Log the finish reason: an empty transcript with finish_reason=length
                // is the classic Gemma-4 thinking-model symptom (reply stuck in
                // reasoning_content) - having it in the log makes that diagnosable.
                Logger.LogCallWithArgs("[AsrBridge] Chat fallback response",
                    ("finishReason", finishReason ?? "<none>"),
                    ("bodyBytes", body.Length),
                    ("contentNull", messageContent is null));

                return ExtractMessageText(messageContent);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex, "[AsrBridge] Chat fallback failed");
                return null;
            }
        }

        /// <summary>Truncates a string for log output (max 500 chars, single line).</summary>
        private static string TruncateForLog(string s)
        {
            s = s.Replace('\r', ' ').Replace('\n', ' ');
            return s.Length <= 500 ? s : string.Concat(s.AsSpan(0, 500), $"... (+{s.Length - 500} chars)");
        }

        /// <summary>
        /// Generous max_tokens cap for a transcription request: speech runs at about
        /// 3 words/second, so 64 + 8 tokens per clip second is ample. WAV bytes give a
        /// decent duration estimate for 16 kHz mono 16-bit audio; other/unknown formats
        /// fall back to a 30-second clip (the encoder's chunk size).
        /// </summary>
        internal static int EstimateTranscriptionMaxTokens(AsrAudioPayload audio)
        {
            double seconds = audio.Format is "wav" or "wave" && audio.Data.Length > 0
                ? Math.Max(1.0, audio.Data.Length / 32_000.0)
                : 30.0;
            return (int)Math.Clamp(64 + 8 * seconds, 256, 4096);
        }

        private static string? ExtractMessageText(JsonNode? content)
        {
            if (content is null)
            {
                return null;
            }

            if (content is JsonArray parts)
            {
                string joined = string.Join(Environment.NewLine, parts
                    .OfType<JsonObject>()
                    .Where(p => string.Equals(p["type"]?.ToString(), "text", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p["text"]?.ToString() ?? string.Empty)
                    .Where(t => !string.IsNullOrWhiteSpace(t)));
                return string.IsNullOrWhiteSpace(joined) ? null : joined.Trim();
            }

            string text = content.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        private static string MimeFor(string format) => format.ToLowerInvariant() switch
        {
            "wav" or "wave" => "audio/wav",
            "mp3" or "mpeg" => "audio/mpeg",
            "m4a" => "audio/mp4",
            "ogg" or "opus" => "audio/ogg",
            "flac" => "audio/flac",
            "webm" => "audio/webm",
            _ => "application/octet-stream",
        };

        // ------------------------------------------------------------------
        // Health probe (attach-or-start decision in the widget)
        // ------------------------------------------------------------------

        /// <summary>True when a llama-server (or anything speaking HTTP) answers /health on the port.</summary>
        public static async Task<bool> IsServerReachableAsync(int port, CancellationToken ct = default)
        {
            return (await ProbeServerAsync(port, ct)).Reachable;
        }

        /// <summary>
        /// Probes the port for a running server on both schemes: plain http first,
        /// then https (local llama-server https endpoints typically carry a
        /// self-signed certificate, which this localhost probe accepts).
        /// Returns whether a server answered and which scheme it answered on -
        /// the widget attaches to that existing instance instead of starting a
        /// new llama-server process on the same port.
        /// </summary>
        /// <summary>
        /// Dedup state for probe-failure logging: the widget's startup loop probes
        /// every second, so identical consecutive failures are logged at most once
        /// per 10 seconds per port (first failure is always logged in full).
        /// </summary>
        private static int _lastProbeFailureLogPort = -1;
        private static DateTime _lastProbeFailureLogUtc = DateTime.MinValue;

        private static bool ShouldLogProbeFailure(int port)
        {
            DateTime now = DateTime.UtcNow;
            bool samePortAsLast = _lastProbeFailureLogPort == port;
            if (samePortAsLast && (now - _lastProbeFailureLogUtc).TotalSeconds < 10)
            {
                return false;
            }

            _lastProbeFailureLogPort = port;
            _lastProbeFailureLogUtc = now;
            return true;
        }

        public static async Task<(bool Reachable, bool ViaHttps)> ProbeServerAsync(int port, CancellationToken ct = default)
        {
            if (port <= 0)
            {
                Logger.LogCallWithArgs("[AsrBridge] Server probe skipped - invalid port", ("port", port));
                return (false, false);
            }

            bool loggedFailureThisRound = false;
            foreach (bool viaHttps in new[] { false, true })
            {
                try
                {
                    using HttpClient client = HandlerOverrideForTest is not null
                        ? new HttpClient(HandlerOverrideForTest)
                        : CreateProbeClient(viaHttps);
                    string url = $"http{(viaHttps ? "s" : "")}://localhost:{port}/health";
                    using HttpResponseMessage response = await client.GetAsync(url, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        // Log only the successful probe (the startup loop calls this
                        // every second; logging every miss would flood the log).
                        Logger.LogCallWithArgs("[AsrBridge] Server probe succeeded",
                            ("url", url),
                            ("status", (int)response.StatusCode));
                        return (true, viaHttps);
                    }

                    if (ShouldLogProbeFailure(port))
                    {
                        loggedFailureThisRound = true;
                        Logger.LogCallWithArgs("[AsrBridge] Server probe answered non-success",
                            ("url", url),
                            ("status", (int)response.StatusCode));
                    }
                }
                catch (Exception ex)
                {
                    // Scheme not answering (or TLS mismatch) - try the other one.
                    if (ShouldLogProbeFailure(port))
                    {
                        loggedFailureThisRound = true;
                        Logger.LogCallWithArgs("[AsrBridge] Server probe exception",
                            ("scheme", viaHttps ? "https" : "http"),
                            ("port", port),
                            ("error", ex.GetType().Name + ": " + ex.Message));
                    }
                }
            }

            if (loggedFailureThisRound)
            {
                Logger.LogWarning($"[AsrBridge] No server answered /health on port {port} (http and https probed).");
            }

            return (false, false);
        }

        private static HttpClient CreateProbeClient(bool viaHttps)
        {
            var handler = new HttpClientHandler();
            if (viaHttps)
            {
                // Self-signed certificate of a local llama-server https endpoint.
                handler.ServerCertificateCustomValidationCallback =
                    HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            }

            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        }
    }
}