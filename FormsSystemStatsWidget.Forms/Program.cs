using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RoFMLogger;

namespace FormsSystemStatsWidget.Forms
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();

            // Prevent unhandled UI exceptions (e.g. from model scanning) from
            // taking down the whole app before the window is shown.
            Application.ThreadException += (sender, e) =>
            {
                System.Windows.Forms.MessageBox.Show(
                    "An unhandled UI exception occurred:\n" + e.Exception,
                    "FSSWidget - UI Exception",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                System.Windows.Forms.MessageBox.Show(
                    "An unhandled exception occurred:\n" + e.ExceptionObject,
                    "FSSWidget - Unhandled Exception",
                    System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Error);
            };

            // ── RoFMLogger DI setup (same pattern as AsynCUDA13.Api/Program.cs) ──
            // Options come from the "LoggerSettings" section of appsettings.json;
            // the logger is a singleton whose background writer starts with the
            // app and whose shutdown hook saves a snapshot into the repository
            // log folder. LogDirectory stays empty in appsettings so the logger
            // resolves it relative to the executable (bin/.../Logs).
            //
            // appsettings.json is expected next to the executable (that is where
            // the build/publish places it). When it is missing - e.g. the exe was
            // copied somewhere on its own - a default file is created there on the
            // fly instead of refusing to start. The widget must never die over
            // configuration, so loading is fully fault-tolerant.
            var serviceCollection = new ServiceCollection();

            RollingFileMemoryLoggerOptions loggerOptions = new();
            string appSettingsPath = System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            try
            {
                if (!System.IO.File.Exists(appSettingsPath))
                {
                    System.IO.File.WriteAllText(appSettingsPath, DefaultAppSettingsJson);
                }

                IConfiguration configuration = new ConfigurationBuilder()
                    .SetBasePath(AppContext.BaseDirectory)
                    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                    .Build();

                configuration.GetSection("LoggerSettings").Bind(loggerOptions);
            }
            catch (Exception ex)
            {
                // Unreadable/locked file or read-only directory: continue with the
                // built-in defaults so the widget still starts and logs.
                Console.WriteLine($"[FSSWidget] appsettings.json could not be loaded ({appSettingsPath}): {ex.Message}");
            }

            serviceCollection.AddSingleton(loggerOptions);
            serviceCollection.AddSingleton<RollingFileMemoryLogger>(sp =>
            {
                RollingFileMemoryLoggerOptions options = sp.GetRequiredService<RollingFileMemoryLoggerOptions>();

                // Resolve the repository root (walks up from the executable looking
                // for .git / *.slnx) so log files are written into a repo subfolder
                // ("Logs") instead of only next to the executable. Falls back to
                // bin/.../Logs when no repository root is found (e.g. published copy).
                string? repoRoot = FindRepositoryRoot(AppContext.BaseDirectory);
                string repoLogsDir = repoRoot is not null
                    ? System.IO.Path.Combine(repoRoot, "Logs")
                    : System.IO.Path.Combine(AppContext.BaseDirectory, "Logs");

                // The resolved location is not always writable - e.g. a published
                // copy running from Program Files without elevation cannot create
                // "C:\Program Files (x86)\FSSWidget\Logs" (the RoFMLogger init then
                // fails with "Access to the path ... is denied"). Fall back to
                // %LocalAppData%\FormsSystemStatsWidget\Logs, which is always
                // writable for the current user.
                if (!IsDirectoryWritable(repoLogsDir))
                {
                    repoLogsDir = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "FormsSystemStatsWidget", "Logs");
                }

                if (string.IsNullOrWhiteSpace(options.LogDirectory))
                {
                    options.LogDirectory = repoLogsDir;
                }

                if (string.IsNullOrWhiteSpace(options.SaveToRepositoryCustomFilePath))
                {
                    options.SaveToRepositoryCustomFilePath = repoLogsDir;
                }

                return new RollingFileMemoryLogger(options);
            });

            // Same instance exposed through the interface (AsynCUDA13.Api pattern).
            serviceCollection.AddSingleton<IRollingFileMemoryLogger>(sp => sp.GetRequiredService<RollingFileMemoryLogger>());

            using ServiceProvider serviceProvider = serviceCollection.BuildServiceProvider();
            RollingFileMemoryLogger logger = serviceProvider.GetRequiredService<RollingFileMemoryLogger>();

            // Hand the DI-configured backend to the static Logger facade used by
            // every call site in Core/Forms (starts background writer + repository
            // save-on-shutdown hook internally).
            FormsSystemStatsWidget.Core.Logger.Configure(logger, exitCancellationToken: default);

            // Log where the active log file lives, right at startup.
            if (logger.LogFilePath is { } logFilePath)
            {
                FormsSystemStatsWidget.Core.Logger.LogInfo($"FSSWidget started. Log file: {logFilePath}");
            }
            else
            {
                FormsSystemStatsWidget.Core.Logger.LogInfo("FSSWidget started.");
            }

            Application.Run(new WindowWidget());

            // Mirror AsynCUDA13.Api: force a repository snapshot on shutdown so
            // the last session ends up in the repo log folder as well.
            try
            {
                logger.SaveToRepository(forceSave: true);
                FormsSystemStatsWidget.Core.Logger.LogInfo("FSSWidget stopped. Logs saved.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving logs on shutdown: {ex.Message}");
            }

            logger.ClearLogs();
        }

        /// <summary>
        /// Default appsettings.json written next to the executable when the file is
        /// missing (e.g. a copied exe). Mirrors the repository's appsettings.json so
        /// the logger behaves identically to a full build/publish.
        /// </summary>
        private const string DefaultAppSettingsJson = """
            {
              "LoggerSettings": {
                "MaxLogEntries": 65536,
                "UseRingBuffer": true,
                "LogDirectory": "",
                "CreateLogFile": true,
                "MaxLogFiles": 16,
                "MaxRepositoryLogFiles": 16,
                "Silent": false,
                "LogTimestampFormat": "HH-mm-ss.fff",
                "FileTimestampFormat": "yyyy-MM-dd_HH-mm-ss",
                "LogFileBaseName": "FSSWidget_Log_",
                "LogFileExtension": ".log",
                "EchoToConsole": null,
                "EchoToConsoleKeyPhrases": [
                  "[SUCCESS]",
                  "[ERROR]",
                  "[WARN",
                  "Exception:"
                ],
                "SaveToRepository": true,
                "SaveToRepositoryCustomFilePath": null,
                "ExceptionPrintSettings": {
                  "InnerExceptionMaxDepth": 5,
                  "InnerExceptionAppendStackTrace": true,
                  "InnerExceptionAsSingleLine": false,
                  "InnerExceptionOpeningBracket": "(",
                  "InnerExceptionClosingBracket": ")",
                  "InnerExceptionSeparator": " | "
                }
              }
            }
            """;

        /// <summary>
        /// Walks up from <paramref name="startDirectory"/> looking for a repository
        /// root marker (.git directory or a *.slnx/*.sln file). Returns null when no
        /// marker is found (e.g. a published copy outside the repo).
        /// </summary>
        private static string? FindRepositoryRoot(string startDirectory)
        {
            DirectoryInfo? dir = new(startDirectory);
            while (dir != null)
            {
                if (Directory.Exists(System.IO.Path.Combine(dir.FullName, ".git")) ||
                    dir.GetFiles("*.slnx").Length > 0 ||
                    dir.GetFiles("*.sln").Length > 0)
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }

            return null;
        }

        /// <summary>
        /// True when <paramref name="directory"/> can be created (if missing) and
        /// written to - used to pick a log location the app can actually use.
        /// </summary>
        private static bool IsDirectoryWritable(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string probe = System.IO.Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
                System.IO.File.WriteAllText(probe, string.Empty);
                System.IO.File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}