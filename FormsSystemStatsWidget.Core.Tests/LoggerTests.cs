using System;
using System.Collections.Generic;
using System.Linq;
using FormsSystemStatsWidget.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FormsSystemStatsWidget.Core.Tests;

/// <summary>
/// Tests for the RoFMLogger-backed Logger facade: entry recording, clearing,
/// the event contract used by the debug console, RAW CHUNK stream summarization
/// and chat payload shortening (both preserved from the pre-migration logger).
/// </summary>
[TestClass]
public sealed class LoggerTests
{
    private bool _savedRawChunkLogging;
    private bool _savedFormattedLogging;

    [TestInitialize]
    public void Initialize()
    {
        _savedRawChunkLogging = LlamaOllamaBridge.EnableRawChunkLogging;
        _savedFormattedLogging = LlamaOllamaBridge.EnableFormattedLogging;
        LlamaOllamaBridge.EnableRawChunkLogging = false;
        LlamaOllamaBridge.EnableFormattedLogging = false;
        Logger.Clear();
    }

    [TestCleanup]
    public void Cleanup()
    {
        LlamaOllamaBridge.EnableRawChunkLogging = _savedRawChunkLogging;
        LlamaOllamaBridge.EnableFormattedLogging = _savedFormattedLogging;
        Logger.Clear();
    }

    [TestMethod]
    public void Log_RecordsEntry_RetrievableViaGetRecentEntries()
    {
        Logger.Log("[Test] hello world");

        string[] entries = Logger.GetRecentEntries();
        Assert.IsTrue(entries.Any(e => e.Contains("[Test] hello world")),
            "Logged entry must be retrievable via GetRecentEntries().");
    }

    [TestMethod]
    public void Clear_RemovesAllEntries()
    {
        Logger.Log("[Test] to be cleared");
        Logger.Clear();

        string[] entries = Logger.GetRecentEntries();
        Assert.IsFalse(entries.Any(e => e.Contains("[Test] to be cleared")),
            "Clear() must remove recorded entries.");
    }

    [TestMethod]
    public void Log_RaisesMessageLoggedEvent()
    {
        List<string> received = [];
        Action<string> handler = received.Add;
        Logger.MessageLogged += handler;
        try
        {
            Logger.Log("[Test] event check");
        }
        finally
        {
            Logger.MessageLogged -= handler;
        }

        Assert.IsTrue(received.Any(t => t.Contains("[Test] event check")),
            "MessageLogged must fire for every recorded entry (debug console contract).");
    }

    [TestMethod]
    public void RawChunks_AreSummarizedInsteadOfFlooded()
    {
        Logger.Log("[RAW CHUNK] chunk one");
        Logger.Log("[RAW CHUNK] chunk two");
        Logger.Log("[RAW CHUNK] chunk three");
        Logger.Log("stream done"); // closes the stream summary

        string[] entries = Logger.GetRecentEntries();

        // Individual chunks must NOT appear; only the completion summary.
        Assert.IsFalse(entries.Any(e => e.Contains("chunk one")),
            "Individual RAW CHUNK lines must be suppressed.");
        Assert.IsTrue(entries.Any(e => e.Contains("[Stream Completed]") && e.Contains("chunks: 3")),
            "Stream completion must summarize the chunk count.");
    }

    [TestMethod]
    public void RawChunks_ArePassedThrough_WhenRawChunkLoggingEnabled()
    {
        LlamaOllamaBridge.EnableRawChunkLogging = true;
        Logger.Log("[RAW CHUNK] visible chunk");

        string[] entries = Logger.GetRecentEntries();
        Assert.IsTrue(entries.Any(e => e.Contains("[RAW CHUNK] visible chunk")),
            "With raw chunk logging enabled, chunks must be logged verbatim.");
    }

    [TestMethod]
    public void ChatPayload_IsShortenedToSummary()
    {
        string hugeBody = "{\"messages\":[{\"role\":\"user\",\"content\":\"" + new string('x', 4000) + "\"}]}";
        Logger.Log(hugeBody);

        string[] entries = Logger.GetRecentEntries();
        Assert.IsTrue(entries.Any(e => e.Contains("[Chat Request Payload] - Summary")),
            "Chat payloads must be shortened to a summary line.");
        Assert.IsFalse(entries.Any(e => e.Length > 500 && e.Contains("xxxx")),
            "The full payload body must not end up in the log.");
    }

    [TestMethod]
    public void LogCallWithArgs_RendersNamedArguments()
    {
        Logger.LogCallWithArgs("[Test] call trace", ("port", 9931), ("model", "gemma-4-e2b"));

        string[] entries = Logger.GetRecentEntries();
        string entry = entries.FirstOrDefault(e => e.Contains("[Test] call trace")) ?? string.Empty;
        Assert.IsTrue(entry.Contains("port=9931"), "Argument name/value pairs must be rendered (port).");
        Assert.IsTrue(entry.Contains("model=gemma-4-e2b"), "Argument name/value pairs must be rendered (model).");
    }

    [TestMethod]
    public void LogCall_IncludesCallerMemberName()
    {
        Logger.LogCall("[Test] caller context");

        string[] entries = Logger.GetRecentEntries();
        string entry = entries.FirstOrDefault(e => e.Contains("[Test] caller context")) ?? string.Empty;
        Assert.IsTrue(entry.Contains(nameof(LogCall_IncludesCallerMemberName)),
            "LogCall must embed the caller member name for debuggability.");
    }

    [TestMethod]
    public void LogException_RecordsExceptionDetail()
    {
        Exception ex = new InvalidOperationException("[Test] boom", new ArgumentException("inner cause"));
        Logger.LogException(ex, "[Test] exception context");

        string[] entries = Logger.GetRecentEntries();
        Assert.IsTrue(entries.Any(e => e.Contains("[Test] exception context")),
            "Exception context must be recorded.");
        Assert.IsTrue(entries.Any(e => e.Contains("[Test] boom") && e.Contains("inner cause")),
            "Exception message and inner exception chain must be recorded.");
    }
}
