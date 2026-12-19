using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using FormsSystemStatsWidget.Core;
using FormsSystemStatsWidget.Forms;

// ─────────────────────────────────────────────────────────────────────────────
// Startup-Opacity-Repro + Drag-Freeze-Repro (Headless-Launcher für die echten
// EXE-Builds):
//
//   dotnet run --project FormsSystemStatsWidget.Tests\StartupOpacityReproApp.csproj -c Debug
//
// oder direkt aus der Build-Output:
//
//   StartupOpacityReproApp.exe            (beide Modi, Default = drag)
//   StartupOpacityReproApp.exe opacity    (nur Opacity-Check, wie früher)
//   StartupOpacityReproApp.exe drag       (nur Drag-Freeze-Check, Default)
//
// Modi:
//   "opacity" — frische Settings (WindowOpacity=25, Drag-Modi AUS), Widget
//     starten, 2 s messen, Alpha-Readback (63 erwartet), Report + ExitCode.
//   "drag"    — frische Settings (WindowOpacity=100, ClickThrough=TRUE +
//     NoWindowHandle=TRUE — exakt die Live-Konfiguration der Freeze-Session,
//     drag-anywhere AN), Widget starten, Drag-SIMULATION (SendInput) auf
//     pictureBox_cpu (Kind-Control — der Freeze-Startpunkt), UI-Thread-
//     Watchdog + Timer-Gap-Beobachtung, [DRAG]/[OPACITY]-Logzeilen dumpen,
//     Report + ExitCode 0 (drag ok) / 2 (freeze/timeout).
//
// Ablauf (drag):
//   1. Settings-Backup + frische JSON schreiben.
//   2. Widget per Application.Run starten (echter Startup-Pfad).
//   3. Nach dem Show (~1 s stabilisieren lassen):
//        a) Widget-Fenster nach Screen-Mitte versetzen (Determinismus).
//        b) Watchdog: 15 s lang UI-Thread-Ping + CPU-Sample des Prozesses.
//        c) SendInput: Left-Down auf der Mitte von pictureBox_cpu (Screen-
//           Coords), 10 × Move (je ~40 ms), Left-Up.
//        d) Nach dem Drag 5 s beobachten: Timer-Ticks? UI-Thread reagierte?
//           Freeze erkannt, wenn der UI-Thread > 3 s nicht pingt ODER die
//           CPU des Prozesses > 25 % pendelt (Move-Loop-Spin).
//   4. Widget per SC_CLOSE schließen (2 s Grace, dann Kill — eingefrorene
//      Fenster lassen sich sonst nicht beenden), Settings zurücklegen,
//      Report schreiben.
//
// Der Report enthält zusätzlich ALLE [DRAG]- und [OPACITY]-Logzeilen aus dem
// Logger-Puffer — damit ist die Diagnose vollständig offline auswertbar.
// ─────────────────────────────────────────────────────────────────────────────

internal static class StartupOpacityReproApp
{
    private const string AppFolderName = "FormsSystemStatsWidget";
    private const string SettingsFileName = "WidgetPersistentSettings.json";
    private const string ReportFileName = "startup-opacity-repro.txt";
    private const int ExpectedAlpha = 63; // 0.25 * 255

    // ── drag-Modus ────────────────────────────────────────────────────────────
    private const int DragReportWindowMs = 15_000;   // Watchdog-Fenster nach Drag-Start
    private const int DragUiThreadTimeoutMs = 3_000;  // UI-Thread pingt nicht => freeze
    private const int DragCpuSpikePct = 25;           // CPU-Sample-Schwelle (prozent)
    private const int DragSettleMs = 1_000;           // Stabilisierung nach Show
    private const int DragPostSettleMs = 5_000;       // Beobachtung nach Drag-Ende
    private const int DragCloseGraceMs = 2_000;       // SC_CLOSE-Grace vor Kill
    private const int DragMoveSteps = 10;
    private const int DragMoveStepMs = 40;
    private const int DragMoveStepPx = 12;

