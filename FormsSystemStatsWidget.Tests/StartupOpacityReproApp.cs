using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FormsSystemStatsWidget.Core;
using FormsSystemStatsWidget.Forms;

// ─────────────────────────────────────────────────────────────────────────────
// Startup-Opacity-Repro (Headless-Launcher für die echten EXE-Builds):
//
//   dotnet run --project FormsSystemStatsWidget.Tests\StartupOpacityReproApp.csproj -c Debug
//
// oder direkt aus der Build-Output:
//
//   StartupOpacityReproApp.exe
//
// Ablauf:
//   1. Legt ein frisches WidgetPersistentSettings.json mit WindowOpacity=25
//      (Rest = Defaults, damit BlackOutMode/ClickThrough/NoWindowHandle AUS
//      sind und nur die Opacity isoliert wird) in %LocalAppData%.
//      Bestehende Settings werden als .bak gesichert und am Ende zurückgelegt.
//   2. Startet WindowWidget per Application.Run (exakt der echte Startup-Pfad,
//      inkl. OnHandleCreated → ReapplyWindowOpacity).
//   3. Liest nach ~2 s den IST-Alpha-Wert per GetLayeredWindowAttributes vom
//      Widget-HWND und schreibt ihn plus die [OPACITY]-Logzeilen in
//      %TEMP%\opencode\startup-opacity-repro.txt und auf die Konsole.
//      Erwartung bei WindowOpacity=25: alpha=63 (0.25×255), layered=1.
//   4. Schließt das Widget, stellt die Settings-Datei wieder her und beendet
//      sich mit ExitCode 0 (ok) bzw. 2 (Alpha != 63).
//
// Der Fenster-/Alpha-Check läuft im echten STA-/Message-Loop-Prozess — genau
// dem Ort, an dem der VSTest-Host (MSTest-Thread + eigener Message-Filter-
// Kontext) nicht hinreichend aussagekräftig misst.
// ─────────────────────────────────────────────────────────────────────────────

internal static class StartupOpacityReproApp
{
    private const string AppFolderName = "FormsSystemStatsWidget";
    private const string SettingsFileName = "WidgetPersistentSettings.json";
    private const string ReportFileName = "startup-opacity-repro.txt";
    private const int ExpectedAlpha = 63; // 0.25 * 255

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint crKey, out byte alpha, out uint flags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x80000;

