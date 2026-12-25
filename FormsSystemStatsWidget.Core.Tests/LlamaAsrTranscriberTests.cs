using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FormsSystemStatsWidget.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FormsSystemStatsWidget.Core.Tests;

[TestClass]
public sealed class LlamaAsrTranscriberTests
{
    private const string Base64Hello = "aGVsbG8="; // "hello"

    [TestInitialize]
    public void Initialize()
    {
        LlamaAsrTranscriber.AsrPort = 7023;
    }

    [TestCleanup]
    public void Cleanup()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = null;
        LlamaAsrTranscriber.AsrPort = 0;
        LlamaAsrTranscriber.AsrModelFamily = null;
    }

    // ------------------------------------------------------------------
    // Recording fake handler
    // ------------------------------------------------------------------

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> router) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty);
            Requests.Add(request);
            return router(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static JsonObject AudioMessage(string contentText, string partType = "input_audio") => new()
    {
        ["role"] = "user",
        ["content"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = contentText },
            new JsonObject
            {
                ["type"] = partType,
                [partType] = new JsonObject { ["data"] = Base64Hello, ["format"] = "wav" }
            }
        }
    };

    // ------------------------------------------------------------------
    // Detection
    // ------------------------------------------------------------------

    [TestMethod]
    public void ContainsAudio_OpenAiInputAudioPart_Detected()
    {
        JsonNode root = new JsonObject { ["messages"] = new JsonArray { AudioMessage("Was steht hier?") } };
        Assert.IsTrue(LlamaAsrTranscriber.MessagesContainAudio(root));
    }

    [TestMethod]
    public void ContainsAudio_AudioTypePart_Detected()
    {
        JsonNode root = new JsonObject { ["messages"] = new JsonArray { AudioMessage("Frage", partType: "audio") } };
        Assert.IsTrue(LlamaAsrTranscriber.MessagesContainAudio(root));
    }

    [TestMethod]
    public void ContainsAudio_OllamaAudioField_Detected()
    {
        JsonNode root = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "Frage", ["audio"] = Base64Hello }
            }
        };
        Assert.IsTrue(LlamaAsrTranscriber.MessagesContainAudio(root));
    }

    [TestMethod]
    public void ContainsAudio_ImagesDataAudio_Detected()
    {
        JsonNode root = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "Frage",
                    ["images"] = new JsonArray("data:audio/wav;base64," + Base64Hello)
                }
            }
        };
        Assert.IsTrue(LlamaAsrTranscriber.MessagesContainAudio(root));
    }

    [TestMethod]
    public void ContainsAudio_PlainTextAndImage_FalsePositive()
    {
        // Regular base64 image (no data:audio prefix) plus text: must NOT count as audio.
        JsonNode root = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = "Beschreibe das Bild." },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,iVBORw0KGgo=" } }
                    },
                    ["images"] = new JsonArray("iVBORw0KGgo=")
                }
            }
        };
        Assert.IsFalse(LlamaAsrTranscriber.MessagesContainAudio(root));
    }

    [TestMethod]
    public void ExtractPayload_ContentPart_DecodesBase64AndFormat()
    {
        JsonArray content = (JsonArray)AudioMessage("x")["content"]!;
        JsonObject part = (JsonObject)content[1]!;
        AsrAudioPayload? payload = LlamaAsrTranscriber.ExtractPayloadFromContentPart(part);
        Assert.IsNotNull(payload);
        Assert.AreEqual("wav", payload!.Format);
        Assert.AreEqual("hello", Encoding.UTF8.GetString(payload.Data));
    }

    [TestMethod]
    public void ExtractPayload_DataUri_StripsPrefixAndInfersFormat()
    {
        JsonNode root = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = "x", ["audio"] = "data:audio/mp3;base64," + Base64Hello }
            }
        };

        Assert.IsTrue(LlamaAsrTranscriber.MessagesContainAudio(root));

        // Drive through the replacement pass to observe the decoded payload indirectly:
        // mp3 mime must be used for the multipart file. Capture via a recording handler.
        string? capturedFileName = null;
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(req =>
        {
            if (req.Content is MultipartFormDataContent form)
            {
                foreach (var content in form)
                {
                    capturedFileName ??= content.Headers.ContentDisposition?.FileName;
                }
            }

            return Json("""{"text":"ok"}""");
        });

        JsonArray messages = (JsonArray)root["messages"]!;
        AsrReplaceResult result = LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages).GetAwaiter().GetResult();
        Assert.IsTrue(result.Success);
        StringAssert.Contains(capturedFileName ?? string.Empty, "audio.mp3");
    }

    // ------------------------------------------------------------------
    // Transcription routes
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task Transcribe_TranscriptionsEndpoint_ReturnsText()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("""{"text":"hallo welt"}""")
                : Json("""{"choices":[{"message":{"content":"fallback-antwort"}}]}"""));

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("hallo welt", result);
        Assert.AreEqual(1, ((RecordingHandler)LlamaAsrTranscriber.HandlerOverrideForTest!).Requests.Count);
    }

    [TestMethod]
    public async Task Transcribe_TranscriptionsNotFound_FallsBackToChat()
    {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("{}", HttpStatusCode.NotFound)
                : Json("""{"choices":[{"message":{"content":"zwei route"}}]}"""));
        LlamaAsrTranscriber.HandlerOverrideForTest = handler;

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("zwei route", result);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("/v1/audio/transcriptions", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.AreEqual("/v1/chat/completions", handler.Requests[1].RequestUri!.AbsolutePath);

        // The chat fallback must carry the audio as an input_audio part.
        StringAssert.Contains(handler.RequestBodies[1], "input_audio");
        StringAssert.Contains(handler.RequestBodies[1], Base64Hello);
    }

    [TestMethod]
    public async Task Transcribe_ChatFallbackPartsContent_JoinsTextParts()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("{}", HttpStatusCode.NotImplemented)
                : Json("""{"choices":[{"message":{"content":[{"type":"text","text":"zeile eins"},{"type":"text","text":"zeile zwei"}]}}]}"""));

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("zeile eins" + Environment.NewLine + "zeile zwei", result);
    }

    [TestMethod]
    public async Task Transcribe_BothRoutesFail_ReturnsNull()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("""{"error":"boom"}""", HttpStatusCode.InternalServerError));

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.IsNull(result);
    }

    // ------------------------------------------------------------------
    // LFM3 media-tag route
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task Transcribe_Lfm3Family_UsesMediaTagPrompt_SkipsTranscriptionsEndpoint()
    {
        var handler = new RecordingHandler(_ =>
            Json("""{"choices":[{"message":{"content":"transkript"}}]}"""));
        LlamaAsrTranscriber.HandlerOverrideForTest = handler;
        LlamaAsrTranscriber.AsrModelFamily = "lfm3";

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("transkript", result);

        // LFM3 skips /v1/audio/transcriptions and goes straight to chat.
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("/v1/chat/completions", handler.Requests[0].RequestUri!.AbsolutePath);
        StringAssert.Contains(handler.RequestBodies[0], "Perform ASR in ");
        StringAssert.Contains(handler.RequestBodies[0], "__media__");
        StringAssert.Contains(handler.RequestBodies[0], "input_audio");
    }

    [TestMethod]
    public async Task Transcribe_Lfm3Family_RouteFails_FallsBackToGenericRoutes()
    {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("""{"text":"hallo welt"}""")
                : Json("""{"error":"boom"}""", HttpStatusCode.InternalServerError));
        LlamaAsrTranscriber.HandlerOverrideForTest = handler;
        LlamaAsrTranscriber.AsrModelFamily = "lfm3";

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("hallo welt", result);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("/v1/chat/completions", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.AreEqual("/v1/audio/transcriptions", handler.Requests[1].RequestUri!.AbsolutePath);
    }

    // ------------------------------------------------------------------
    // Gemma-4 family route (thinking model: enable_thinking=false + cap)
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task Transcribe_Gemma4Family_ChatRequest_DisablesThinkingAndCapsTokens()
    {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("""{"text":"hallo welt"}""", HttpStatusCode.NotImplemented)
                : Json("""{"choices":[{"message":{"content":"transkript"}}]}"""));
        LlamaAsrTranscriber.HandlerOverrideForTest = handler;
        LlamaAsrTranscriber.AsrModelFamily = "gemma4";

        string? result = await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        Assert.AreEqual("transkript", result);

        // Second request is the chat fallback for the gemma family.
        Assert.AreEqual("/v1/chat/completions", handler.Requests[1].RequestUri!.AbsolutePath);
        string body = handler.RequestBodies[1];
        StringAssert.Contains(body, "\"enable_thinking\":false");
        StringAssert.Contains(body, "\"max_tokens\":");

        // Audio part must come before the instruction text part.
        int audioIdx = body.IndexOf("\"input_audio\"", StringComparison.Ordinal);
        int textIdx = body.IndexOf("\"text\":", StringComparison.Ordinal);
        Assert.IsTrue(audioIdx >= 0 && textIdx > audioIdx, "Audio part must precede the text instruction.");
    }

    [TestMethod]
    public async Task Transcribe_NonGemmaFamily_ChatRequest_HasNoThinkingSwitch()
    {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("""{"text":"hallo welt"}""", HttpStatusCode.NotImplemented)
                : Json("""{"choices":[{"message":{"content":"ok"}}]}"""));
        LlamaAsrTranscriber.HandlerOverrideForTest = handler;
        LlamaAsrTranscriber.AsrModelFamily = null;

        await LlamaAsrTranscriber.TranscribeAsync(
            new AsrAudioPayload(Convert.FromBase64String(Base64Hello), "wav", "test"));

        string body = handler.RequestBodies[1];
        Assert.IsFalse(body.Contains("enable_thinking"), "Non-gemma families must not send the thinking switch.");
        Assert.IsFalse(body.Contains("max_tokens"), "Non-gemma families must not carry the token cap.");
    }

    [TestMethod]
    public void EstimateTranscriptionMaxTokens_WavScalesWithDuration_Clamped()
    {
        // 16 kHz mono 16-bit = 32000 bytes/s; 64 + 8 tokens per second.
        Assert.AreEqual(256, LlamaAsrTranscriber.EstimateTranscriptionMaxTokens(
            new AsrAudioPayload(new byte[32_000], "wav", "test"))); // ~1 s -> floor 256
        Assert.AreEqual(304, LlamaAsrTranscriber.EstimateTranscriptionMaxTokens(
            new AsrAudioPayload(new byte[30 * 32_000], "wav", "test"))); // ~30 s
        Assert.AreEqual(4096, LlamaAsrTranscriber.EstimateTranscriptionMaxTokens(
            new AsrAudioPayload(new byte[20 * 1024 * 1024], "wav", "test"))); // ~640 s -> cap 4096

        // Compressed/unknown format: 30 s fallback estimate.
        Assert.AreEqual(304, LlamaAsrTranscriber.EstimateTranscriptionMaxTokens(
            new AsrAudioPayload(new byte[1000], "mp3", "test")));
    }

    // ------------------------------------------------------------------
    // Replacement pass
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ReplaceAudio_ContentPart_BecomesTextPart()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("""{"text":"hallo welt"}"""));

        JsonArray messages = new JsonArray { AudioMessage("Was steht hier?") };
        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, result.AudioPayloadCount);
        Assert.AreEqual(1, result.TranscribedCount);

        JsonArray content = (JsonArray)messages[0]!["content"]!;
        Assert.AreEqual(2, content.Count);
        Assert.AreEqual("text", content[1]!["type"]!.ToString());
        Assert.AreEqual("hallo welt", content[1]!["text"]!.ToString());
    }

    [TestMethod]
    public async Task ReplaceAudio_OllamaAudioField_AppendsTranscriptAndRemovesField()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("""{"text":"hallo welt"}"""));

        JsonArray messages = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "Frage", ["audio"] = Base64Hello }
        };
        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, result.AudioPayloadCount);
        Assert.AreEqual("Frage" + Environment.NewLine + "hallo welt", messages[0]!["content"]!.ToString());
        Assert.IsNull(messages[0]!["audio"]);
    }

    [TestMethod]
    public async Task ReplaceAudio_ImagesDataAudio_RemovedAndAppended_RegularImageKept()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("""{"text":"hallo welt"}"""));

        JsonArray messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = "Frage",
                ["images"] = new JsonArray("data:audio/wav;base64," + Base64Hello, "iVBORw0KGgo=")
            }
        };
        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsTrue(result.Success);
        JsonArray images = (JsonArray)messages[0]!["images"]!;
        Assert.AreEqual(1, images.Count);
        Assert.AreEqual("iVBORw0KGgo=", images[0]!.ToString());
        Assert.AreEqual("Frage" + Environment.NewLine + "hallo welt", messages[0]!["content"]!.ToString());
    }

    [TestMethod]
    public async Task ReplaceAudio_NoAudio_ReturnsNoAudio()
    {
        JsonArray messages = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "Nur Text." }
        };

        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(0, result.AudioPayloadCount);
        Assert.AreEqual(0, result.TranscribedCount);
    }

    [TestMethod]
    public async Task ReplaceAudio_TranscriptionFails_ReturnsError()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("""{"error":"boom"}""", HttpStatusCode.InternalServerError));

        JsonArray messages = new JsonArray { AudioMessage("Was steht hier?") };
        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(1, result.AudioPayloadCount);
        Assert.AreEqual(0, result.TranscribedCount);
        StringAssert.Contains(result.Error ?? string.Empty, "Transcription failed");

        // The audio part must survive untouched so the error is reproducible from the body.
        JsonArray content = (JsonArray)messages[0]!["content"]!;
        Assert.AreEqual("input_audio", content[1]!["type"]!.ToString());
    }

    [TestMethod]
    public async Task ReplaceAudio_MultiplePayloads_AllTranscribed()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(req =>
            req.RequestUri!.AbsolutePath == "/v1/audio/transcriptions"
                ? Json("""{"text":"hallo welt"}""")
                : Json("""{"choices":[{"message":{"content":"ok"}}]}"""));

        JsonArray messages = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "Frage", ["audio"] = Base64Hello },
            AudioMessage("Zweite Frage")
        };
        AsrReplaceResult result = await LlamaAsrTranscriber.ReplaceAudioWithTranscriptsAsync(messages);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, result.AudioPayloadCount);
        Assert.AreEqual(2, result.TranscribedCount);
        CollectionAssert.AreEqual(new[] { "hallo welt", "hallo welt" }, result.Transcripts.ToArray());
    }

    // ------------------------------------------------------------------
    // Health probe
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task IsServerReachable_HealthOk_True()
    {
        LlamaAsrTranscriber.HandlerOverrideForTest = new RecordingHandler(_ => Json("{}", HttpStatusCode.OK));
        Assert.IsTrue(await LlamaAsrTranscriber.IsServerReachableAsync(7023));
    }

    [TestMethod]
    public async Task IsServerReachable_ZeroPort_False()
    {
        Assert.IsFalse(await LlamaAsrTranscriber.IsServerReachableAsync(0));
    }
}