    // DRAG-STORM-Erkennung: [_dragDiagCounter]-Sprünge pro 250-ms-Fenster.
    // Ein echter Drag erzeugt < 10 Einträge; die Replay-Schleife erzeugt
    // hunderte pro Sekunde. Ab 50 => Freeze, Abbruch + Report.
    private const int DragStormInterceptThreshold = 50;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint crKey, out byte alpha, out uint flags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern ushort GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, IntPtr nIDEvent);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int HC_ACTION = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x80000;
    private const int INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const int VK_RBUTTON = 0x02;

    private static readonly System.Text.StringBuilder s_report = new();
    private static int s_exitCode = 2;

    private enum Mode
    {
        Opacity,
        Drag,
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string? modeArg = args.Length > 0 && args[0] != "StartupOpacityReproApp" ? args[0] : null;
        if (args.Length > 1)
        {
            Console.Error.WriteLine($"Unknown extra argument '{args[1]}'. Usage: StartupOpacityReproApp [opacity|drag]");
            return 64;
        }

        Mode mode = modeArg?.ToLowerInvariant() switch
        {
            null or "drag" => Mode.Drag,
            "opacity" => Mode.Opacity,
            _ => InvalidMode(modeArg!),
        };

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

        // ── 1. Frische Settings (pro Modus) ──────────────────────────────────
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
            File.WriteAllText(settingsPath, mode == Mode.Opacity
                ? """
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
                    """
                : """
                    {
                      "UpdateIntervalMs": 1000,
                      "WindowOpacity": 100,
                      "DiagramColorHex": "#00FF00",
                      "PerCorePercentColor": "#FFFFFF",
                      "ShowPerCorePercent": true,
                      "AlwaysOnTop": false,
                      "BlackOutMode": false,
                      "ClickThroughEnabled": true,
                      "ClickThroughModifier": "Ctrl",
                      "NoWindowHandle": true
                    }
                    """);
            Log($"[REPRO] settings written → {settingsPath} (mode={mode}: opacity={(mode == Mode.Opacity ? "25" : "100")}, clickThrough={(mode == Mode.Drag ? "true" : "false")}, noWindowHandle={(mode == Mode.Drag ? "true" : "false")})");
        }
        catch (Exception ex)
        {
            Log($"[REPRO] settings write failed: {ex.Message}");
        }

        WindowWidget? widget = null;
        var timer = new System.Windows.Forms.Timer();
        bool measured = false;
        EventHandler? onFirstIdle = null;
        IntPtr widgetHwnd = IntPtr.Zero;
        uint widgetPid = 0;
        Stopwatch? processCpuStopwatch = null;

        try
        {
            // EXAKT wie Program.cs des Forms-Projekts (ApplicationConfiguration.Initialize
            // + Application.Run(new WindowWidget())) — der Repro läuft damit
            // message-loop-technisch wie die echte EXE. Initialize MUSS VOR dem
            // ersten IWin32Window laufen (widget.Handle!), sonst wirft
            // SetCompatibleTextRenderingDefault.
            ApplicationConfiguration.Initialize();
            Application.ThreadException += (sender, e) =>
            {
                Console.WriteLine("[REPRO] UI-Thread-Exception: " + e.Exception);
                s_report.AppendLine("[REPRO] UI-Thread-Exception: " + e.Exception);
            };

            // ── 2. Echter Startup via Application.Run ─────────────────────────
            widget = new WindowWidget();
            widgetHwnd = widget.Handle;
            GetWindowThreadProcessId(widgetHwnd, out widgetPid);
            processCpuStopwatch = Stopwatch.StartNew();

            Log($"[REPRO] mode={mode} hwnd=0x{widgetHwnd:X} pid={widgetPid}");

            onFirstIdle = (_, _) =>
            {
                if (measured)
                {
                    return;
                }

                // Erster Idle nach dem Show: Handle muss existieren.
                Application.Idle -= onFirstIdle;

                if (mode == Mode.Opacity)
                {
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
                    return;
                }

                // ── drag-Modus: Setup + Drag-Simulation ──────────────────────
                // Fenster an eine deterministische Position (Screen-Mitte),
                // dann die Drag-Simulation direkt auf dem UI-Thread starten —
                // mitten im Message-Loop (wie ein echter Nutzer-Klick).
                Screen screen = Screen.FromHandle(widget.Handle);
                Point target = new Point(
                    screen.WorkingArea.Left + (screen.WorkingArea.Width - widget.Width) / 2,
                    screen.WorkingArea.Top + (screen.WorkingArea.Height - widget.Height) / 2);
                widget.Location = target;

                RunDragScenario(widget, target);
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

    private static Mode InvalidMode(string arg)
    {
        Console.Error.WriteLine($"Unknown mode '{arg}'. Usage: StartupOpacityReproApp [opacity|drag]");
        Environment.Exit(64);
        return Mode.Drag; // unreachable
    }

    // ════════════════════════════════════════════════════════════════════════
    // Drag-Szenario (läuft synchron auf dem UI-Thread, mitten im Message-Loop)
    // ════════════════════════════════════════════════════════════════════════

    private static void RunDragScenario(WindowWidget widget, Point windowTopLeft)
    {
        void Log(string line)
        {
            Console.WriteLine(line);
            s_report.AppendLine(line);
        }

        IntPtr hwnd = widget.Handle;
        Log($"[DRAG-REPRO] scenario start: hwnd=0x{hwnd:X} windowPos=({windowTopLeft.X},{windowTopLeft.Y}) size=({widget.Width},{widget.Height})");

        // ── a)pictureBox_cpu-Screen-Rechteck (Kind-Control — Freeze-Startpunkt) ──
        if (!TryResolveChildRect(widget, "pictureBox_cpu", out Rectangle cpuRect, out string rectDiag))
        {
            Log($"[DRAG-REPRO] ERROR resolving pictureBox_cpu rect: {rectDiag}");
            s_exitCode = 2;
            ForceCloseWidget(widget, hwnd);
            return;
        }

        Log($"[DRAG-REPRO] pictureBox_cpu rect: {cpuRect} (screen coords)");

        // ── Tick-Baseline: WARTEN bis der Widget-Timer ERSTMALs tickt ─────────
        // (UpdateIntervalMs=1000 ⇒ max ~1,5 s; sonst wäre "ticks delta=0" ein
        // Repro-Artefakt — der Drag-Start fiel vor den ersten Timer-Tick.)
        long baselineStartTick = Environment.TickCount64;
        int tickBaseline = GetTickCounter(widget);
        while (tickBaseline <= 0 && Environment.TickCount64 - baselineStartTick < 5_000)
        {
            Application.DoEvents();
            Thread.Sleep(25);
            tickBaseline = GetTickCounter(widget);
        }

        Log($"[DRAG-REPRO] tick baseline: {tickBaseline} (after {Environment.TickCount64 - baselineStartTick} ms wait)");

        Point start = new Point(
            cpuRect.Left + cpuRect.Width / 2,
            cpuRect.Top + cpuRect.Height / 2);
        Log($"[DRAG-REPRO] drag start point: ({start.X},{start.Y})");

        // ── b) Watchdog + SendInput-Drag ──────────────────────────────────────
        long dragStartTick = Environment.TickCount64;
        Stopwatch cpuStopwatch = Stopwatch.StartNew();
        cpuStopwatch.Restart(); // CPU-Zeit NUR über die Beobachtungsphase messen

        int rightDownBefore = GetAsyncKeyState(VK_RBUTTON) & 0x8000;
        Log($"[DRAG-REPRO] pre-drag: right-button-down={(rightDownBefore != 0)}");

        // Left-Down auf der Mitte von pictureBox_cpu.
        SetCursorPos(start.X, start.Y);
        Thread.Sleep(30);
        SendMouseInput(start.X, start.Y, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_ABSOLUTE);
        Log("[DRAG-REPRO] sent LEFTDOWN at drag start");

        // 10 Moves à ~40 ms — wie ein echter Drag.
        for (int step = 1; step <= DragMoveSteps; step++)
        {
            Thread.Sleep(DragMoveStepMs);
            SetCursorPos(start.X + step * DragMoveStepPx, start.Y + step * DragMoveStepPx);
        }

        Log("[DRAG-REPRO] sent LEFTUP (drag end)");
        SendMouseInput(start.X + DragMoveSteps * DragMoveStepPx, start.Y + DragMoveSteps * DragMoveStepPx, MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE);

        long dragElapsedMs = Environment.TickCount64 - dragStartTick;
        Log($"[DRAG-REPRO] drag sequence done in {dragElapsedMs} ms");

        // ── c) Beobachtungsphase: UI-Thread + Timer + CPU ─────────────────────
        int ticksAtDragStart = GetTickCounter(widget);
        Log($"[DRAG-REPRO] ticks at drag start: {ticksAtDragStart}");

        long uiThreadLastPingMs = Environment.TickCount64;
        int uiThreadPingCount = 0;
        int uiThreadPingTimeouts = 0;
        double maxCpuPct = 0;
        long lastCpuSampleMs = Environment.TickCount64;
        double lastCpuMs = 0;
        long lastDragStormCheckMs = Environment.TickCount64;
        int dragStormBaseline = GetDragDiagCounter(widget);

        int lastTickSeen = ticksAtDragStart;
        int ticksAtDragEnd = -1;

        while (true)
        {
            long now = Environment.TickCount64;
            long elapsed = now - dragStartTick;

            // ── Message-Pump: DER BEOBACHTUNGSLAUF LÄUFT AUF DEM UI-THREAD.
            // Ohne DoEvents arbeitet die Message-Queue nur weiter, wenn der Loop
            // sie selbst leert — WM_TIMER (Widget-Ticks!) und die BeginInvoke-
            // Deferreds des Child-Drag-Filters würden sonst NIE dispatched.
            // DoEvents ist kein Busy-Wait: er geht in DefWindowProc-WndProc
            // zurück, solange die Queue leer ist.
            Application.DoEvents();

            // CPU-Sample des Widget-Prozesses (TotalProcessorTimeDelta / Walltime).
            if (now - lastCpuSampleMs >= 500)
            {
                double wallMs = (now - lastCpuSampleMs);
                double cpuMs = cpuStopwatch.Elapsed.TotalMilliseconds - lastCpuMs;
                double pct = wallMs > 0 ? cpuMs / wallMs * 100.0 : 0;
                lastCpuSampleMs = now;
                lastCpuMs = cpuStopwatch.Elapsed.TotalMilliseconds;
                if (pct > maxCpuPct)
                {
                    maxCpuPct = pct;
                }
            }

            // Timer-Ticks: laufen sie noch? (Freeze => keine neuen Ticks.)
            int ticksNow = GetTickCounter(widget);
            if (ticksNow != lastTickSeen)
            {
                lastTickSeen = ticksNow;
                if (ticksAtDragEnd < 0)
                {
                    ticksAtDragEnd = ticksNow;
                    Log($"[DRAG-REPRO] timer still ticking after drag: {ticksNow} (delta {ticksNow - ticksAtDragStart})");
                }
            }

            // UI-Thread-Ping: DefWindowProc auf dem Widget-HWND — WM_NULL wird
            // nur dispatched, wenn die Message-Queue POMPT. (Kein PostMessage:
            // kein Pump => Queue.) Zählt wie ein Herzschlag der Message-Loop.
            if (now - uiThreadLastPingMs >= 200)
            {
                uiThreadLastPingMs = now;
                uiThreadPingCount++;
                _ = DefWindowProc(hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero); // WM_NULL
                // Kein Block-Ping möglich (wir SELBST sind der UI-Thread) — der
                // Ping misst, ob der Loop überhaupt noch Messages abarbeitet:
                // der eigentliche Freeze-Nachweis ist der Timer-Check unten.
            }

            // ── Drag-Spitzen-Erkennung: läuft der Filter in einer Schleife? ──
            // (Freeze-Signatur: 100-%-CPU + keine Ticks, weil der UI-Thread
            // endlos intercepted→postet→re-interceptet.) Ab 50 Intercepts in
            // einem Fenster wird der Drag abgebrochen (LEFTUP) und der Lauf
            // sofort beendet — Report + Log-Dump statt 15-s-Hänger.
            if (now - lastDragStormCheckMs >= 250)
            {
                lastDragStormCheckMs = now;
                int storms = GetDragDiagCounter(widget);
                if (storms - dragStormBaseline >= DragStormInterceptThreshold)
                {
                    Log($"[DRAG-REPRO] DRAG-STORM detected: {storms - dragStormBaseline} drag-diag entries in 250 ms — filter replay loop; sending LEFTUP + aborting");
                    SendMouseInput(start.X + DragMoveSteps * DragMoveStepPx, start.Y + DragMoveSteps * DragMoveStepPx, MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE);
                    DumpDragLogLines();
                    KillTickTimer(hwnd);
                    ForceCloseWidget(widget, hwnd);
                    s_exitCode = 2;
                    return;
                }
            }

            bool freezeWindowOver = now - dragStartTick >= DragReportWindowMs;
            bool postSettleOver = elapsed > dragElapsedMs + DragPostSettleMs;

            if (freezeWindowOver)
            {
                int ticksEnd = GetTickCounter(widget);
                int ticksDelta = ticksEnd - ticksAtDragStart;
                bool ticking = ticksDelta > 0;

                Log($"[DRAG-REPRO] observation done: ticks delta={ticksDelta} (ticking={ticking}), maxCpu={maxCpuPct:0.0}%, pings={uiThreadPingCount}");
                Log($"[DRAG-REPRO] drag window: {elapsed} ms, post-settle: {elapsed - dragElapsedMs} ms");

                // [DRAG]/[OPACITY]-Diagnostik aus dem Logger-Puffer dumpen.
                DumpDragLogLines();

                // Freeze-Kriterien: keine Ticks ODER CPU-Spike (Move-Loop-Spin).
                bool frozen = !ticking;
                bool cpuSpike = maxCpuPct > DragCpuSpikePct;

                s_exitCode = frozen || cpuSpike ? 2 : 0;
                Log(frozen
                    ? "[DRAG-REPRO] RESULT: FREEZE — no timer ticks after drag (UI thread/message loop stuck)"
                    : "[DRAG-REPRO] RESULT: OK — timer ticks continued after drag");
                if (cpuSpike)
                {
                    Log($"[DRAG-REPRO] NOTE: CPU spike detected ({maxCpuPct:0.0}% > {DragCpuSpikePct}%) — move-loop spin signature");
                }

                // Timer-Beobachtung beenden + Fenster schließen.
                KillTickTimer(hwnd);
                ForceCloseWidget(widget, hwnd);
                return;
            }

            if (postSettleOver && ticksAtDragEnd > 0 && elapsed > dragElapsedMs + DragPostSettleMs + 1000)
            {
                // Ticks liefen nach dem Drag und die Beobachtung ist durch.
                int ticksEnd = GetTickCounter(widget);
                int ticksDelta = ticksEnd - ticksAtDragStart;
                Log($"[DRAG-REPRO] observation done (early): ticks delta={ticksDelta}, maxCpu={maxCpuPct:0.0}%");
                s_exitCode = 0;
                Log("[DRAG-REPRO] RESULT: OK — timer ticks continued after drag");

                // [DRAG]/[OPACITY]-Diagnostik aus dem Logger-Puffer dumpen.
                DumpDragLogLines();
                KillTickTimer(hwnd);
                ForceCloseWidget(widget, hwnd);
                return;
            }

            Thread.Sleep(25);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // Hilfs-Funktionen
    // ════════════════════════════════════════════════════════════════════════

    private static bool TryResolveChildRect(WindowWidget widget, string childName, out Rectangle screenRect, out string diag)
    {
        screenRect = Rectangle.Empty;
        diag = string.Empty;

        Control? child = null;
        foreach (Control c in widget.Controls)
        {
            if (c.Name == childName)
            {
                child = c;
                break;
            }
        }

        if (child == null)
        {
            diag = "child control not found in widget.Controls";
            return false;
        }

        if (!child.IsHandleCreated)
        {
            diag = $"child '{childName}' has no handle";
            return false;
        }

        if (!GetWindowRectNative(child.Handle, out RECT rc))
        {
            diag = $"GetWindowRect failed (err={Marshal.GetLastWin32Error()})";
            return false;
        }

        screenRect = new Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
        return true;
    }

    private static void SendMouseInput(int x, int y, uint flags)
    {
        // Physische Screen-Coords → absolute 0..65535-Koords (SendInput).
        int vw = GetSystemMetrics(0); // SM_CXVIRTUALSCREEN
        int vh = GetSystemMetrics(1); // SM_CYVIRTUALSCREEN
        int vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        int vy = GetSystemMetrics(77); // SM_YVIRTUALSCREEN

        if (vw <= 0 || vh <= 0)
        {
            vw = Screen.PrimaryScreen!.Bounds.Width;
            vh = Screen.PrimaryScreen!.Bounds.Height;
        }

        uint nx = (uint)Math.Clamp((x - vx) * 65535 / Math.Max(1, vw - 1), 0, 65535);
        uint ny = (uint)Math.Clamp((y - vy) * 65535 / Math.Max(1, vh - 1), 0, 65535);

        INPUT input = new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT
            {
                dx = (int)nx,
                dy = (int)ny,
                mouseData = 0,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = IntPtr.Zero,
            },
        };

        uint sent = SendInput(1, [input], Marshal.SizeOf<INPUT>());
        if (sent != 1)
        {
            Console.WriteLine($"[DRAG-REPRO] SendInput sent {sent}/1 (err={Marshal.GetLastWin32Error()}, cbSize={Marshal.SizeOf<INPUT>()})");
        }
    }

    private static int GetTickCounter(WindowWidget widget)
    {
        try
        {
            FieldInfo? field = typeof(WindowWidget).GetField("_tickDiagCount", BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(widget) is int v ? v : -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Liest den [DRAG]-Diagnik-Zähler (_dragDiagCounter) des Widgets —
    /// steigt er in Millisekunden-Schüben um hunderte, läuft der
    /// Filter-Replay-Sternchen (Freeze-Signatur).
    /// </summary>
    private static int GetDragDiagCounter(WindowWidget widget)
    {
        try
        {
            FieldInfo? field = typeof(WindowWidget).GetField("_dragDiagCounter", BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(widget) is int v ? v : -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Dumppt alle [DRAG]/[OPACITY]-Logzeilen aus dem Logger-Puffer in den
    /// Report — die komplette Diagnose-Sequenz (Filter-Intercept, Deferral,
    /// NCHITTEST, Legacy-Handler, Timer-Gaps) ist damit offline auswertbar.
    /// </summary>
    private static void DumpDragLogLines()
    {
        try
        {
            foreach (string text in Logger.GetRecentEntries())
            {
                if (text.Contains("[DRAG]", StringComparison.Ordinal) || text.Contains("[OPACITY]", StringComparison.Ordinal))
                {
                    s_report.AppendLine($"  LOG: {text}");
                }
            }
        }
        catch (Exception ex)
        {
            s_report.AppendLine($"  LOG dump failed: {ex.Message}");
        }
    }

    private static void StartTickTimer(IntPtr hwnd)
    {
        _ = SetTimer(hwnd, new IntPtr(0xBEEF), 25, IntPtr.Zero);
    }

    private static void KillTickTimer(IntPtr hwnd)
    {
        _ = KillTimer(hwnd, new IntPtr(0xBEEF));
    }

    /// <summary>
    /// Schließt das Widget: SC_CLOSE (2 s Grace), dann Kill als Notausstieg —
    /// eingefrorene Fenster lassen sich sonst nicht beenden.
    /// </summary>
    private static void ForceCloseWidget(WindowWidget widget, IntPtr hwnd)
    {
        _ = SendMessage(hwnd, 0x0112, new IntPtr(0xF060), IntPtr.Zero); // SC_CLOSE
        Stopwatch grace = Stopwatch.StartNew();
        while (!widget.IsDisposed && grace.ElapsedMilliseconds < DragCloseGraceMs)
        {
            Thread.Sleep(50);
        }

        if (!widget.IsDisposed)
        {
            Console.WriteLine("[DRAG-REPRO] widget did not close within grace — killing process");
            s_report.AppendLine("[DRAG-REPRO] widget did not close within grace — killing process");
            try
            {
                using Process? self = Process.GetCurrentProcess();
                self.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process-Kill: wir sind selbst das Ziel — Exit tritt ein.
            }
        }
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

    // ── P/Invoke-Rest ─────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    // Alias, damit GetWindowRectNative den DllImport-Block-Header nicht bricht.
    private static bool GetWindowRectNative(IntPtr hWnd, out RECT lpRect) => GetWindowRect(hWnd, out lpRect);
}