    private static readonly System.Text.StringBuilder s_report = new();
    private static int s_exitCode = 2;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] != "StartupOpacityReproApp")
        {
            Console.Error.WriteLine($"Unknown mode '{args[0]}'. Usage: StartupOpacityReproApp");
            return 64;
        }

        string settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName,
            SettingsFileName);
        string reportPath = Path.Combine(Path.GetTempPath(), "opencode", ReportFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);

        void Log(string line)
        {
            Console.WriteLine(line);
            s_report.AppendLine(line);
        }

        // ── 1. Frische Settings mit WindowOpacity=25 ─────────────────────────
        string? backupPath = null;
        if (File.Exists(settingsPath))
        {
            backupPath = settingsPath + ".repro-bak";
            File.Copy(settingsPath, backupPath, overwrite: true);
            Log($"[REPRO] existing settings backed up → {backupPath}");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(settingsPath, """
                {
                  "UpdateIntervalMs": 1000,
                  "WindowOpacity": 25,
                  "DiagramColorHex": "#00FF00",
                  "PerCorePercentColor": "#FFFFFF",
                  "ShowPerCorePercent": true,
                  "AlwaysOnTop": false,
                  "BlackOutMode": false,
                  "ClickThroughEnabled": false,
                  "ClickThroughModifier": "Ctrl",
                  "NoWindowHandle": false
                }
                """);
            Log($"[REPRO] settings written → {settingsPath} (WindowOpacity=25)");
        }
        catch (Exception ex)
        {
            Log($"[REPRO] settings write failed: {ex.Message}");
        }

        WindowWidget? widget = null;
        var timer = new System.Windows.Forms.Timer();
        bool measured = false;
        EventHandler? onFirstIdle = null;

        try
        {
            // ── 2. Echter Startup via Application.Run ─────────────────────────
            widget = new WindowWidget();

            onFirstIdle = (_, _) =>
            {
                if (measured)
                {
                    return;
                }

                // Erster Idle nach dem Show: Handle muss existieren.
                Application.Idle -= onFirstIdle;
                timer.Interval = 2000; // Stability-Fenster: 2 s nach Show messen
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    measured = true;
                    MeasureAndReport(widget);
                    // Fenster schließen: SC_CLOSE via WndProc setzen, damit
                    // ShouldBlockClose (nur SC_CLOSE zählt) nicht dazwischenfunct.
                    SendMessage(widget.Handle, 0x0112, new IntPtr(0xF060), IntPtr.Zero);
                };
                timer.Start();
            };

            Application.Idle += onFirstIdle;
            Application.Run(widget);
        }
        finally
        {
            if (onFirstIdle != null)
            {
                Application.Idle -= onFirstIdle;
            }

            timer.Stop();
            timer.Dispose();

            if (!measured && widget != null)
            {
                MeasureAndReport(widget);
            }

            // ── 4. Settings wiederherstellen ──────────────────────────────────
            try
            {
                if (backupPath != null && File.Exists(backupPath))
                {
                    File.Copy(backupPath, settingsPath, overwrite: true);
                    File.Delete(backupPath);
                    Log("[REPRO] settings restored");
                }
                else
                {
                    File.Delete(settingsPath);
                    Log("[REPRO] test settings deleted (no prior file)");
                }
            }
            catch (Exception ex)
            {
                Log($"[REPRO] settings restore failed: {ex.Message}");
            }

            File.WriteAllText(reportPath, s_report.ToString());
            Console.WriteLine();
            Console.WriteLine($"Report written → {reportPath}");
            Console.WriteLine($"ExitCode: {s_exitCode}");
        }

        return s_exitCode;
    }

    private static void MeasureAndReport(WindowWidget widget)
    {
        // [OPACITY]-Logzeilen aus dem Logger-Puffer einsammeln.
        try
        {
            foreach (string text in Logger.GetRecentEntries())
            {
                if (text.Contains("[OPACITY]", StringComparison.Ordinal))
                {
                    Console.WriteLine($"  LOG: {text}");
                    s_report.AppendLine($"  LOG: {text}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  LOG dump failed: {ex.Message}");
        }

        if (!widget.IsHandleCreated)
        {
            Console.WriteLine("[REPRO] widget has NO handle (unexpected!)");
            s_report.AppendLine("[REPRO] widget has NO handle (unexpected!)");
            s_exitCode = 2;
            return;
        }

        IntPtr hwnd = widget.Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        bool layered = (exStyle & WS_EX_LAYERED) != 0;

        string resultLine;
        if (GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags))
        {
            Console.WriteLine($"[REPRO] hwnd=0x{hwnd:X} exStyle=0x{exStyle:X} layered={layered}");
            Console.WriteLine($"[REPRO] GetLayeredWindowAttributes → alpha={alpha} (expected {ExpectedAlpha}) flags=0x{flags:X}");
            bool ok = alpha == ExpectedAlpha;
            resultLine = $"[REPRO] RESULT: {(ok ? "OK — startup opacity applied" : "BROKEN — alpha differs!")}";
            Console.WriteLine(resultLine);
            s_exitCode = ok ? 0 : 2;
        }
        else
        {
            resultLine = $"[REPRO] GetLayeredWindowAttributes FAILED (layered={layered}, err={Marshal.GetLastWin32Error()})";
            Console.WriteLine(resultLine);
            s_exitCode = 2;
        }

        s_report.AppendLine($"[REPRO] hwnd=0x{hwnd:X} exStyle=0x{exStyle:X} layered={layered}");
        s_report.AppendLine(resultLine);
    }
}