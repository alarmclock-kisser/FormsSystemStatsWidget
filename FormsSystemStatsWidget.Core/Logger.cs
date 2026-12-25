using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using RoFMLogger;

namespace FormsSystemStatsWidget.Core
{
    /// <summary>
    /// Application-wide logging facade. All logging in FSSWidget goes through this
    /// static class; the backend is <see cref="RollingFileMemoryLogger"/> from the
    /// public NuGet package <c>RoFMLogger</c> (v1.1.4), configured the same way as
    /// in AsynCUDA13.Api (options + singleton + background writer + repository
    /// save on shutdown - see FormsSystemStatsWidget.Forms/Program.cs).
    ///
    /// The facade keeps the historical call-site API (Log / GetRecentEntries /
    /// Clear / MessageLogged) so existing code does not change, and adds severity
    /// helpers (LogInfo/LogWarning/LogError/LogSuccess/LogException) plus
    /// [CallerMemberName]/[CallerFilePath] context so every entry records WHERE it
    /// came from - the goal is debugging with calls, args and params in the log.
    ///
    /// Two historical behaviours are preserved on purpose:
    ///  - RAW CHUNK stream counting ([RAW CHUNK] lines collapse to a chunk counter
    ///    so streaming responses do not flood the log with thousands of lines);
    ///  - chat payload shortening (bodies containing "role:" are summarized to an
    ///    approximate token count instead of dumping full request/response JSON).
    /// </summary>
    public static class Logger
    {
        private const int MaxBufferedLogEntries = 65536;

        /// <summary>
        /// The RoFMLogger backend instance. Created lazily with sane defaults so
        /// the facade also works in unit tests and tools that never call
        /// <see cref="Configure"/>; Program.cs replaces it with the DI-configured
        /// singleton at startup.
        /// </summary>
        private static RollingFileMemoryLogger _backend = CreateDefaultBackend();

        private static readonly Lock SyncRoot = new();
        private static bool _isStreaming;
        private static int _streamChunkCount;

        /// <summary>Raised for every recorded log line (debug console, tokens/s parsing).</summary>
        public static event Action<string>? MessageLogged;

        /// <summary>Phrases filtered out of the debug console echo (kept for compatibility).</summary>
        public static string[] FilteredLoggingPhrases =
        [
            "Source API URL"
        ];

        /// <summary>Phrases that should not repeat in the debug console (kept for compatibility).</summary>
        public static string[] NonRepeatingLoggingPhrases =
        [
            "all slots are idle", "update_slots"
        ];

        /// <summary>The underlying RoFMLogger backend (for diagnostics/UI binding).</summary>
        public static RollingFileMemoryLogger Backend => _backend;

