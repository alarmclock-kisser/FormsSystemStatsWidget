using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
            var serviceCollection = new ServiceCollection();

            IConfiguration configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                .Build();

            serviceCollection.Configure<RollingFileMemoryLoggerOptions>(configuration.GetSection("LoggerSettings"));
            serviceCollection.AddSingleton<RollingFileMemoryLogger>(sp =>
            {
                RollingFileMemoryLoggerOptions options = sp.GetRequiredService<IOptions<RollingFileMemoryLoggerOptions>>().Value;

                // Resolve the repository root (walks up from the executable looking
                // for .git / *.slnx) so log files are written into a repo subfolder
                // ("Logs") instead of only next to the executable. Falls back to
                // bin/.../Logs when no repository root is found (e.g. published copy).
                string? repoRoot = FindRepositoryRoot(AppContext.BaseDirectory);
                string repoLogsDir = repoRoot is not null
                    ? System.IO.Path.Combine(repoRoot, "Logs")
                    : System.IO.Path.Combine(AppContext.BaseDirectory, "Logs");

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
    }
}