        /// <summary>
        /// Replaces the backend (DI registration in Program.cs). Starts the
        /// background writer and the repository-save shutdown hook immediately.
        /// </summary>
        public static void Configure(RollingFileMemoryLogger backend, CancellationToken exitCancellationToken = default)
        {
            lock (SyncRoot)
            {
                _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            }

            backend.StartBackgroundWriter(exitCancellationToken);
            backend.ConfigureSaveToRepository(
                configureToggle: true,
                subDirOrDifferentPath: null,
                maxPreviousLogFiles: 16,
                onShutdown: () =>
                {
                    try
                    {
                        string saved = backend.SaveToRepository(forceSave: true);
                        if (!string.IsNullOrEmpty(saved))
                        {
                            Debug.WriteLine($"[Logger] Log snapshot saved to repository: {saved}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Logger] Failed to save log snapshot on shutdown: {ex.Message}");
                    }
                });
        }

        /// <summary>Logs a plain message (timestamp added by the backend).</summary>
        public static void Log(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            // ---- Historical stream/payload shortening (before the backend) ----
            if (!LlamaOllamaBridge.EnableRawChunkLogging)
            {
                if (text.Contains("[RAW CHUNK]"))
                {
                    _isStreaming = true;
                    _streamChunkCount++;
                    Console.Write($"\r ==> Streaming Response: Received {_streamChunkCount} chunks...");
                    return;
                }

                if (_isStreaming)
                {
                    Console.WriteLine();
                    string finalStreamLog = $"[Stream Completed] Total received chunks: {_streamChunkCount}";
                    Record(finalStreamLog);
                    _isStreaming = false;
                    _streamChunkCount = 0;
                }

                if (text.Contains("\"role\":"))
                {
                    int estimatedTokens = text.Length / 4;
                    string type = text.Contains("\"assistant\"") ? "Response" : "Request";
                    text = $"[Chat {type} Payload] - Summary: approx. {estimatedTokens} tokens sent/received.";
                }
            }

            Record(text);
        }

        /// <summary>
        /// Logs a message together with caller context (member name + source file).
        /// Use this instead of <see cref="Log"/> at new/detailed call sites so the
        /// log shows which call produced the entry.
        /// </summary>
        public static void LogCall(string message,
            [System.Runtime.CompilerServices.CallerMemberName] string? memberName = null,
            [System.Runtime.CompilerServices.CallerFilePath] string? filePath = null,
            [System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0)
        {
            string location = $"[{ShortFileName(filePath)}:{lineNumber} {memberName}]";
            Record($"{location} {message}");
        }

        /// <summary>
        /// Logs a call with its arguments/params, one "key=value" pair per argument.
        /// Values are rendered with the invariant culture and truncated individually
        /// so huge payloads (audio base64, full chat bodies) cannot flood the log.
        /// </summary>
        public static void LogCallWithArgs(string message, params (string Name, object? Value)[] args)
        {
            string rendered = args.Length == 0
                ? string.Empty
                : " | " + string.Join(", ", args.Select(a => $"{a.Name}={FormatArg(a.Value)}"));
            LogCall(message + rendered);
        }

        /// <summary>Logs an informational message (backend adds [INFO]-style prefix).</summary>
        public static void LogInfo(string message) => _backend.LogInfo(message);

        /// <summary>Logs a warning message.</summary>
        public static void LogWarning(string message) => _backend.LogWarning(message);

        /// <summary>Logs a success message.</summary>
        public static void LogSuccess(string message) => _backend.LogSuccess(message);

        /// <summary>Logs an error message.</summary>
        public static void LogError(string message) => _backend.LogError(message);

        /// <summary>
        /// Logs an exception with full detail (message, stack trace, inner-exception
        /// chain per the backend's ExceptionPrintSettings) and optional context.
        /// </summary>
        public static void LogException(Exception ex, string? context = null, bool appendStackTrace = true)
        {
            if (ex is null)
            {
                return;
            }

            RollingFileMemoryLogger backend = _backend;
            if (string.IsNullOrWhiteSpace(context))
            {
                backend.Log(ex, maxInnerEx: 5, appendStackTrace: appendStackTrace);
            }
            else
            {
                backend.Log(context, ex, maxInnerEx: 5, appendStackTrace: appendStackTrace);
            }

            // Also surface through the facade event so the debug console shows it.
            Record($"[ERROR] {context}{Environment.NewLine}{ex}");
        }

        /// <summary>Recent log lines (newest last) - same contract as before.</summary>
        public static string[] GetRecentEntries()
        {
            List<string> lines = [.. _backend.GetLogLines()];
            if (lines.Count > MaxBufferedLogEntries)
            {
                lines = lines[^MaxBufferedLogEntries..];
            }

            return [.. lines];
        }

        /// <summary>Clears all recorded log entries (backend memory + binding lists).</summary>
        public static void Clear()
        {
            lock (SyncRoot)
            {
                _isStreaming = false;
                _streamChunkCount = 0;
            }

            _backend.ClearLogs();
        }

        // ------------------------------------------------------------------
        // Internals
        // ------------------------------------------------------------------

        private static void Record(string text)
        {
            RollingFileMemoryLogger backend = _backend;
            backend.Log(text);

            if (LlamaOllamaBridge.EnableFormattedLogging && !text.StartsWith(Environment.NewLine))
            {
                text = Environment.NewLine + DateTime.Now.ToString("HH:mm:ss.fff") + " :: " + text;
            }

            Debug.WriteLine(text);
            MessageLogged?.Invoke(text);
        }

        private static string FormatArg(object? value)
        {
            if (value is null)
            {
                return "<null>";
            }

            string s = value is IFormattable formattable
                ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)
                : value.ToString() ?? string.Empty;

            // Keep single args readable but bounded (120 chars) - full payloads
            // belong into dedicated dump logs, not into call traces.
            const int maxLen = 120;
            if (s.Length <= maxLen)
            {
                return s.Replace('\r', ' ').Replace('\n', ' ');
            }

            return s[..maxLen] + $"... (+{s.Length - maxLen} chars)";
        }

        private static string ShortFileName(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return "?";
            }

            // Only the file name matters in the log; the full path is noise.
            return Path.GetFileName(filePath);
        }

        /// <summary>
        /// Default backend for contexts without DI startup (tests, tools): in-memory
        /// only - no log file, no repository save, no console echo. Program.cs
        /// replaces it with the file/repository-configured singleton at startup.
        /// </summary>
        private static RollingFileMemoryLogger CreateDefaultBackend()
        {
            var options = new RollingFileMemoryLoggerOptions
            {
                MaxLogEntries = MaxBufferedLogEntries,
                UseRingBuffer = true,
                LogDirectory = string.Empty,
                CreateLogFile = false,
                MaxLogFiles = 0,
                Silent = true,
                LogTimestampFormat = "HH-mm-ss.fff",
                FileTimestampFormat = "yyyy-MM-dd_HH-mm-ss",
                LogFileBaseName = "FSSWidget_Log_",
                LogFileExtension = ".log",
                EchoToConsole = false,
                SaveToRepository = false,
            };

            return new RollingFileMemoryLogger(options);
        }
    }
}