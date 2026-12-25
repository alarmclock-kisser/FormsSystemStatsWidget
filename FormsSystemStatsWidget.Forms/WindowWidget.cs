using FormsSystemStatsWidget.Core;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Windows.Forms.Timer;

namespace FormsSystemStatsWidget.Forms
{
    [SupportedOSPlatform("windows")]
    public partial class WindowWidget : Form
    {
        private const int MultiGpuClientHeight = 271;
        private const int SingleGpuClientHeight = 223;
        private const long MetricsDirectoryQuotaBytes = 100L * 1024L * 1024L;
        private const long MetricsCurrentFileSoftQuotaBytes = 96L * 1024L * 1024L;
        private const int MetricsQuotaCheckSampleCount = 30;
        private static readonly Encoding RecordingCsvEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        private int _updateIntervalMs = 420;
        private Color _diagramColor = Color.White;
        private Color? _percentageColor = Color.BlueViolet;
        private LoopDetectionService _loopDetectionService;

        public bool AppendGenerationStats => this.printGenerationStatsToolStripMenuItem.Checked;


        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern int SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern int GetLayeredWindowAttributes(IntPtr hwnd, out uint crKey, out byte bAlpha, out uint dwFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern int GetWindowLong(IntPtr hwnd, int nIndex);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern int SetWindowLong(IntPtr hwnd, int nIndex, int dwNewLong);

        internal const int GWL_EXSTYLE = -20;
        internal const int WS_EX_LAYERED = 0x80000;

        // ── Click-Through / No-Window-Handle window-mode plumbing ─────────────
        // UnhookWindowsHookEx / CallNextHookEx / SetWindowPos existieren bereits
        // über den CustomKeymapper- bzw. Llama-Partial. SetWindowsHookEx gibt es
        // dort nur für LowLevelKeyboardProc — hier eine kursorische Deklaration
        // für den Mouse-Hook, damit beide Signaturen koexistieren.
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
        private static extern IntPtr SetWindowsHookExMouseLL(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_NCLBUTTONDOWN = 0x00A2;
        private const int HTCAPTION = 0x02;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_SHIFT = 0x10;
        private const int VK_RBUTTON = 0x02;
        private const int WH_MOUSE_LL = 14;
        // WH_KEYBOARD_LL / WM_KEYDOWN / WM_KEYUP / WM_SYSKEYDOWN / WM_SYSKEYUP /
        // LowLevelKeyboardProc / SetWindowsHookEx(keyboard) / CallNextHookEx /
        // UnhookWindowsHookEx kommen aus dem CustomKeymapper-Partial (gleiche
        // Partial-Klasse, keine doppelten Definitionen nötig).

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        // Click-Through (WS_EX_TRANSPARENT) + Modifier-Bypass + drag-anywhere state
        private bool _clickThroughEnabled;
        private bool _noWindowHandleEnabled;
        private Keys _clickThroughModifierKey = Keys.Control;
        private IntPtr _clickThroughModifierHook = IntPtr.Zero;
        private LowLevelMouseProc? _clickThroughModifierHookProc;

        // (e) WH_KEYBOARD_LL-Hook: Modifier down/up wird SOFORT ausgewertet,
        // auch wenn sich die Maus seit dem letzten Move-Event nicht bewegt hat.
        private IntPtr _clickThroughModifierKeyHook = IntPtr.Zero;
        private LowLevelKeyboardProc? _clickThroughModifierKeyHookProc;

        // (d)+(f) Zustand um den FormBorderStyle-Wechsel herum: Handle-Recreate
        // verwirft Layered-Attributes (Opacity!), Min/Max-Flags und ExStyle.
        private FormBorderStyle? _savedFormBorderStyle;

        // (c) Drag-anywhere über Kind-Controls (pictureBox_cpu, Ladebalken):
        // Ein IMessageFilter im Application-Message-Loop sieht JEDE Nachricht
        // VOR der Disposition. WM_LBUTTONDOWN, dessen HWND ein Kind des Widgets
        // ist, wird VOR der Disposition geschluckt: der Klick zählt weiter als
        // Klick auf dem Kind (BeginInvoke-Deferral), während die Fenster-Move-
        // Loop via WM_NCLBUTTONDOWN/HTCAPTION startet — Windows' Move-Loop zieht
        // dann das Top-Level-Fenster in Echtzeit mit.
        // (Ein Control.MouseDown-Ansatz greift nicht: im HTCAPTION-Modus fängt
        // die Form-WndProc den Treffer per WM_NCHITTEST ab, bevor das
        // Kind-WndProc den Klick je sieht.)
        private IMessageFilter? _childDragMessageFilter;

        // (c) Replay-Guard: BeginChildControlDrag postet das WM_LBUTTONDOWN per
        // PostMessage erneut an das Kind, damit der Klick dort Zaählt (Tooltip,
        // Hover, Focus). Der Repost läuft wieder durch denselben Message-Loop —
        // normalerweise verschluckt ihn die Windows-Move-Loop (sie umgeht den
        // manageden Filter), erreicht er doch einmal den Filter, lässt ihn der
        // Guard genau einmal durch, statt die Drag-Deferral erneut zu starten
        // (Post-Kaskade + verschachtelte Move-Loops). Wird direkt vor dem Post
        // scharf geschaltet und direkt nach Ende der Move-Loop wieder gelöscht.
        private int _childDragReplayPending;
        private bool _maximizeBoxSaved;
        private bool _minimizeBoxSaved;
        private int _keepMenuOpenDepth;

        // Helper methods for monitor and dock state detection
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point pt, uint dwFlags);

        internal const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
        internal const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        private static MONITORINFO _monitorInfo = new MONITORINFO();

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private readonly Timer UpdateTimer;
        private float FontSizeScale;
        private GpuStats? Gpu;
        private GpuStats? Gpu2 = null;
        private DynamicGradientProgressBar? _progRam;
        private DynamicGradientProgressBar? _progVram;
        private DynamicGradientProgressBar? _progVram2;
        private ToolTip? _barToolTip;
        private DynamicGradientProgressBar? _hoveredGpuBar;
        private readonly Queue<BarHistory.RamSample> _ramHistory = new();
        private readonly Queue<BarHistory.GpuSample> _gpu1History = new();
        private readonly Queue<BarHistory.GpuSample> _gpu2History = new();
        private double _lastRamTotalGb;
        private double _lastRamUsedGb;
        private volatile bool _closing = false;
        private int _tickInProgress = 0;
        private CancellationTokenSource? _recordingCancellationTokenSource;
        private Task? _recordingTask;
        internal static readonly TimeSpan TopTasksSamplingInterval = TimeSpan.FromMilliseconds(1200);
        private IReadOnlyList<(string processName, double cpuPercent)> _cachedTopTasks = Array.Empty<(string processName, double cpuPercent)>();
        private DateTime _lastTopTasksSampleUtc = DateTime.MinValue;
        private DateTime _lastTickDiagnosticsUtc = DateTime.MinValue;
        private DebugConsoleForm? _debugConsoleForm;
        private WidgetPersistentSettings _persistentSettings = new();
        private bool _explicitWidgetCloseRequested;
        private bool _onnxSettingsInitialized;
        private bool _refreshingOnnxModels;
        private bool _onnxPythonEnvironmentCheckCompleted;
        private bool _onnxPythonEnvironmentReady;
        private Process? _llamaServerProcess;
        private string? _activeCmdWindowTitle;
        private readonly HashSet<Keys> _processingKeys = [];
        private static readonly Regex TokensPerSecondRegex = MyRegex();
        private double _lastStdOutTokensPerSecond;
        private DateTime _lastStdOutTokensPerSecondUtc = DateTime.MinValue;

        private const int WmSysCommand = 0x0112;
        private const int ScClose = 0xF060;

        internal static float CustomOpacity { get; private set; }

        public WindowWidget()
        {
            this.KeyPreview = true;
            this.InitializeComponent();
            this.InitializeRemoteMenu();
            this.DoubleBuffered = true;
            this._persistentSettings = WidgetPersistentSettingsStore.Load();
            this.InitializeCloudIpSyncMenu();
            // Initialize FontSizeScale from persistent settings (default 1.0f if not set)
            this.FontSizeScale = this._persistentSettings.FontSizeScale != 0f ? this._persistentSettings.FontSizeScale : 1.0f;
            // Initialize LoopDetectionService
            this._loopDetectionService = new LoopDetectionService(new LoopDetectionConfig
            {
                Enabled = this._persistentSettings.LoopDetectionEnabled,
                TriggerAfter = this._persistentSettings.LoopDetectionTriggerAfter,
                DetectionWindow = this._persistentSettings.LoopDetectionWindow,
                SimilarityThreshold = this._persistentSettings.LoopDetectionSimilarityThreshold,
                InterjectionEnabled = this._persistentSettings.LoopInterjectionEnabled,
                InterjectionMessage = this._persistentSettings.LoopInterjectionMessage,
                MaxInterjections = this._persistentSettings.LoopMaxInterjections,
                AbortEnabled = this._persistentSettings.LoopAbortEnabled,
                AbortAfterInterjections = this._persistentSettings.LoopAbortAfterInterjections
            });
            LlamaOllamaBridge.LoopDetectionConfig = this._loopDetectionService.GetConfig();
            // Hook loop detection menu events
            this.HookLoopDetectionMenuEvents();
            Logger.MessageLogged += this.HandleLoggerMessageLogged;
            this.ApplyApplicationIcon();
            this.ConfigureContextMenuAutoCloseBehavior();

            this.InitializeProgressBars();
            this.UpdateTimer = this.InitializeUpdateTimer();
            this.InitializeGpuSelection();
            this.InitializeWidgetMouseHandlers();

            // Restore window position from persistent settings + sanity check to ensure it's not off-screen
            if (this._persistentSettings.WidgetPosition != Point.Empty)
            {
                Rectangle screenBounds = Screen.FromPoint(this._persistentSettings.WidgetPosition).Bounds;
                Size widgetSize = this.Size;
                Point adjustedPosition = this._persistentSettings.WidgetPosition;
                if (adjustedPosition.X < screenBounds.Left)
                {
                    adjustedPosition.X = screenBounds.Left;
                }
                else if (adjustedPosition.X + widgetSize.Width > screenBounds.Right)
                {
                    adjustedPosition.X = screenBounds.Right - widgetSize.Width;
                }
                if (adjustedPosition.Y < screenBounds.Top)
                {
                    adjustedPosition.Y = screenBounds.Top;
                }
                else if (adjustedPosition.Y + widgetSize.Height > screenBounds.Bottom)
                {
                    adjustedPosition.Y = screenBounds.Bottom - widgetSize.Height;
                }
                this.StartPosition = FormStartPosition.Manual;
                this.Location = adjustedPosition;
            }

            // Restore monitor ID from persistent settings
            this._persistentSettings.WidgetMonitorId = this._persistentSettings.WidgetMonitorId != 0 
                ? this._persistentSettings.WidgetMonitorId 
                : 0; // Will be adjusted after position restore

            // Hook event for when Form is moved, to update the position in persistent settings
            this.Move += (sender, e) =>
            {
                if (!this._explicitWidgetCloseRequested)
                {
                    this._persistentSettings.WidgetPosition = this.Location;
                    
                    // Determine which monitor the window is on
                    this._persistentSettings.WidgetMonitorId = this.GetMonitorIdFromLocation(this.Location);
                    
                    // Determine dock state (document, floating, fullscreen, etc.)
                    this._persistentSettings.WidgetDockState = this.GetDockStateFromBounds(this.Bounds);
                }
            };

            // Save actually when HandleDestroyed
            this.FormClosing += (sender, e) =>
            {
                this.SavePersistentSettings();
            };

            // Hook KeyDown event for font size toggling with Ctrl key
            this.KeyDown += (sender, e) =>
            {
                // Ctrl + Plus: zoom in
                if (e.Control && e.KeyCode == Keys.Add)
                {
                    this.FontSizeScale = Math.Min(2.0f, this.FontSizeScale + 0.1f);
                    this._persistentSettings.FontSizeScale = this.FontSizeScale;
                    this.ApplyFontSizeScale();
                }
                // Ctrl + Minus: zoom out
                else if (e.Control && e.KeyCode == Keys.Subtract)
                {
                    this.FontSizeScale = Math.Max(0.5f, this.FontSizeScale - 0.1f);
                    this._persistentSettings.FontSizeScale = this.FontSizeScale;
                    this.ApplyFontSizeScale();
                }
                // Ctrl + 0: reset to default size
                else if (e.Control && (e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0))
                {
                    this.FontSizeScale = 1.0f;
                    this._persistentSettings.FontSizeScale = this.FontSizeScale;
                    this.ApplyFontSizeScale();
                }
            };

            // Hook MouseWheel event for Ctrl+MouseWheel zoom
            this.MouseWheel += (sender, e) =>
            {
                if (Control.ModifierKeys == Keys.Control && e.Delta != 0)
                {
                    if (e.Delta > 0)
                    {
                        this.FontSizeScale = Math.Min(2.0f, this.FontSizeScale + 0.1f);
                    }
                    else
                    {
                        this.FontSizeScale = Math.Max(0.5f, this.FontSizeScale - 0.1f);
                    }
                    this._persistentSettings.FontSizeScale = this.FontSizeScale;
                    this.ApplyFontSizeScale();
                }
            };

            try { TrafficStats.Init(); }
            catch { }

            if (Directory.Exists(this._persistentSettings.GgufModelDirectory))
            {
                LlamaCppModelLoader.GgufModelsDirectory = Path.GetFullPath(this._persistentSettings.GgufModelDirectory);
            }
            this.InitializeLlamaUiSelections();
            this.InitializeBridgeSamplingSettingsFromUi();

            this.smartPromptOptimizationsToolStripMenuItem.Checked = SmartPromptOptimizationSettings.IsEnabled;
            this.toolStripTextBox_promptSafetyRatio.Text = SmartPromptOptimizationSettings.PromptSafetyRatio.ToString("0.00", CultureInfo.InvariantCulture);
            this.toolStripTextBox_smartBudgetRatio.Text = SmartPromptOptimizationSettings.SmartBudgetRatio.ToString("0.00", CultureInfo.InvariantCulture);
            this.toolStripTextBox_largeMessageThresholdChars.Text = SmartPromptOptimizationSettings.LargeMessageThresholdChars.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_skeletonMaxLines.Text = SmartPromptOptimizationSettings.SkeletonMaxLines.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_focusKeywordLimit.Text = SmartPromptOptimizationSettings.FocusKeywordLimit.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_tailKeepBonusChars.Text = SmartPromptOptimizationSettings.TailKeepBonusChars.ToString(CultureInfo.InvariantCulture);

            this.EnsureModelLoadBatsDirectory();

            this.BuildOnnxParameterSubmenus();
            this.BuildAsrSubMenu();
            this.ApplyAsrPersistentSettings();
            this.ConfigureWindowModeAndContextMenuKeepOpen();
            this.ApplyPersistentSettings();

            // Python-Env für ONNX-Genai-Server initial checken (einmalig am Startup)
            _ = this.CheckOnnxPythonEnvironmentAtStartupAsync();
        }

        /// <summary>
        /// Einmaliger Python-Env-Check am Widget-Startup. Ein bereits laufender
        /// Server bleibt unabhängig vom Ergebnis sofort beendbar.
        /// </summary>
        private async Task CheckOnnxPythonEnvironmentAtStartupAsync()
        {
            try
            {
                bool success = await this.EnsureOnnxPythonEnvironmentAsync(showProgress: true);

                // UI-Update auf dem UI-Thread
                this.Invoke((System.Windows.Forms.MethodInvoker)delegate
                {
                    this._onnxPythonEnvironmentCheckCompleted = true;
                    this._onnxPythonEnvironmentReady = success;
                    this.UpdateOnnxGenaiServerMenuState();

                    if (success)
                    {
                        Logger.Log("[ONNX] Python env check succeeded. ONNX loader entry enabled.");
                    }
                    else
                    {
                        Logger.Log("[ONNX] Python env check failed. Loading is disabled unless an ONNX server is already running; Kill remains available.");
                    }
                });
            }
            catch (Exception ex)
            {
                this.Invoke((System.Windows.Forms.MethodInvoker)delegate
                {
                    this._onnxPythonEnvironmentCheckCompleted = true;
                    this._onnxPythonEnvironmentReady = false;
                    this.UpdateOnnxGenaiServerMenuState();
                    Logger.Log($"[ONNX] Python-Env-Check Exception: {ex.Message}. ONNX-Loader-Eintrag deaktiviert.");
                });
            }
        }

        private void InitializeProgressBars()
        {
            this._progRam = new DynamicGradientProgressBar { Name = "progRam" };
            this._progRam.Size = this.progressBar_ram.Size;
            this._progRam.Location = this.progressBar_ram.Location;

            this._progVram = new DynamicGradientProgressBar { Name = "progVram" };
            this._progVram.Size = this.progressBar_vram.Size;
            this._progVram.Location = this.progressBar_vram.Location;

            this._progVram2 = new DynamicGradientProgressBar { Name = "progVram2" };
            this._progVram2.Size = this.progressBar_vram2.Size;
            this._progVram2.Location = this.progressBar_vram2.Location;

            this.Controls.Add(this._progRam);
            this.Controls.Add(this._progVram);
            this.Controls.Add(this._progVram2);

            this.progressBar_ram.Visible = false;
            this.progressBar_vram.Visible = false;
            this.progressBar_vram2.Visible = false;

            this._barToolTip = new ToolTip
            {
                AutoPopDelay = 15000,
                InitialDelay = 400,
                ReshowDelay = 200,
                ShowAlways = true,
                UseFading = false,
            };
            this._barToolTip.SetToolTip(this._progRam, "RAM (last 5 min)\nno data yet");
            this._barToolTip.SetToolTip(this._progVram, "GPU (last 5 min)\nno data yet");
            this._barToolTip.SetToolTip(this._progVram2, "GPU2 (last 5 min)\nno data yet");

            // Tooltip just-in-time auffrischen, damit Hover immer den aktuellen 5-Min-Stand zeigt.
            // MouseMove: laufend beim Bewegen; MouseHover: kurz vor dem Aufpoppen (erfasst auch
            // einen erst nach dem Anhalten gedrückten Strg); Tastendruck: Strg-Wechsel über Balken.
            this._progRam.MouseMove += (s, e) => this.RefreshRamToolTip();
            this._progVram.MouseMove += (s, e) => this.RefreshGpuToolTips();
            this._progVram2.MouseMove += (s, e) => this.RefreshGpuToolTips();
            this._progRam.MouseHover += (s, e) => this.RefreshRamToolTip();
            this._progVram.MouseHover += (s, e) => this.RefreshGpuToolTips();
            this._progVram2.MouseHover += (s, e) => this.RefreshGpuToolTips();
            this._progVram.MouseEnter += (s, e) => this._hoveredGpuBar = this._progVram;
            this._progVram2.MouseEnter += (s, e) => this._hoveredGpuBar = this._progVram2;
            this._progVram.MouseLeave += (s, e) => this.ClearHoveredGpuBar(this._progVram);
            this._progVram2.MouseLeave += (s, e) => this.ClearHoveredGpuBar(this._progVram2);
            this.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.ControlKey && this._hoveredGpuBar is not null)
                {
                    this.RefreshGpuToolTips();
                }
            };
            this.KeyUp += (s, e) =>
            {
                if (e.KeyCode == Keys.ControlKey && this._hoveredGpuBar is not null)
                {
                    this.RefreshGpuToolTips();
                }
            };
        }

        private void ClearHoveredGpuBar(DynamicGradientProgressBar? bar)
        {
            if (ReferenceEquals(this._hoveredGpuBar, bar))
            {
                this._hoveredGpuBar = null;
            }
        }

        private static bool IsCtrlHeldForBarToolTip() => (Control.ModifierKeys & Keys.Control) == Keys.Control;

        private string BuildCombinedGpuToolTipText()
        {
            DateTime nowUtc = DateTime.UtcNow;
            var combined = BarHistory.ComputeCombinedGpuStats(this._gpu1History, this._gpu2History, nowUtc, BarHistory.DefaultWindow);
            (double used1, double total1) = this.GetCurrentGpuVramGb(this.Gpu);
            (double used2, double total2) = this.GetCurrentGpuVramGb(this.Gpu2);
            int gpuCount = this.Gpu2 != null ? 2 : 1;
            return BarHistory.BuildCombinedGpuToolTip(combined, gpuCount, used1 + used2, total1 + total2, BarHistory.DefaultWindow);
        }

        private void RefreshRamToolTip()
        {
            if (this._barToolTip is null || this._progRam is null)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            var stats = BarHistory.ComputeRamStats(this._ramHistory, nowUtc, BarHistory.DefaultWindow);
            string text = BarHistory.BuildRamToolTip(stats, this._lastRamTotalGb, this._lastRamUsedGb, BarHistory.DefaultWindow);
            this._barToolTip.SetToolTip(this._progRam, text);
        }

        private void RefreshGpuToolTips()
        {
            if (this._barToolTip is null)
            {
                return;
            }

            // Strg + Hover auf einem beliebigen GPU-Balken => Gesamt-Tooltip für alle GPUs.
            if (IsCtrlHeldForBarToolTip() && this._progVram is not null)
            {
                string combinedText = this.BuildCombinedGpuToolTipText();
                this._barToolTip.SetToolTip(this._progVram, combinedText);
                if (this._progVram2 is not null)
                {
                    this._barToolTip.SetToolTip(this._progVram2, combinedText);
                }

                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (this._progVram is not null)
            {
                var stats1 = BarHistory.ComputeGpuStats(this._gpu1History, nowUtc, BarHistory.DefaultWindow);
                (double used1, double total1) = this.GetCurrentGpuVramGb(this.Gpu);
                this._barToolTip.SetToolTip(this._progVram, BarHistory.BuildGpuToolTip(stats1, "GPU", used1, total1, BarHistory.DefaultWindow));
            }

            if (this._progVram2 is not null)
            {
                var stats2 = BarHistory.ComputeGpuStats(this._gpu2History, nowUtc, BarHistory.DefaultWindow);
                (double used2, double total2) = this.GetCurrentGpuVramGb(this.Gpu2);
                this._barToolTip.SetToolTip(this._progVram2, BarHistory.BuildGpuToolTip(stats2, "GPU2", used2, total2, BarHistory.DefaultWindow));
            }
        }

        private (double usedGb, double totalGb) GetCurrentGpuVramGb(GpuStats? gpu)
        {
            if (gpu is null)
            {
                return (0, 0);
            }

            try
            {
                double total = Math.Round(gpu.GetTotalVramBytes() / 1_073_741_824.0, 3);
                double used = Math.Round(gpu.GetUsedVramBytes() / 1_073_741_824.0, 3);
                if (total < 0)
                {
                    total = 0;
                }

                if (used < 0)
                {
                    used = 0;
                }

                return (used, total);
            }
            catch
            {
                return (0, 0);
            }
        }

        private void RecordBarHistories(double ramUsedGb, double gpuUsagePct, double gpuWatts, double vramUsedGb, double vramTotalGb)
        {
            DateTime nowUtc = DateTime.UtcNow;

            this._ramHistory.Enqueue(new BarHistory.RamSample(nowUtc, ramUsedGb));
            BarHistory.PruneOlderThan(this._ramHistory, s => s.Utc, nowUtc, BarHistory.DefaultWindow);

            this._gpu1History.Enqueue(new BarHistory.GpuSample(nowUtc, gpuUsagePct, gpuWatts, vramUsedGb, vramTotalGb));
            BarHistory.PruneOlderThan(this._gpu1History, s => s.Utc, nowUtc, BarHistory.DefaultWindow);

            if (this.Gpu2 != null)
            {
                double gpu2LoadPct;
                double gpu2Watts;
                try
                {
                    gpu2LoadPct = this.Gpu2.CurrentLoad01 * 100.0;
                    gpu2Watts = this.Gpu2.CurrentPowerWatts ?? 0.0;
                }
                catch
                {
                    gpu2LoadPct = 0;
                    gpu2Watts = 0;
                }

                (double gpu2UsedGb, double gpu2TotalGb) = this.GetCurrentGpuVramGb(this.Gpu2);
                this._gpu2History.Enqueue(new BarHistory.GpuSample(nowUtc, gpu2LoadPct, gpu2Watts, gpu2UsedGb, gpu2TotalGb));
                BarHistory.PruneOlderThan(this._gpu2History, s => s.Utc, nowUtc, BarHistory.DefaultWindow);
            }
            else if (this._gpu2History.Count > 0)
            {
                this._gpu2History.Clear();
            }

            this.RefreshRamToolTip();
            this.RefreshGpuToolTips();
        }

        private Timer InitializeUpdateTimer()
        {
            var timer = new Timer();
            timer.Interval = this._updateIntervalMs;
            timer.Tick += (sender, e) => this.SaveCmdWindowSettings();
            timer.Tick += this.Timer_Tick;
            timer.Start();
            return timer;
        }

        private void InitializeGpuSelection()
        {
            int gpuCount = GpuStats.GpuCount;
            
            if (gpuCount <= 0)
            {
                // No GPUs detected - don't create any GpuStats instances
                this.ApplyGpuLayout();
                return;
            }

            // Create first GPU
            this.Gpu = new GpuStats(0);
            
            // Create second GPU if available
            if (gpuCount > 1)
            {
                this.Gpu2 = new GpuStats(1);
            }

            this.ApplyGpuLayout();
        }

        private void InitializeWidgetMouseHandlers()
        {
            this.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    this.DragDiag("legacy MouseDown", $"button=Left dragAnywhere={this.IsDragAnywhereEnabled} captureBefore={this.Capture}");
                    this.Capture = false;
                    Message m = Message.Create(this.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
                    this.DragDiag("legacy MouseDown", "calling WndProc(0xA1/HTCAPTION, lParam=0) synchronously");
                    this.WndProc(ref m);
                    this.DragDiag("legacy MouseDown", "WndProc(0xA1) returned");
                    return;
                }

                if (e.Button == MouseButtons.Right)
                {
                    this.contextMenuStrip_widget.Show(this, e.Location);
                }
            };
        }

        private int GetMonitorIdFromLocation(Point location)
        {
            try
            {
                IntPtr monitor = MonitorFromPoint(location, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero)
                {
                    // Get the monitor name to use as a unique identifier
                    // We'll use a hash of the monitor handle as the ID
                    int monitorId = Math.Abs(monitor.GetHashCode() % 10000);
                    return monitorId;
                }
            }
            catch { }
            return 0; // Default to primary monitor
        }

        private int GetDockStateFromBounds(Rectangle bounds)
        {
            return GetDockStateFromBounds(bounds, Screen.FromRectangle(bounds).WorkingArea);
        }

        internal static int GetDockStateFromBounds(Rectangle bounds, Rectangle screen)
        {
            int tolerance = Math.Max(10, SystemInformation.BorderSize.Width * 2);
            
            // Check if window is maximized/fullscreen
            if (bounds.Width >= screen.Width * 0.9 && bounds.Height >= screen.Height * 0.9)
            {
                return 1; // fullscreen
            }
            
            // Check if window is docked to left half
            if (Math.Abs(bounds.X - screen.Left) <= tolerance && Math.Abs(bounds.Y - screen.Top) <= tolerance &&
                bounds.Width <= screen.Width * 0.55 && bounds.Height >= screen.Height * 0.9)
            {
                return 2; // half-left
            }
            
            // Check if window is docked to right half
            if (Math.Abs(bounds.Right - screen.Right) <= tolerance && Math.Abs(bounds.Y - screen.Top) <= tolerance &&
                bounds.Width <= screen.Width * 0.55 && bounds.Height >= screen.Height * 0.9)
            {
                return 3; // half-right
            }
            
            // Check if window is docked to top half
            if (Math.Abs(bounds.Y - screen.Top) <= tolerance && Math.Abs(bounds.X - screen.Left) <= tolerance &&
                bounds.Height <= screen.Height * 0.55 && bounds.Width >= screen.Width * 0.9)
            {
                return 4; // half-top
            }
            
            // Check if window is docked to bottom half
            if (Math.Abs(bounds.Bottom - screen.Bottom) <= tolerance && Math.Abs(bounds.X - screen.Left) <= tolerance &&
                bounds.Height <= screen.Height * 0.55 && bounds.Width >= screen.Width * 0.9)
            {
                return 5; // half-bottom
            }
            
            return 0; // floating/default
        }

        private void ApplyFontSizeScale()
        {
            try
            {
                // Apply the font size scale to the form and its controls
                float scaleFactor = this.FontSizeScale;
                
                // Update default font size if needed
                foreach (Control ctrl in this.Controls)
                {
                    if (ctrl.Font != null)
                    {
                        float newSize = ctrl.Font.Size * scaleFactor;
                        ctrl.Font = new System.Drawing.Font(ctrl.Font.FontFamily, newSize, ctrl.Font.Style, ctrl.Font.Unit);
                    }
                }
                
                // Update context menu strip font
                if (this.contextMenuStrip_widget != null)
                {
                    float newMenuSize = this.contextMenuStrip_widget.Font.Size * scaleFactor;
                    this.contextMenuStrip_widget.Font = new System.Drawing.Font(this.contextMenuStrip_widget.Font.FontFamily, newMenuSize, this.contextMenuStrip_widget.Font.Style);
                }
            }
            catch { }
        }

        private void InitializeLlamaUiSelections()
        {
            this.PopulateDriveSelections();
            this.ApplyDriveSpeedTestSettingTexts();

            this.RefreshGgufModels();

            this.InitializeSplitModeDefaults();
        }

        private void InitializeSplitModeDefaults()
        {
            this.toolStripComboBox_splitMode.SelectedIndex = 0;
            if (this.Gpu2 == null || this.Gpu2.GetTotalVramBytes() <= 1)
            {
                return;
            }

            this.toolStripComboBox_splitMode.SelectedIndex = 2;
            this.toolStripMenuItem_tensorSplit.Enabled = true;
            this.toolStripTextBox_tensorSplit.Enabled = true;

            long gpu1VramGb = this.Gpu != null ? (long) Math.Round(this.Gpu.GetTotalVramBytes() / 1_073_741_824.0) : 0;
            long gpu2VramGb = this.Gpu2 != null ? (long) Math.Round(this.Gpu2.GetTotalVramBytes() / 1_073_741_824.0) : 0;
            this.toolStripTextBox_tensorSplit.Text = gpu1VramGb > 0 && gpu2VramGb > 0
                ? $"{gpu1VramGb},{gpu2VramGb}"
                : string.Empty;
        }

        private void InitializeBridgeSamplingSettingsFromUi()
        {
            LlamaOllamaBridge.UserDefinedTemperature = double.TryParse(this.toolStripTextBox_temperature.Text, out double temperature) ? temperature : 0.3;
            LlamaOllamaBridge.UserDefinedRepetitionPenalty = double.TryParse(this.toolStripTextBox_repetationPenalty.Text, out double repetitionPenalty) ? repetitionPenalty : 1.1;
            LlamaOllamaBridge.UserDefinedTopP = double.TryParse(this.toolStripTextBox_topP.Text, out double topP) ? topP : 0.9;
            LlamaOllamaBridge.UserDefinedMinP = double.TryParse(this.toolStripTextBox_minP.Text, out double minP) ? minP : 0.1;
            LlamaOllamaBridge.UserDefinedTopK = int.TryParse(this.toolStripTextBox_topK.Text, out int topK) ? topK : 40;
        }

        private void EnsureModelLoadBatsDirectory()
        {
            string batsDirectory = GetModelLoadBatsDirectory();
            Directory.CreateDirectory(batsDirectory);

            string[] legacyDirectories =
            [
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "llama.cpp_load_BATs"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ressources", "LlamaCppLoad_BATs")
            ];

            foreach (string legacyDirectory in legacyDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(legacyDirectory) || string.Equals(Path.GetFullPath(legacyDirectory), Path.GetFullPath(batsDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string sourcePath in Directory.EnumerateFiles(legacyDirectory, "*.bat"))
                {
                    string destinationPath = Path.Combine(batsDirectory, Path.GetFileName(sourcePath));
                    if (!File.Exists(destinationPath))
                    {
                        File.Copy(sourcePath, destinationPath);
                    }
                }
            }
        }

        private static string GetModelLoadBatsDirectory() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FSSWidget",
            "llama.cpp_load_BATs");

        private void ApplyPersistentSettings()
        {
            this._updateIntervalMs = Math.Max(50, this._persistentSettings.UpdateIntervalMs);
            this.UpdateTimer.Interval = this._updateIntervalMs;
            this.toolStripTextBox_interval.Text = this._updateIntervalMs.ToString(CultureInfo.InvariantCulture);

            this.toolStripTextBox_diagramColor.Text = this._persistentSettings.DiagramColorHex;
            this.toolStripTextBox_percentageColor.Text = this._persistentSettings.PerCorePercentColor;

            this.showUsageToolStripMenuItem.Checked = this._persistentSettings.ShowPerCorePercent;
            this.toolStripTextBox_percentageColor.Enabled = this.showUsageToolStripMenuItem.Checked;
            this.remoteAllowAllConnectionsToolStripMenuItem.Checked = this._persistentSettings.RemoteAllowAllConnections;

            this.alwaysOnTopToolStripMenuItem.Checked = this._persistentSettings.AlwaysOnTop;
            this.TopMost = this._persistentSettings.AlwaysOnTop;

            this.toolStripTextBox_threshold.Text = this._persistentSettings.TrafficThresholdText;

            this.showTokenssToolStripMenuItem.Checked = this._persistentSettings.ShowTokensPerSecond;

            this.toolStripMenuItem_visuallyFormatLog.Checked = this._persistentSettings.DebugConsoleFormattedLog;
            this.toolStripMenuItem_includeRawChunksLog.Checked = this._persistentSettings.DebugConsoleIncludeRawChunks;
            this.toolStripMenuItem_logGenerationSpeed.Checked = this._persistentSettings.DebugConsoleLogGenerationSpeed;
            this.toolStripMenuItem_hideCmd.Checked = this._persistentSettings.HideCmd;
            this.toolStripTextBox_onnxModelRootDir.Text = this._persistentSettings.OnnxModelRootDirectory;
            this.toolStripTextBox_onnxContextLength.Text = this._persistentSettings.OnnxContextLength.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_onnxMaxTokens.Text = this._persistentSettings.OnnxMaxTokens.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_onnxTemperature.Text = this._persistentSettings.OnnxTemperature.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_onnxTopP.Text = this._persistentSettings.OnnxTopP.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_onnxTopK.Text = this._persistentSettings.OnnxTopK.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_onnxRepeatPenalty.Text = this._persistentSettings.OnnxRepeatPenalty.ToString(CultureInfo.InvariantCulture);
            string persistedEp = this._persistentSettings.OnnxExecutionProvider;
            int epIndex = this.toolStripComboBox_onnxExecutionProvider.Items.IndexOf(persistedEp);
            this.toolStripComboBox_onnxExecutionProvider.SelectedIndex = epIndex >= 0 ? epIndex : -1;
            if (epIndex < 0)
            {
                this.toolStripComboBox_onnxExecutionProvider.Text = string.Empty;
            }

            this.toolStripMenuItem_onnxHideCmd.Checked = this._persistentSettings.OnnxHideConsole;

            this.ApplyOnnxSubmenuSettings();

            this.toolStripTextBox_opacity.Text = this._persistentSettings.WindowOpacity.ToString() + "%";
            this.toolStripTextBox_opacity_KeyDown(this.toolStripTextBox_opacity, new KeyEventArgs(Keys.Enter));
            this.toolStripTextBox_contextSize.Text = this._persistentSettings.ContextSize.ToString();
            this.toolStripTextBox_batchSize.Text = this._persistentSettings.BatchSize.ToString();
            this.toolStripTextBox_gpuLayersCount.Text = this._persistentSettings.GpuLayersCount.ToString();
            this.toolStripMenuItem_noWarmup.Checked = this._persistentSettings.NoWarmup;
            this.toolStripMenuItem_fitMode.Checked = this._persistentSettings.FitMode;
            this.KVoffload_ToolStripMenuItem.Checked = this._persistentSettings.KvOffload;
            this.toolStripComboBox_cacheType.Text = this._persistentSettings.KvCacheType;
            this.toolStripMenuItem_toolCalls.Checked = this._persistentSettings.LlamaServerToolCalling;
            this.toolStripTextBox_temperature.Text = this._persistentSettings.Temperature.ToString("0.0000", CultureInfo.InvariantCulture);
            this.toolStripTextBox_repetationPenalty.Text = this._persistentSettings.RepetitionPenalty.ToString("0.0000", CultureInfo.InvariantCulture);
            this.toolStripMenuItem_thinking.Checked = this._persistentSettings.Thinking;
            this.toolStripTextBox_reasoningBudget.Text = this._persistentSettings.ReasoningBudget.ToString();
            this.toolStripTextBox_additionalArgs.Text = this._persistentSettings.AdditionalLoadArgs;
            this.toolStripTextBox_additionalArgs_KeyDown(this.toolStripTextBox_additionalArgs, new KeyEventArgs(Keys.Enter));
            this.toolStripTextBox_presencePenalty.Text = this._persistentSettings.PresencePenalty.ToString("0.0000", CultureInfo.InvariantCulture);
            this.toolStripComboBox_reasoningEffort.Text = this._persistentSettings.ReasoningEffort;
            this.toolStripMenuItem_loadMmproj.Checked = this.toolStripMenuItem_loadMmproj.Enabled && this._persistentSettings.LoadMmproj;
            this.toolStripMenuItem_specDraft.Checked = this.toolStripMenuItem_specDraft.Enabled && this._persistentSettings.LoadSpecDraft;
            this.toolStripTextBox_specDraftNMax.Text = this._persistentSettings.SpecDraftNMax.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_specDraftPMin.Text = this._persistentSettings.SpecDraftPMin.ToString("0.##", CultureInfo.InvariantCulture);
            this.printGenerationStatsToolStripMenuItem.Checked = this._persistentSettings.PrintGenerationStats;
            this.injectToolCallingRulesToolStripMenuItem.Checked = this._persistentSettings.InjectStrictToolCallingRules;
            this.toolStripTextBox_injectToolCallingRules.Text = this._persistentSettings.StrictToolCallingRulesInjectionPrompt.Trim();
            this.toolStripTextBox_additionalCopilotSystemPrompt.Text = this._persistentSettings.AdditionalCopilotSystemPrompt.Trim();
            this.extendCopilotSystemPromptToolStripMenuItem.Checked = this._persistentSettings.ExtendCopilotSystemPrompt;
            this.toolStripMenuItem_appendParams.Checked = this._persistentSettings.AppendParams;
            this.toolStripMenuItem_trimThinkingBlocks.Checked = this._persistentSettings.TrimThinkingBlocks;
            LlamaOllamaBridge.Enabled = this._persistentSettings.TrimThinkingBlocks;
            int keepLastMessages = Math.Max(0, this._persistentSettings.TrimThinkingKeepLastMessages);
            this._persistentSettings.TrimThinkingKeepLastMessages = keepLastMessages;
            this.toolStripTextBox_configKeepLastMessages.Text = keepLastMessages.ToString(CultureInfo.InvariantCulture);
            LlamaOllamaBridge.KeepLastMessages = keepLastMessages;
            this.toolStripMenuItem_configTrimToolResults.Checked = this._persistentSettings.TrimThinkingToolResults;
            LlamaOllamaBridge.TrimToolResults = this._persistentSettings.TrimThinkingToolResults;
            string toolCallMode = string.Equals(this._persistentSettings.TrimThinkingToolCallMode, "Skeleton", StringComparison.OrdinalIgnoreCase)
                ? "Skeleton"
                : "Keep";
            this._persistentSettings.TrimThinkingToolCallMode = toolCallMode;
            this.toolStripMenuItem_onlyKeepToolCallSkeletons.Checked = toolCallMode == "Skeleton";
            LlamaOllamaBridge.ToolCallMode = toolCallMode;
            LlamaOllamaBridge.AdditionalCopilotSystemPrompt = this._persistentSettings.ExtendCopilotSystemPrompt
                ? this._persistentSettings.AdditionalCopilotSystemPrompt
                : string.Empty;
            LlamaOllamaBridge.AppendParams = this._persistentSettings.AppendParams;

            // Apply persisted GGUF models directory without opening dialogs at startup.
            string configuredGgufDir = this._persistentSettings.GgufModelDirectory ?? string.Empty;
            this.ApplyGgufModelsDirectory(configuredGgufDir, showError: false);

            LlamaOllamaBridge.EnableFormattedLogging = this.toolStripMenuItem_visuallyFormatLog.Checked;

            // Load persisted Llama sampling parameters into UI and bridge
            try
            {
                this.toolStripTextBox_topP.Text = this._persistentSettings.UserTopP.ToString(System.Globalization.CultureInfo.InvariantCulture);
                this.toolStripTextBox_minP.Text = this._persistentSettings.UserMinP.ToString(System.Globalization.CultureInfo.InvariantCulture);
                this.toolStripTextBox_topK.Text = this._persistentSettings.UserTopK.ToString(CultureInfo.InvariantCulture);

                // Apply to bridge defaults
                LlamaOllamaBridge.UserDefinedTemperature = this._persistentSettings.Temperature;
                LlamaOllamaBridge.UserDefinedRepetitionPenalty = this._persistentSettings.RepetitionPenalty;
                LlamaOllamaBridge.UserDefinedPresencePenalty = this._persistentSettings.PresencePenalty;
                LlamaOllamaBridge.UserDefinedReasoningBudget = this._persistentSettings.ReasoningBudget;
                LlamaOllamaBridge.UserDefinedReasoningEffort = this._persistentSettings.ReasoningEffort;
                LlamaOllamaBridge.UserDefinedTopP = this._persistentSettings.UserTopP;
                LlamaOllamaBridge.UserDefinedMinP = this._persistentSettings.UserMinP;
                LlamaOllamaBridge.UserDefinedTopK = this._persistentSettings.UserTopK;
            }
            catch
            {
                // ignore malformed persisted values
            }
            LlamaOllamaBridge.EnableRawChunkLogging = this.toolStripMenuItem_includeRawChunksLog.Checked;

            this.smartPromptOptimizationsToolStripMenuItem.Checked = this._persistentSettings.SmartPromptEnabled;
            this.toolStripTextBox_promptSafetyRatio.Text = this._persistentSettings.SmartPromptSafetyRatio.ToString("0.00", CultureInfo.InvariantCulture);
            this.toolStripTextBox_smartBudgetRatio.Text = this._persistentSettings.SmartPromptBudgetRatio.ToString("0.00", CultureInfo.InvariantCulture);
            this.toolStripTextBox_largeMessageThresholdChars.Text = this._persistentSettings.SmartPromptLargeMessageThresholdChars.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_skeletonMaxLines.Text = this._persistentSettings.SmartPromptSkeletonMaxLines.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_focusKeywordLimit.Text = this._persistentSettings.SmartPromptFocusKeywordLimit.ToString(CultureInfo.InvariantCulture);
            this.toolStripTextBox_tailKeepBonusChars.Text = this._persistentSettings.SmartPromptTailKeepBonusChars.ToString(CultureInfo.InvariantCulture);

            // Restore font size scale
            this._persistentSettings.FontSizeScale = Math.Max(0.5f, Math.Min(2.0f, this._persistentSettings.FontSizeScale));
            this.FontSizeScale = this._persistentSettings.FontSizeScale;
            this.ApplyFontSizeScale();

            SmartPromptOptimizationSettings.IsEnabled = this.smartPromptOptimizationsToolStripMenuItem.Checked;
            SmartPromptOptimizationSettings.PromptSafetyRatio = this._persistentSettings.SmartPromptSafetyRatio;
            SmartPromptOptimizationSettings.SmartBudgetRatio = this._persistentSettings.SmartPromptBudgetRatio;
            SmartPromptOptimizationSettings.LargeMessageThresholdChars = this._persistentSettings.SmartPromptLargeMessageThresholdChars;
            SmartPromptOptimizationSettings.SkeletonMaxLines = this._persistentSettings.SmartPromptSkeletonMaxLines;
            SmartPromptOptimizationSettings.FocusKeywordLimit = this._persistentSettings.SmartPromptFocusKeywordLimit;
            SmartPromptOptimizationSettings.TailKeepBonusChars = this._persistentSettings.SmartPromptTailKeepBonusChars;
            SmartPromptOptimizationSettings.InjectStrictToolCallingRules = this._persistentSettings.InjectStrictToolCallingRules;
            SmartPromptOptimizationSettings.StrictToolCallingRulesInjectionPrompt = this._persistentSettings.StrictToolCallingRulesInjectionPrompt;

            this.toolStripMenuItem_blackOutMode.Checked = this._persistentSettings.BlackOutMode;

            // Window-Mode: Click Through (+Modifier-Bypass) und No Window Handle
            // aus der JSON-Persistenz wiederherstellen und Styles anwenden.
            this.toolStripMenuItem_clickThrough.Checked = this._persistentSettings.ClickThroughEnabled;
            this._clickThroughEnabled = this.toolStripMenuItem_clickThrough.Checked;
            string persistedClickThroughModifier = this._persistentSettings.ClickThroughModifier;
            this.toolStripComboBox_clickOntoHotkey.Text = this.toolStripComboBox_clickOntoHotkey.Items.Contains(persistedClickThroughModifier)
                ? persistedClickThroughModifier
                : "Ctrl";
            this._clickThroughModifierKey = ParseClickThroughModifierKey(this.toolStripComboBox_clickOntoHotkey.Text);
            this.toolStripMenuItem_noWindowHandle.Checked = this._persistentSettings.NoWindowHandle;
            this._noWindowHandleEnabled = this.toolStripMenuItem_noWindowHandle.Checked;
            this.ApplyNoWindowHandleStyle();
            this.ApplyClickThroughStyle();

            this._onnxSettingsInitialized = true;
        }


        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (this.ShouldBlockClose(e))
            {
                e.Cancel = true;
                Logger.Log("[WindowWidget] Unexpected form closing was blocked.");
                return;
            }

            this.ReleaseFormClosingResources();
            base.OnFormClosing(e);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            // Der Message-Filter referenziert das Widget über Handle-Umwege;
            // beim (Re-)Destroy alte Instanz verwerfen, OnHandleCreated
            // installiert sie ggf. neu.
            this.RemoveChildDragMessageFilter();
            base.OnHandleDestroyed(e);
        }

        private bool ShouldBlockClose(FormClosingEventArgs e)
        {
            return e.CloseReason != CloseReason.WindowsShutDown && !this._explicitWidgetCloseRequested;
        }

        private void ReleaseFormClosingResources()
        {
            this._closing = true;
            this.UpdateTimer.Stop();
            this.StopCloudIpSync();
            this.StopRemoteHosting();
            this.UninstallClickThroughModifierHook();
            this.RemoveChildDragMessageFilter();
            Logger.MessageLogged -= this.HandleLoggerMessageLogged;

            if (this._debugConsoleForm != null)
            {
                try { this._debugConsoleForm.Close(); } catch { }
                this._debugConsoleForm = null;
            }

            try { this.Gpu?.Dispose(); } catch { }
            try { this.Gpu2?.Dispose(); } catch { }
            try { this._barToolTip?.Dispose(); } catch { }
            this._barToolTip = null;

            // ASR proxy cleanup.
            this.StopAsrProxyServer();

            // ASR server process cleanup.
            this.StopTrackedAsrServerProcess();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmSysCommand)
            {
                long command = m.WParam.ToInt64() & 0xFFF0;
                if (command == ScClose)
                {
                    this._explicitWidgetCloseRequested = true;
                }
            }
            else if (m.Msg == WM_NCHITTEST && this.IsDragAnywhereEnabled)
            {
                // Drag-anywhere: Solange keine rechte Maustaste gedrückt ist, gilt die
                // gesamte Fensterfläche als Titelleiste (HTCAPTION). Windows' eigener
                // Move-Loop zieht das Fenster dann in Echtzeit mit der Maus mit,
                // während Links-Maus down gehalten wird (nicht erst nach dem Loslassen).
                // Rechte-Maus down => HTCLIENT, damit das ContextMenuStrip per
                // Right-Click weiterhin geöffnet werden kann.
                bool rightDown = this.IsRightMouseButtonDown();
                this.DragDiag("WndProc NCHITTEST", $"hitTest={(rightDown ? "HTCLIENT (right down)" : "HTCAPTION")}");
                if (!rightDown)
                {
                    m.Result = (IntPtr)HTCAPTION;
                    return;
                }
            }

            base.WndProc(ref m);
        }

        /// <summary>
        /// Ist die rechte Maustaste (physisch) gerade gedrückt? Seam für die
        /// Tests: WM_NCHITTEST liefert HTCAPTION nur, wenn die rechte Taste
        /// NICHT gedrückt ist.
        /// </summary>
        private bool IsRightMouseButtonDown() => (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;

        /// <summary>
        /// Test-Seam: die reine Hit-Test-Entscheidung von WndProc, ohne
        /// physischen Tastenzustand. false => HTCLIENT (Base-WndProc),
        /// true => HTCAPTION (Drag-anywhere).
        /// </summary>
        internal bool DragAnywhereHitTestShouldBeCaption(bool rightButtonDown) =>
            this.IsDragAnywhereEnabled && !rightButtonDown;

        /// <summary>
        /// Der Handle kann (re-)created werden, z.B. beim FormBorderStyle-Wechsel
        /// (Sizable ↔ None recreatet den Handle): ToolWindow-ExStyle und
        /// Click-Through-Style müssen danach wieder angewendet werden.
        /// </summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            // (c) Drag-anywhere-Filter (re-)installieren: der Filter hängt am
            // Application-Message-Loop, braucht aber das (ggf. recreatete)
            // Fenster-HWND — also bei jedem Handle-Wechsel frisch verdrahten.
            this.InstallChildDragMessageFilter();

            // (f) Der FixedToolWindow→None→FixedToolWindow-Wechsel recreatet den
            // Handle, und WinForms setzt beim Recreate die System-Defaults für
            // die Caption-Buttons ein (großes X + Min + Max). Die explizit
            // gemerkten Designer-Flags werden nach jedem Recreate erzwungen,
            // damit der Restore immer den Original-Zustand ergibt.
            if (!this._noWindowHandleEnabled && this._savedFormBorderStyle is null)
            {
                this.MaximizeBox = false;
                this.MinimizeBox = false;
            }

            if (this._noWindowHandleEnabled)
            {
                this.SetWindowToolStyle(true);
            }

            this.ApplyClickThroughStyle();

            // (d) Der Handle-Wechsel verwirft die Layered-Window-Attributes —
            // ohne Re-Apply wird die Fenster-Opacity beim Toggle verloren
            // (Fenster wird volldeckend undurchsichtig).
            this.ReapplyWindowOpacity();

            // (b) Erste Größenmessung, sobald der Rahmen existiert: beim App-Start
            // ist der Handle hier noch NICHT erstellt (Application.Run erzeugt ihn
            // erst beim Show), und die Font-/DPI-Skalierung der Controls ist noch
            // nicht durchgelaufen. OnLoad/OnShown messen danach final nach.
            this.ApplyGpuLayout();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            // Startup-Layout finalisieren: Handle + Font-Skalierung existieren jetzt.
            this.ApplyGpuLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            // Zweite Messung, NACH dem ersten paint/Resize: die Position der
            // Progress-Bars ist erst nach dem initialen Layout stabil, und
            // MinimumSize/MaximumSize greifen zuverlässig erst, wenn das Fenster
            // einmal wirklich sichtbar war. Ohne diesen Call bleibt das Widget am
            // Startup zu hoch, bis man den No-Handle-Toggle zweimal bedient.
            this.ApplyGpuLayout();
        }

        private void TrySetWindowTitleSafe(string title)
        {
            if (this.IsDisposed || this.Disposing)
            {
                return;
            }

            try
            {
                if (!this.IsHandleCreated)
                {
                    return;
                }

                if (this.InvokeRequired)
                {
                    _ = this.BeginInvoke(new Action(() =>
                    {
                        if (!this.IsDisposed && !this.Disposing)
                        {
                            this.Text = title;
                        }
                    }));
                }
                else
                {
                    this.Text = title;
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void UpdateTitleWithTraffic()
        {
            string up = TrafficStats.FormatBytesPerSecond(TrafficStats.UpBytesPerSecond);
            string down = TrafficStats.FormatBytesPerSecond(TrafficStats.DownBytesPerSecond);
            string top = string.Empty;
            // Only show top talker when both conditions hold:
            // 1) total network traffic is at or above the configured threshold
            // 2) the top process IO rate is at or above the configured threshold
            double netTotal = TrafficStats.UpBytesPerSecond + TrafficStats.DownBytesPerSecond;
            if (netTotal >= TrafficStats.ThresholdBytesPerSecond && !string.IsNullOrEmpty(TrafficStats.TopTalker) && TrafficStats.ActiveProcesses.Count > 0)
            {
                var topEntry = TrafficStats.ActiveProcesses[0];
                if (topEntry.Name == TrafficStats.TopTalker && topEntry.IoBytesPerSec >= TrafficStats.ThresholdBytesPerSecond)
                {
                    top = WidgetStatics.Ellipsize(TrafficStats.TopTalker, 30);
                }
            }
            this.Text = $"\u2191 {up}  \u2193 {down}  {top}";
        }



        private void HandleLoggerMessageLogged(string text)
        {
            Match match = TokensPerSecondRegex.Match(text);
            if (match.Success && double.TryParse(match.Groups["tps"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTps))
            {
                this._lastStdOutTokensPerSecond = parsedTps;
                this._lastStdOutTokensPerSecondUtc = DateTime.UtcNow;
                LlamaServerStats.UpdateGenerationSpeed((float) parsedTps);
            }

            if (this._debugConsoleForm == null || this._debugConsoleForm.IsDisposed)
            {
                return;
            }

            this._debugConsoleForm.AppendLogLine(text);
        }

        /// <summary>
        /// Setzt das eigene FSS-Widget-Icon (ICO, Fallback PNG) als Fenster-Icon.
        /// Damit erscheint das eigene Icon in Taskbar und Titelleiste statt des
        /// Windows-Forms-Default-Icons.
        /// </summary>
        private void ApplyApplicationIcon()
        {
            try
            {
                string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ressources", "FSS_Widget.favicon.ico");
                if (File.Exists(icoPath))
                {
                    this.Icon = new Icon(icoPath);
                    return;
                }

                string pngPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ressources", "FSS_Widget.favicon.png");
                if (File.Exists(pngPath))
                {
                    using var image = Image.FromFile(pngPath);
                    using var bitmap = new Bitmap(image);
                    IntPtr hIcon = bitmap.GetHicon();
                    this.Icon = Icon.FromHandle(hIcon);
                    DestroyIcon(hIcon);
                }
            }
            catch
            {
                // Icon-Setup ist optional - Fehler hier dürfen die App nicht blockieren.
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private void ConfigureContextMenuAutoCloseBehavior()
        {
            this.toolStripMenuItem_loadLlamaCppServer.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_execModelLoadBat.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.openDebugConsoleToolStripMenuItem.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_loadOnnxGenaiServer.DropDown.Closing += this.KeepOnnxSubMenuOpenForInputInteractions;
            this.rerouteAPILlamacppOllamaToolStripMenuItem.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_loopDetectionEnabled.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_triggerAfter.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_detectionWindow.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_similarityThreshold.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_interjectionEnabled.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_interjectionMessage.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_maxInterjections.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_abortEnabled.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_abortAfterInterjections.DropDown.Closing += this.KeepSelectedSubMenuOpenForItemClicks;
            this.toolStripMenuItem_onnxHideCmd.CheckedChanged += this.FlagOnnxHideConsoleToggled;
        }

        /// <summary>
        /// Bei CheckOnClick läuft CheckedChanged vor dem internen Close –
        /// hier die Flag setzen, damit das Submenü beim Klick auf "Hide Console" offen bleibt.
        /// </summary>
        private void FlagOnnxHideConsoleToggled(object? sender, EventArgs e)
        {
            this._keepOnnxSubMenuOpenAfterHideConsoleClick = true;
        }

        /// <summary>
        /// ONNX-Submenüs bleiben geöffnet, solange der User in einem Eingabefeld
        /// (TextBox/ComboBox) interagiert oder auf "Hide Console" klickt.
        /// </summary>
        private void KeepOnnxSubMenuOpenForInputInteractions(object? sender, ToolStripDropDownClosingEventArgs e)
        {
            if (e.CloseReason != ToolStripDropDownCloseReason.ItemClicked)
            {
                return;
            }

            if (this._keepOnnxSubMenuOpenAfterHideConsoleClick)
            {
                this._keepOnnxSubMenuOpenAfterHideConsoleClick = false;
                e.Cancel = true;
                return;
            }

            Control? active = this.ActiveControl;
            if (active is null)
            {
                return;
            }

            bool isOnnxInput =
                ReferenceEquals(active, this.toolStripTextBox_onnxModelRootDir) ||
                ReferenceEquals(active, this.toolStripComboBox_onnxModels) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxContextLength) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxMaxTokens) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxTemperature) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxTopP) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxTopK) ||
                ReferenceEquals(active, this.toolStripTextBox_onnxRepeatPenalty) ||
                ReferenceEquals(active, this.toolStripComboBox_onnxExecutionProvider);

            if (isOnnxInput)
            {
                e.Cancel = true;
            }
        }

        private void KeepSelectedSubMenuOpenForItemClicks(object? sender, ToolStripDropDownClosingEventArgs e)
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked)
            {
                e.Cancel = true;
            }
        }

        // ═══════════════════════════════════════════════════════════════════
        // (a) Checkable ContextMenuStrip-Items: Click-to-Check darf das Menü
        //     (Top-Level wie Submenüs) nicht mehr einklappen.
        // (b) Click Through: WS_EX_TRANSPARENT + Modifier-Key-Bypass.
        // (c) No Window Handle: Caption entfernen + Drag-anywhere (HTCAPTION).
        // ═══════════════════════════════════════════════════════════════════

        private void ConfigureWindowModeAndContextMenuKeepOpen()
        {
            // (a) Hauptmenü + rekursiv alle Submenüs verdrahten:
            //     - ContextMenuStrip selbst (Top-Level-Closing)
            //     - jedes DropDownItem (Submenü-Closing)
            //     - jedes CheckOnClick-Item (Flag bei Click)
            this.contextMenuStrip_widget.Closing += this.KeepDropDownOpenOnCheckableItemClick;
            this.WireMenuItemsKeepOpen(this.contextMenuStrip_widget.Items);

            // (b) Click Through toggelt den CheckState (CheckOnClick) und persistiert
            this.toolStripMenuItem_clickThrough.Click += this.ToolStripMenuItem_clickThrough_Click;
            this.toolStripComboBox_clickOntoHotkey.SelectedIndexChanged += this.ToolStripComboBox_clickOntoHotkey_SelectedIndexChanged;

            // (c) No Window Handle toggelt den CheckState (CheckOnClick) und persistiert
            this.toolStripMenuItem_noWindowHandle.Click += this.ToolStripMenuItem_noWindowHandle_Click;

            // Drag-anywhere: das old WM_NCLBUTTONDOWN-Deferral im MouseDown-Handler
            // würde mit dem echten HTCAPTION-Move-Loop doppelt greifen; die
            // Windows-eigene Move-Loop zieht das Fenster bereits in Echtzeit mit.
            // (Rechts-Klick => ContextMenuStrip bleibt unangetastet.)
            this.MouseDown += this.WidgetMouseDownDragAnywhere;

            // (c) Drag-anywhere auch von Kind-Controls aus (pictureBox_cpu,
            // Ladebalken, Labels): Kind-Controls fangen den Links-Klick in ihrer
            // eigenen WndProc ab, und die Form-WndProc sieht WM_NCHITTEST nur für
            // Treffer auf der eigenen Fensterfläche. Ein IMessageFilter im
            // Application-Message-Loop fängt WM_LBUTTONDOWN VOR der Disposition
            // ab und biegt es auf das Formular-HWND als
            // WM_NCLBUTTONDOWN/HTCAPTION um — Windows' Move-Loop zieht dann das
            // Top-Level-Fenster in Echtzeit mit.
            this.InstallChildDragMessageFilter();
        }

        private void InstallChildDragMessageFilter()
        {
            if (this._childDragMessageFilter == null)
            {
                this._childDragMessageFilter = new ChildControlDragMessageFilter(this);
                Application.AddMessageFilter(this._childDragMessageFilter);
            }
        }

        private void RemoveChildDragMessageFilter()
        {
            if (this._childDragMessageFilter != null)
            {
                Application.RemoveMessageFilter(this._childDragMessageFilter);
                this._childDragMessageFilter = null;
            }
        }

        /// <summary>
        /// (c) Wird vom Child-Drag-Message-Filter aufgerufen, wenn ein
        /// Links-Klick auf einem Kind-Control (pictureBox_cpu, Ladebalken …)
        /// gelandet ist:
        ///  1. BeginInvoke-Deferral schickt das WM_LBUTTONDOWN per DIREKTEM
        ///     SendMessage synchron zurück in die Kind-WndProc => der Klick
        ///     ZÄHLT (Tooltips, Hover-State, Focus — alles bleibt wie gewohnt).
        ///  2. Die Move-Loop wird als WM_NCLBUTTONDOWN/HTCAPTION direkt aufs
        ///     Fenster-HWND geschickt => Windows' Move-Loop zieht das
        ///     Top-Level-Fenster ab der Klickposition mit.
        ///
        /// WARUM DIREKTES SendMessage UND KEIN PostMessage (Fix gegen den
        /// 100-%-CPU-Freeze): Das Application-Message-Filter läuft NUR in der
        /// Messageschleife von Application.ThreadContext — NICHT in der
        /// DefWindowProc-Nested-Loop der Move-Loop und AUCH NICHT bei einem
        /// direkten SendMessage aus managedem Code. Mit PostMessage landete
        /// das Replay-WM_LBUTTONDOWN in der Queue und wurde von der
        /// Application-Loop WIEDER GESEHEN: Guard war zu dem Zeitpunkt schon
        /// wieder 0 (Reset nach SendMessage-Rückkehr, vor dem Dispatch) =>
        /// Filter schluckte es erneut, postete abermalig, Move-Loop lieferte
        /// sofort zurück (Knopf längst losgelassen) — Endlosschleife mit
        /// ~0,3 ms/Iteration: 200 % CPU, Window friert komplett ein
        /// (Repro-Befund: 360.000+ [DRAG]-Zeilen, ticks delta=0).
        /// Direktes SendMessage umgeht den Filter vollständig — das Kind
        /// sieht den Klick genau einmal, die Schleife kann nicht neu starten.
        /// </summary>
        // internal virtual: Test-Subklasse (FormsSystemStatsWidget.Tests) kann
        // das Drag-Defer aufzeichnen, ohne echte Move-Loop zu starten.
        internal virtual void BeginChildControlDrag(IntPtr childHandle, IntPtr lParam)
        {
            this.DragDiag("BeginChildControlDrag", $"child=0x{childHandle.ToInt64():X} lParam=0x{lParam.ToInt64():X} handle=0x{this.Handle.ToInt64():X}");
            try
            {
                _ = this.BeginInvoke(new Action(() =>
                {
                    if (this.IsDisposed || this.Disposing || !this.IsHandleCreated)
                    {
                        this.DragDiag("BeginChildControlDrag deferred", "skipped (disposed/no handle)");
                        return;
                    }

                    // (1) Klick zählt: WM_LBUTTONDOWN mit denselben Screen-
                    // Coords DIREKT per SendMessage an das Kind-Handle (die
                    // WndProc rechnet sie selbst in Client-Coords um). Kein
                    // PostMessage: das Replay würde sonst von der
                    // Application-Loop wieder durch den manageden Filter
                    // geschickt und (Guard längst gelöscht) erneut als
                    // Drag-Start gedeutet — die Freeze-Schleife.
                    // Der Guard bleibt als Sicherheitsnetz stehen (Filter
                    // consumiert ihn, falls das Replay doch einmal durch
                    // den manageden Filter läuft).
                    Interlocked.Exchange(ref _childDragReplayPending, 1);
                    _ = SendMessage(childHandle, ChildDragMessageConstants.WM_LBUTTONDOWN, IntPtr.Zero, lParam);

                    this.DragDiag("BeginChildControlDrag deferred", $"sent WM_LBUTTONDOWN to child 0x{childHandle.ToInt64():X} (direct SendMessage); starting move-loop SendMessage(0xA1/HTCAPTION) — blocks until mouse release");

                    // (2) Move-Loop starten: HTCAPTION-Deferral aufs Fenster-
                    // HWND (Screen-Coords 1:1 — identisch zum bewährten
                    // Form-Hintergrund-Deferral in InitializeWidgetMouseHandlers).
                    // Blockiert bis zum Loslassen der Maustaste — der Guard
                    // wird danach gelöscht.
                    _ = SendMessage(this.Handle, WM_NCLBUTTONDOWN, (IntPtr) HTCAPTION, lParam);

                    this.DragDiag("BeginChildControlDrag deferred", "SendMessage(0xA1/HTCAPTION) returned (move-loop ended)");

                    // Guard wieder löschen — das Replay lief per direktes
                    // SendMessage (umgeht den Filter), der Guard bleibt nur
                    // als Sicherheitsnetz für den Fall, dass ein Replay
                    // doch einmal durch den manageden Filter läuft.
                    Interlocked.Exchange(ref _childDragReplayPending, 0);
                }));
            }
            catch (InvalidOperationException)
            {
                // Handle zwischen Filter und BeginInvoke weg — Move-Loop notfalls
                // direkt versuchen.
                if (!this.IsDisposed && !this.Disposing && this.IsHandleCreated)
                {
                    this.DragDiag("BeginChildControlDrag fallback", "BeginInvoke threw InvalidOperationException; direct SendMessage(0xA1/HTCAPTION)");
                    _ = SendMessage(this.Handle, WM_NCLBUTTONDOWN, (IntPtr) HTCAPTION, lParam);
                }
            }
        }

        /// <summary>
        /// Test-Seam für den Replay-Guard (siehe <c>_childDragReplayPending</c>).
        /// </summary>
        internal bool ChildDragReplayGuardArmed => Interlocked.CompareExchange(ref _childDragReplayPending, 0, 0) > 0;

        internal void ArmChildDragReplayGuard() => Interlocked.Exchange(ref _childDragReplayPending, 1);

        internal void DisarmChildDragReplayGuard() => Interlocked.Exchange(ref _childDragReplayPending, 0);

        /// <summary>
        /// (c) Drag-Start auf einem Kind-Control (pictureBox_cpu, Ladebalken …).
        /// Der Filter fängt das WM_LBUTTONDOWN VOR der Disposition ab (das
        /// Kind-WndProc hätte es als HTCLIENT verschluckt) und leitet es über
        /// den Owner in das Drag-Anywhere-Deferral.
        /// </summary>
        private sealed class ChildControlDragMessageFilter : IMessageFilter
        {
            private readonly WindowWidget _owner;

            internal ChildControlDragMessageFilter(WindowWidget owner)
            {
                _owner = owner;
            }

            public bool PreFilterMessage(ref Message m)
            {
                WindowWidget owner = _owner;
                if (m.Msg != ChildDragMessageConstants.WM_LBUTTONDOWN
                    || !owner.IsDragAnywhereEnabled
                    || owner.IsDisposed
                    || owner.Disposing
                    || !owner.IsHandleCreated)
                {
                    return false;
                }

                // Ziel-HWND ermitteln: Ist es ein (unmittelbares) Kind des Widgets?
                IntPtr target = m.HWnd;
                if (target == IntPtr.Zero || target == owner.Handle)
                {
                    return false;
                }

                bool isDirectChild = false;
                foreach (Control child in owner.Controls)
                {
                    if (child.IsHandleCreated && child.Handle == target)
                    {
                        isDirectChild = true;
                        break;
                    }
                }

                if (!isDirectChild)
                {
                    return false;
                }

                // Repost aus BeginChildControlDrag (Klick-Zählung): genau einmal
                // durchlassen statt erneut als Drag-Start deuten.
                if (Interlocked.CompareExchange(ref owner._childDragReplayPending, 0, 0) > 0)
                {
                    _ = Interlocked.Decrement(ref owner._childDragReplayPending);
                    Logger.Log($"[WindowWidget] Child drag filter: replayed WM_LBUTTONDOWN passed through to child 0x{target:X}.");
                    return false;
                }

                // Der Klick ZAHLT (als wäre er beim Kind gelandet) und startet
                // GLEICHZEITIG die Fenster-Move-Loop via HTCAPTION-Deferral.
                Logger.Log($"[WindowWidget] Child drag filter: intercepted WM_LBUTTONDOWN on child 0x{target:X} (drag-anywhere).");
                owner.DragDiag("filter PreFilterMessage", $"intercepted WM_LBUTTONDOWN on child 0x{target:X} lParam=0x{m.LParam.ToInt64():X} ownerHwnd=0x{owner.Handle.ToInt64():X}");
                owner.BeginChildControlDrag(target, m.LParam);
                return true;
            }
        }

        private static class ChildDragMessageConstants
        {
            public const int WM_LBUTTONDOWN = 0x0201;
        }

        /// <summary>
        /// Test-Seam: ein Mouse-Event direkt auf einem (unsichtbaren) Control
        /// auslösen — der Weg über <c>Control.Handle</c> + SendMessage
        /// durchläuft WndProc → Control.WndProc → das Managed-Event. Damit
        /// können Klicks ohne echte Maus bewegt werden.
        /// </summary>
        internal void RaiseMouse(Control target, MouseButtons button, Point clientPoint)
        {
            if (!target.IsHandleCreated)
            {
                throw new InvalidOperationException($"Control '{target.Name}' hat kein Handle.");
            }

            int x = clientPoint.X & 0xFFFF;
            int y = clientPoint.Y & 0xFFFF;
            IntPtr lParam = (IntPtr)((y << 16) | x);

            (int down, int up) = button switch
            {
                MouseButtons.Left => (0x0201, 0x0202),
                MouseButtons.Right => (0x0204, 0x0205),
                _ => (0x0201, 0x0202),
            };

            _ = SendMessage(target.Handle, down, (IntPtr)1, lParam);
            _ = SendMessage(target.Handle, up, IntPtr.Zero, lParam);
        }

        /// <summary>
        /// Test-Seam: ein Mouse-Event auf dem Formular-HWND auslösen
        /// (client-coords relativ zum Formular).
        /// </summary>
        internal void RaiseFormMouse(MouseButtons button, Point clientPoint) =>
            this.RaiseMouse(this, button, clientPoint);

        private void WidgetMouseDownDragAnywhere(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && this.IsDragAnywhereEnabled)
            {
                this.Capture = false;
            }
        }

        // ── Drag-Freezing-Diagnostik [DRAG] ───────────────────────────────────
        //
        // Symptom: Drag-Start auf pictureBox_cpu (Kind-Control) friert das
        // Widget vollständig ein (kein Drag, kein Menü, keine Timer-Updates;
        // nur Task-Manager hilft). Die zwei Koexistenz-Pfade für Links-Klicks
        // auf dem Fenster-HWND:
        //   (1) Child-Drag-Message-Filter  → BeginInvoke → PostMessage(Kind)
        //       + blockierendes SendMessage(WM_NCLBUTTONDOWN/HTCAPTION)
        //   (2) Legacy-Handler             → Message.Create(0xA1/HTCAPTION,
        //       lParam=0) + SYNCHRONE this.WndProc-Reentry
        // (2) läuft NUR für Treffer direkt auf der Form (nicht auf dem Kind),
        // aber die Grenze ist im Feld nicht eindeutig observierbar.
        // [DRAG]-Zeilen markieren beide Pfade (Filter-Intercept, Deferral
        // pre/post, NCHITTEST-Ergebnis, Legacy-Handler) plus Timer-Tick-
        // Herzschläge — der Repro-Launcher dumppt die Puffer-Einträge nach
        // der Drag-Simulation, damit sichtbar wird, ob und wo der UI-Thread
        // hängenbleibt (z. B. letzte [DRAG]-Zeile ohne "after SendMessage").

        private int _dragDiagCounter;
        private long _lastTickDiagMs;
        private int _tickDiagCount;

        private void DragDiag(string stage, string detail)
        {
            Logger.Log($"[DRAG] #{Interlocked.Increment(ref this._dragDiagCounter)} {stage} :: {detail}");
        }

        private void TickDiag()
        {
            long now = Environment.TickCount64;
            this._tickDiagCount++;
            if (this._lastTickDiagMs != 0 && now - this._lastTickDiagMs > 1500)
            {
                Logger.Log($"[DRAG] timer gap: {now - this._lastTickDiagMs} ms between ticks (ticks={this._tickDiagCount})");
            }

            this._lastTickDiagMs = now;
        }

        private void WireMenuItemsKeepOpen(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items)
            {
                if (item is not ToolStripMenuItem menuItem)
                {
                    continue;
                }

                if (menuItem.CheckOnClick)
                {
                    menuItem.Click += this.CheckableMenuItemClicked_KeepMenuOpen;
                }

                if (menuItem.HasDropDownItems)
                {
                    // Submenü-Closing + rekursiv in das Submenü
                    menuItem.DropDown.Closing += this.KeepDropDownOpenOnCheckableItemClick;
                    this.WireMenuItemsKeepOpen(menuItem.DropDownItems);
                }
            }
        }

        private void CheckableMenuItemClicked_KeepMenuOpen(object? sender, EventArgs e)
        {
            // Ein Item wurde geklickt => solange das Flag >= 1 ist, bleibt
            // das Menü offen. Das Depth-Feld verhindert, dass ein Submenü-
            // Close (das zuerst feuert) das Flag zurücksetzt bevor der
            // Parent-Close (zweiter) das Flag sehen kann.
            this._keepMenuOpenDepth++;
        }

        private void KeepDropDownOpenOnCheckableItemClick(object? sender, ToolStripDropDownClosingEventArgs e)
        {
            if (e.CloseReason != ToolStripDropDownCloseReason.ItemClicked)
            {
                return;
            }

            if (this._keepMenuOpenDepth > 0)
            {
                this._keepMenuOpenDepth--;
                e.Cancel = true;
            }
        }

        // ── (b) Click Through ─────────────────────────────────────────────────

        private void ToolStripMenuItem_clickThrough_Click(object? sender, EventArgs e)
        {
            this._clickThroughEnabled = this.toolStripMenuItem_clickThrough.Checked;
            this._persistentSettings.ClickThroughEnabled = this._clickThroughEnabled;
            this.ApplyClickThroughStyle();
            this.SavePersistentSettings();
        }

        private void ToolStripComboBox_clickOntoHotkey_SelectedIndexChanged(object? sender, EventArgs e)
        {
            string modifier = this.toolStripComboBox_clickOntoHotkey.Text;
            this._persistentSettings.ClickThroughModifier = modifier;
            this._clickThroughModifierKey = ParseClickThroughModifierKey(modifier);
            this.SavePersistentSettings();
            this.ApplyClickThroughStyle();
        }

        /// <summary>
        /// Schaltet WS_EX_TRANSPARENT (echtes Click-Through über alle Processes hinweg)
        /// je nach Zustand und Modifier-Phase. Der WH_MOUSE_LL-Hook livet den
        /// Modifier-Zustand ab: Modifier down => Style temporär entfernen (Fenster
        /// ist wieder klickbar/ziehbar), Modifier up => wieder durchklickbar.
        /// </summary>
        private void ApplyClickThroughStyle()
        {
            if (this._clickThroughEnabled)
            {
                this.InstallClickThroughModifierHook();
            }
            else
            {
                this.UninstallClickThroughModifierHook();
            }

            if (!this.IsHandleCreated)
            {
                return;
            }

            bool wantTransparent = this._clickThroughEnabled && !this.IsClickThroughModifierDown();
            int exStyle = GetWindowLong(this.Handle, GWL_EXSTYLE);
            int desired = wantTransparent
                ? exStyle | WS_EX_TRANSPARENT
                : exStyle & ~WS_EX_TRANSPARENT;
            if (desired != exStyle)
            {
                _ = SetWindowLong(this.Handle, GWL_EXSTYLE, desired);
            }
        }

        private void InstallClickThroughModifierHook()
        {
            this.InstallClickThroughModifierMouseHook();
            this.InstallClickThroughModifierKeyHook();
        }

        private void UninstallClickThroughModifierHook()
        {
            this.UninstallClickThroughModifierMouseHook();
            this.UninstallClickThroughModifierKeyHook();
        }

        private void InstallClickThroughModifierMouseHook()
        {
            if (this._clickThroughModifierHook != IntPtr.Zero)
            {
                return;
            }

            if (!this.IsHandleCreated)
            {
                return;
            }

            this._clickThroughModifierHookProc = this.ClickThroughModifierHookCallback;
            try
            {
                // Globaler WH_MOUSE_LL-Hook mit hMod=NULL: Der Callback wird
                // damit pro Prozess vom Main-ThreadDispatch gemarshallt und
                // lebt auf dem UI-Thread (kein Cross-Thread-Handle-Fressen,
                // Marshal.GetHINSTANCE nicht nötig).
                this._clickThroughModifierHook = SetWindowsHookExMouseLL(WH_MOUSE_LL, this._clickThroughModifierHookProc, IntPtr.Zero, 0u);
            }
            catch
            {
                this._clickThroughModifierHook = IntPtr.Zero;
            }
        }

        private void UninstallClickThroughModifierMouseHook()
        {
            if (this._clickThroughModifierHook != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(this._clickThroughModifierHook);
                this._clickThroughModifierHook = IntPtr.Zero;
                this._clickThroughModifierHookProc = null;
            }
        }

        // (e) WH_KEYBOARD_LL-Hook: Der Modifier-Zustand wird bei JEDER Tastatur-
        // Aktion (down UND up) sofort ausgewertet — auch wenn die Maus seit dem
        // letzten Move-Event unverändert bleibt. Vorher hat nur der Mouse-Hook
        // den Bypass ausgelöst, d.h. Modifier gedrückt halten bei stationärer
        // Maus => Klick ging trotzdem durchs Fenster.
        private void InstallClickThroughModifierKeyHook()
        {
            if (this._clickThroughModifierKeyHook != IntPtr.Zero)
            {
                return;
            }

            if (!this.IsHandleCreated)
            {
                return;
            }

            this._clickThroughModifierKeyHookProc = this.ClickThroughModifierKeyHookCallback;
            try
            {
                this._clickThroughModifierKeyHook = SetWindowsHookEx(WH_KEYBOARD_LL, this._clickThroughModifierKeyHookProc, IntPtr.Zero, 0u);
            }
            catch
            {
                this._clickThroughModifierKeyHook = IntPtr.Zero;
            }
        }

        private void UninstallClickThroughModifierKeyHook()
        {
            if (this._clickThroughModifierKeyHook != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(this._clickThroughModifierKeyHook);
                this._clickThroughModifierKeyHook = IntPtr.Zero;
                this._clickThroughModifierKeyHookProc = null;
            }
        }

        private IntPtr ClickThroughModifierKeyHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0
                && (wParam == (IntPtr) WM_KEYDOWN || wParam == (IntPtr) WM_SYSKEYDOWN
                    || wParam == (IntPtr) WM_KEYUP || wParam == (IntPtr) WM_SYSKEYUP))
            {
                this.RefreshClickThroughTransparencyForModifier();
            }

            return CallNextHookEx(this._clickThroughModifierKeyHook, nCode, wParam, lParam);
        }

        /// <summary>
        /// Gemeinsamer Kern: WS_EX_TRANSPARENT anhand des aktuellen Modifier-Zustands
        /// setzen oder löschen. Wird vom Mouse-Hook, Key-Hook und ApplyClickThroughStyle
        /// geteilt.
        /// </summary>
        private void RefreshClickThroughTransparencyForModifier()
        {
            if (!this._clickThroughEnabled
                || !this.IsHandleCreated
                || this.IsDisposed || this.Disposing || this._closing)
            {
                return;
            }

            bool modifierDown = this.IsClickThroughModifierDown();
            int exStyle = GetWindowLong(this.Handle, GWL_EXSTYLE);
            bool isTransparent = (exStyle & WS_EX_TRANSPARENT) != 0;

            if (modifierDown && isTransparent)
            {
                // Modifier gehalten => Fenster wieder "angreifen" können
                _ = SetWindowLong(this.Handle, GWL_EXSTYLE, exStyle & ~WS_EX_TRANSPARENT);
            }
            else if (!modifierDown && !isTransparent)
            {
                // Modifier hoch => zurück in den Click-Through-Modus
                _ = SetWindowLong(this.Handle, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT);
            }
        }

        private IntPtr ClickThroughModifierHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                this.RefreshClickThroughTransparencyForModifier();
            }

            return CallNextHookEx(this._clickThroughModifierHook, nCode, wParam, lParam);
        }

        private bool IsClickThroughModifierDown() => this._clickThroughModifierKey switch
        {
            Keys.Menu => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0,
            Keys.ShiftKey => (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0,
            _ => (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0,
        };

        private static Keys ParseClickThroughModifierKey(string text) => text switch
        {
            "Alt" => Keys.Menu,
            "Shift" => Keys.ShiftKey,
            _ => Keys.Control,
        };

        // ── (c) No Window Handle ──────────────────────────────────────────────
        //
        // Recherchebefund: Ein WinForms-Form braucht seinen HWND zwingend zum
        // Zeichnen und zum Empfangen von Input — wird der Handle "echt" entfernt
        // (Reparent-/DestroyWindow-Trick), verschwindet das Widget vollständig.
        // Umsetzung daher über die FormBorderStyle-Umschaltung:
        //   checked  => FormBorderStyle.None (WinForms rechnet den Rahmen selbst
        //               sauber nach; ClientSize bleibt pixelgenau erhalten —
        //               Titelleiste, Buttons und Rand sind komplett weg) plus
        //               WS_EX_TOOLWINDOW, damit das Widget als Tool-Fenster
        //               auftritt (Alt+Tab-Verhalten wie ein Overlay).
        //   unchecked=> vorheriges FormBorderStyle wird wiederhergestellt.
        // Drag-anywhere läuft darüber via WM_NCHITTEST → HTCAPTION (Windows'
        // Move-Loop zieht das Fenster in Echtzeit grab-und-draggt); rechte
        // Maustaste liefert HTCLIENT, damit das ContextMenuStrip öffnet.
        // Hinweis: Der FormBorderStyle-Wechsel recreatet den Handle;
        // OnHandleCreated setzt ToolWindow-/Click-Through-ExStyle erneut drauf.

        private void ToolStripMenuItem_noWindowHandle_Click(object? sender, EventArgs e)
        {
            this._noWindowHandleEnabled = this.toolStripMenuItem_noWindowHandle.Checked;
            this._persistentSettings.NoWindowHandle = this._noWindowHandleEnabled;
            this.ApplyNoWindowHandleStyle();
            this.ApplyGpuLayout();
            this.ReapplyWindowOpacity();
            this.SavePersistentSettings();
        }

        private void ApplyNoWindowHandleStyle()
        {
            if (this._noWindowHandleEnabled)
            {
                if (this.FormBorderStyle != FormBorderStyle.None)
                {
                    this._savedFormBorderStyle = this.FormBorderStyle;

                    // (f) Min/Max-Box-Flags explizit sichern: FixedToolWindow hat
                    // beim Designen keine Buttons; nach dem None-Recreate setzt
                    // WinForms sonst die System-Defaults (Min+Max+X) ein.
                    this._maximizeBoxSaved = this.MaximizeBox;
                    this._minimizeBoxSaved = this.MinimizeBox;
                    this.MaximizeBox = false;
                    this.MinimizeBox = false;
                    this.FormBorderStyle = FormBorderStyle.None;
                }

                this.SetWindowToolStyle(true);
            }
            else if (this._savedFormBorderStyle.HasValue)
            {
                FormBorderStyle restore = this._savedFormBorderStyle.Value;
                bool restoreMax = this._maximizeBoxSaved;
                bool restoreMin = this._minimizeBoxSaved;
                this._savedFormBorderStyle = null;

                // Flags VOR dem FormBorderStyle-Wechsel setzen: der Wechsel
                // recreatet den Handle synchron, und OnHandleCreated erzwingt
                // die Flags erneut — würde man ihnen danach zuordnen, würden
                // Min/Max-Buttons wieder auftauchen.
                this.MaximizeBox = restoreMax;
                this.MinimizeBox = restoreMin;
                this.FormBorderStyle = restore;
                this.SetWindowToolStyle(false);

                // (b) FixedToolWindow-Rahmen wieder aufbauen, BEVOR der Size-
                // Lock greift: sonst rechnet MinimumSize/MaximumSize (die
                // ApplyGpuLayout auf die Caption-Größe festnagelt) den
                // borderless-Size-Stand in den Restore mit ein.
                this.ApplyGpuLayout();
            }
        }

        private void SetWindowToolStyle(bool tool)
        {
            if (!this.IsHandleCreated)
            {
                return;
            }

            int exStyle = GetWindowLong(this.Handle, GWL_EXSTYLE);
            int desired = tool
                ? exStyle | WS_EX_TOOLWINDOW
                : exStyle & ~WS_EX_TOOLWINDOW;
            if (desired != exStyle)
            {
                _ = SetWindowLong(this.Handle, GWL_EXSTYLE, desired);
            }
        }

        /// <summary>
        /// (d) Layered-Window-Attributes (Alpha) überleben einen
        /// Handle-Recreate (FormBorderStyle-Wechsel) NICHT. Frische Werte
        /// immer aus dem persistenten Opacity-Wert ziehen und neu anwenden —
        /// unabhängig davon, ob das Textfeld gerade bespielt wird.
        /// </summary>
        private void ReapplyWindowOpacity()
        {
            if (!this.IsHandleCreated)
            {
                Logger.Log($"[OPACITY] Reapply skipped (no handle): disposed={this.IsDisposed}");
                return;
            }

            float opacity = this._persistentSettings.WindowOpacity / 100f;
            opacity = Math.Clamp(opacity, 0.1f, 1.0f);
            CustomOpacity = opacity;
            byte alpha = (byte) (opacity * 255);

            int exStyle = GetWindowLong(this.Handle, GWL_EXSTYLE);
            _ = SetWindowLong(this.Handle, GWL_EXSTYLE, exStyle | WS_EX_LAYERED);
            _ = SetLayeredWindowAttributes(this.Handle, 0, alpha, 0x00000002);

            if (GetLayeredWindowAttributes(this.Handle, out _, out byte readbackAlpha, out uint flags) != 0)
            {
                Logger.Log($"[OPACITY] Reapply: hwnd=0x{this.Handle.ToInt64():X} opacity={opacity:F2} setAlpha={alpha} readback={readbackAlpha} flags=0x{flags:X}");
            }
            else
            {
                Logger.Log($"[OPACITY] Reapply: hwnd=0x{this.Handle.ToInt64():X} opacity={opacity:F2} setAlpha={alpha} readback failed");
            }
        }

        /// <summary>
        /// Drag-anywhere ist aktiv, wenn entweder No Window Handle greift oder
        /// Click Through + Modifier-Bypass das Fenster angreifbar macht.
        /// </summary>
        private bool IsDragAnywhereEnabled => this._noWindowHandleEnabled || this._clickThroughEnabled;

        private void ApplyGpuLayout()
        {
            int gpuCount = GpuStats.GpuCount;
            bool hasGpu = gpuCount > 0;
            bool hasSecondGpu = gpuCount > 1;

            // Show/hide GPU-related UI elements based on actual GPU detection
            this.label_gpuUsage.Visible = hasGpu;
            this.label_wattage.Visible = hasGpu;
            this.label_vram.Visible = hasGpu;
            this._progVram.Visible = hasGpu;

            this.label_gpuLoad2.Visible = hasSecondGpu;
            this.label_gpuWatts2.Visible = hasSecondGpu;
            this.label_gpuVram2.Visible = hasSecondGpu;
            this._progVram2?.Visible = hasSecondGpu;

            // Client height = bottom edge of the lowest visible progress bar
            // (VRAM2 > VRAM > RAM) plus 3 px padding, so the window ends
            // flush under the content instead of showing an empty strip
            // (the old fixed section heights overshot the bar positions).
            Control? lastBar = hasSecondGpu
                ? (Control?)this._progVram2 ?? this.progressBar_vram2
                : hasGpu
                    ? (Control?)this._progVram ?? this.progressBar_vram
                    : (Control?)this._progRam ?? this.progressBar_ram;
            const int bottomPadding = 3;
            int contentHeight = (lastBar?.Bottom ?? this.progressBar_ram.Bottom) + bottomPadding;

            // (b) Never guess the caption/border height (the old hard-coded
            // +39 overshot the real FixedToolWindow frame on most systems and
            // DPI settings, leaving a black strip below the last bar). Measure
            // the actual non-client delta from the current window instead.
            // Without a handle yet (first layout pass during construction) the
            // delta is unknown - OnHandleCreated re-runs ApplyGpuLayout once
            // the frame exists and the font scaling has been applied.
            bool borderless = this.FormBorderStyle == FormBorderStyle.None;
            int frameHeightDelta = !borderless && this.IsHandleCreated
                ? Math.Max(0, this.Height - this.ClientSize.Height)
                : 0;
            int frameWidthDelta = !borderless && this.IsHandleCreated
                ? Math.Max(0, this.Width - this.ClientSize.Width)
                : 0;

            this.ClientSize = new Size(this.ClientSize.Width, contentHeight);

            // No handle yet (first layout pass during construction): the frame
            // height is not measurable and the font scaling has not run - only
            // set the client size here; OnHandleCreated applies the lock.
            if (!borderless && !this.IsHandleCreated)
            {
                return;
            }

            Size windowSize = borderless
                ? new Size(this.ClientSize.Width, contentHeight)
                : new Size(
                    this.ClientSize.Width + Math.Max(frameWidthDelta, 16),
                    contentHeight + frameHeightDelta);
            this.MinimumSize = windowSize;
            this.MaximumSize = windowSize;
        }




        /// <summary>
        /// TIMER TICK : Main Update-Loop for HW Stats and UI.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private async void Timer_Tick(object? sender, EventArgs e)
        {
            if (this._closing)
            {
                return;
            }

            if (Interlocked.Exchange(ref this._tickInProgress, 1) == 1)
            {
                return;
            }

            try
            {
                Stopwatch tickStopwatch = Stopwatch.StartNew();
                this.TickDiag();
                var gpuRef = this.Gpu;

                var threadsTask = Task.Run(() => CpuStats.GetThreadUsages());
                var topTasksTask = this.GetTopTasksSnapshotAsync();
                var ramTask = Task.Run(() =>
                {
                    double total = Math.Round(CpuStats.GetTotalMemoryBytes() / 1_073_741_824.0, 3);
                    double used = Math.Round(CpuStats.GetUsedMemoryBytes() / 1_073_741_824.0, 3);
                    double pageFileUsedGb = CpuStats.GetUsedPageFileGb();
                    double pageFileMaxGb = CpuStats.GetMaxPageFileGb();
                    return (total, used, pageFileUsedGb, pageFileMaxGb);
                });
                var gpuTask = Task.Run(() =>
                {
                    try
                    {
                        double usage = gpuRef?.CurrentLoad01 * 100 ?? 0;
                        double wattage = gpuRef?.CurrentPowerWatts ?? 0;
                        double vramTotal = Math.Round(gpuRef?.GetTotalVramBytes() / 1_073_741_824.0 ?? 0, 3);
                        double vramUsed = Math.Round(gpuRef?.GetUsedVramBytes() / 1_073_741_824.0 ?? 0, 3);
                        return (usage, wattage, vramTotal, vramUsed);
                    }
                    catch
                    {
                        return (0.0, 0.0, 0.0, 0.0);
                    }
                });
                var trafficTask = Task.Run(() => TrafficStats.Sample(this._updateIntervalMs));

                await Task.WhenAll(threadsTask, topTasksTask, ramTask, gpuTask, trafficTask);

                var threads = threadsTask.Result;
                var topTasks = topTasksTask.Result;
                var (ramTotalGb, ramUsedGb, pageFileUsedGb, pageFileMaxGb) = ramTask.Result;
                var (gpuUsage, gpuWattage, vramTotalGb, vramUsedGb) = gpuTask.Result;

                this.UpdateAverageCpuLoadAndTemperatureLabel(threads);
                this.UpdateTopTasksLabel(topTasks);
                await this.UpdateLlamaServerGenerationSpeedAsync();

                await Task.WhenAll(
                    this.UpdateCpuUsageAsync(threads),
                    this.UpdateRamUsageAsync(ramTotalGb, ramUsedGb, pageFileUsedGb, pageFileMaxGb),
                    this.UpdateGpuUsageAsync(gpuUsage, gpuWattage),
                    this.UpdateVramUsageAsync(vramTotalGb, vramUsedGb)
                );

                if (this._closing)
                {
                    return;
                }

                this._lastRamTotalGb = ramTotalGb;
                this._lastRamUsedGb = ramUsedGb;
                this.RecordBarHistories(ramUsedGb, gpuUsage, gpuWattage, vramUsedGb, vramTotalGb);

                this.UpdateTitleWithTraffic();

                this.LogTickDurationIfSlow(tickStopwatch.Elapsed);
            }
            finally
            {
                _ = Interlocked.Exchange(ref this._tickInProgress, 0);
            }
        }

        private async Task UpdateLlamaServerGenerationSpeedAsync()
        {
            if (!this.rerouteAPILlamacppOllamaToolStripMenuItem.Checked || !this.showTokenssToolStripMenuItem.Checked)
            {
                return;
            }

            int llamaPort = int.TryParse(this.toolStripTextBox_llamacppPort.Text.Trim(), out int parsedLlamaPort) ? parsedLlamaPort : 8080;
            string ollamaPortStr = this.toolStripTextBox_ollamaPort.Text.Trim();

            // FIX: Niemals den Text aus dem Label parsen, da Asynchronität zu kaputten Strings wie "Port: ----" führen kann.
            // Immer sauber frisch aus den Config-Textboxen aufbauen!
            string baseText = $"Port {llamaPort} to {ollamaPortStr}";

            double genSpeed;
            if ((DateTime.UtcNow - this._lastStdOutTokensPerSecondUtc) <= TimeSpan.FromSeconds(2))
            {
                genSpeed = this._lastStdOutTokensPerSecond;
            }
            else
            {
                genSpeed = await LlamaServerStats.GetCurrentLlamaServerGenerationStatsAsync(llamaPort) ?? 0f;
            }

            string speedString = genSpeed >= 0.01f ? $"{genSpeed:0.000} tokens/s" : "Idle (0.000 tokens/s)";
            string nextText = $"{baseText}{Environment.NewLine}{speedString}";

            if (this.InvokeRequired)
            {
                _ = this.BeginInvoke(new Action(() =>
                {
                    if (!this.IsDisposed && !this.Disposing)
                    {
                        this.label_routingPortsInfo.Text = nextText;

                        if (genSpeed > 0f && this.toolStripMenuItem_logGenerationSpeed.Checked)
                        {
                            Logger.Log($" --- Llama server generation speed: {genSpeed:0.000} tokens/s");
                        }
                    }
                }));
                return;
            }

            this.label_routingPortsInfo.Text = nextText;
        }

        private Task<IReadOnlyList<(string processName, double cpuPercent)>> GetTopTasksSnapshotAsync()
        {
            DateTime nowUtc = DateTime.UtcNow;
            return (nowUtc - this._lastTopTasksSampleUtc) < TopTasksSamplingInterval
                ? Task.FromResult(this._cachedTopTasks)
                : Task.Run(() =>
            {
                IReadOnlyList<(string processName, double cpuPercent)> sampledTopTasks = CpuStats.GetTopCpuProcesses();
                this._cachedTopTasks = sampledTopTasks;
                this._lastTopTasksSampleUtc = DateTime.UtcNow;
                return sampledTopTasks;
            });
        }

        private void LogTickDurationIfSlow(TimeSpan tickDuration)
        {
            if (!Debugger.IsAttached)
            {
                return;
            }

            if (tickDuration.TotalMilliseconds < this._updateIntervalMs * 1.2)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if ((nowUtc - this._lastTickDiagnosticsUtc) < TimeSpan.FromSeconds(3))
            {
                return;
            }

            this._lastTickDiagnosticsUtc = nowUtc;
            Debug.WriteLine($"[WidgetTick] Slow tick: {tickDuration.TotalMilliseconds:0} ms (target {this._updateIntervalMs} ms)");
        }

        private void toolStripTextBox_interval_Leave(object? sender, EventArgs e)
        {
            this.ApplyIntervalFromText();
        }

        private void toolStripTextBox_interval_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            this.ApplyIntervalFromText();
            e.SuppressKeyPress = true;
            e.Handled = true;
        }

        private void ApplyIntervalFromText()
        {
            string text = this.toolStripTextBox_interval.Text;
            if (int.TryParse(text, out int interval))
            {
                this._updateIntervalMs = interval;
            }

            this.UpdateTimer.Interval = this._updateIntervalMs < 50 ? 50 : this._updateIntervalMs;
            this.toolStripTextBox_interval.Text = this._updateIntervalMs.ToString();
            this._persistentSettings.UpdateIntervalMs = this._updateIntervalMs;
            this.SavePersistentSettings();
        }




        private async Task UpdateCpuUsageAsync(float[] usages)
        {
            Color? percentageColor = this.showUsageToolStripMenuItem.Checked ? this._percentageColor : null;
            var bmp = await CpuStats.RenderCoresBitmapAsync(usages, this.pictureBox_cpu.Width, this.pictureBox_cpu.Height, this._diagramColor, percentageColor, CancellationToken.None);
            if (this._closing) { bmp?.Dispose(); return; }
            this.pictureBox_cpu.Image?.Dispose();
            this.pictureBox_cpu.Image = bmp;
        }

        private void UpdateTopTasksLabel(IReadOnlyList<(string processName, double cpuPercent)> topTasks)
        {
            if (this._closing)
            {
                return;
            }

            if (topTasks.Count == 0)
            {
                this.label_topTasksList.Text = "   -% idle\r\n   -% idle\r\n   -% idle";
                return;
            }

            List<string> lines = new(3);
            for (int index = 0; index < 3; index++)
            {
                if (index < topTasks.Count)
                {
                    (string processName, double cpuPercent) = topTasks[index];
                    string name = WidgetStatics.Ellipsize(processName, 24);
                    string percentText = $"{Math.Round(cpuPercent),3:0}%";
                    lines.Add($"{percentText} {name}");
                }
                else
                {
                    lines.Add("  0% -");
                }
            }

            this.label_topTasksList.Text = string.Join(Environment.NewLine, lines);
        }

        private Task UpdateRamUsageAsync(double totalGb, double usedGb, double pageFileUsedGb, double pageFileMaxGb)
        {
            if (this._closing)
            {
                return Task.CompletedTask;
            }

            double percentUsed = totalGb > 0 ? (usedGb / totalGb) * 100 : 0;

            string pageFilePart = "";
            if (pageFileMaxGb > 0)
            {
                pageFilePart = $" + ({pageFileUsedGb:0.0} / {pageFileMaxGb:0.0} GB)";
            }

            this.label_ram.Text = $"RAM: {usedGb} GB / {totalGb} GB ({percentUsed:0.00}%){pageFilePart}";
            if (this._progRam != null)
            {
                this._progRam.Value = Math.Clamp((int) percentUsed, 0, this._progRam.Maximum);
            }

            return Task.CompletedTask;
        }

        private Task UpdateGpuUsageAsync(double usagePercent, double wattage)
        {
            if (this._closing)
            {
                return Task.CompletedTask;
            }

            this.label_gpuUsage.Text = $"GPU: {usagePercent:0.00}%";
            this.label_wattage.Text = $"Watts: {wattage:0.00} W";
            this.label_gpuUsage.ForeColor = usagePercent >= 80 ? Color.Red : BlackOutModeEnabled ? Color.White : Color.Black;

            if (this.Gpu2 != null)
            {
                this.label_gpuLoad2.Text = $"GPU2: {this.Gpu2.CurrentLoad01 * 100:0.00}%";
                this.label_gpuWatts2.Text = $"Watts: {this.Gpu2.CurrentPowerWatts ?? 0:0.00} W";
                this.label_gpuLoad2.ForeColor = (this.Gpu2.CurrentLoad01 * 100) >= 80 ? Color.Red : BlackOutModeEnabled ? Color.White : Color.Black;
            }

            return Task.CompletedTask;
        }

        private Task UpdateVramUsageAsync(double totalGb, double usedGb)
        {
            if (this._closing)
            {
                return Task.CompletedTask;
            }

            double percentUsed = totalGb > 0 ? (usedGb / totalGb) * 100 : 0;
            this.label_vram.Text = $"VRAM: {usedGb} GB / {totalGb} GB ({percentUsed:0.00}%)";
            if (this._progVram != null)
            {
                this._progVram.Value = Math.Clamp((int) percentUsed, 0, this._progVram.Maximum);
            }

            if (this.Gpu2 != null)
            {
                long gpu2TotalBytes = this.Gpu2.GetTotalVramBytes();
                long gpu2UsedBytes = this.Gpu2.GetUsedVramBytes();
                double gpu2TotalGb = Math.Round(gpu2TotalBytes / 1_073_741_824.0, 3);
                double gpu2UsedGb = Math.Round(gpu2UsedBytes / 1_073_741_824.0, 3);
                double gpu2PercentUsed = gpu2TotalBytes > 0 ? (Math.Max(0.0, gpu2UsedBytes) / gpu2TotalBytes) * 100.0 : 0.0;

                this.label_gpuVram2.Text = $"VRAM: {gpu2UsedGb} GB / {gpu2TotalGb} GB ({gpu2PercentUsed:0.00}%)";
                if (this._progVram2 != null)
                {
                    this._progVram2.Value = Math.Clamp((int) gpu2PercentUsed, 0, this._progVram2.Maximum);
                }
            }

            return Task.CompletedTask;
        }

        private void UpdateAverageCpuLoadAndTemperatureLabel(float[] usages)
        {
            if (this._closing)
            {
                return;
            }

            double averageLoadPercent = usages.Length > 0 ? usages.Average() * 100d : 0d;

            // No thermal or wattage getting here, since it always fails and causes frequent Exceptions, just set avg. load to label
            this.label_avgCpuLoadAndTemperature.Text = averageLoadPercent.ToString("0.000") + "%";
            return;


            // NON-EFFECTIVE CODE (CUT-OFF, NEVER REACHED (for a reason (!)))
            //CpuStats.CpuTelemetrySnapshot telemetry = CpuStats.GetCpuTelemetrySnapshot();

            //List<string> parts = new()
            //{
            //    $"{averageLoadPercent:0.00}%"
            //};

            //if (telemetry.AverageTemperatureCelsius.HasValue)
            //{
            //    parts.Add($"{telemetry.AverageTemperatureCelsius.Value:0.0} °C");
            //}

            //if (telemetry.PackagePowerWatts.HasValue)
            //{
            //    parts.Add($"{telemetry.PackagePowerWatts.Value:0.0} W");
            //}

            //this.label_avgCpuLoadAndTemperature.Text = string.Join(" | ", parts);
        }



        // ToolStripMenu Event Handlers
        private void toolStripTextBox_diagramColor_TextChanged(object sender, EventArgs e)
        {
            string hex = this.toolStripTextBox_diagramColor.Text.Replace("#", "");
            if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            {
                // rgb is RRGGBB; ensure the color is created opaque by adding alpha 0xFF
                this._diagramColor = Color.FromArgb(unchecked((int) 0xFF000000 | rgb));
                this._persistentSettings.DiagramColorHex = $"#{hex.ToUpperInvariant()}";
                this.SavePersistentSettings();
            }
        }

        private void toolStripTextBox_percentageColor_EnabledChanged(object sender, EventArgs e)
        {
            // Do not clear the stored color when disabling; keep the selected color so it can be re-enabled.
            if (this.toolStripTextBox_percentageColor.Enabled)
            {
                this.toolStripTextBox_percentageColor.Text = this._percentageColor.HasValue ? $"#{this._percentageColor.Value.ToArgb() & 0xFFFFFF:X6}" : "";
            }
        }

        private void toolStripTextBox_diagramColor_DoubleClick(object sender, EventArgs e)
        {
            // Color picker dialog
            using (ColorDialog colorDialog = new())
            {
                colorDialog.AllowFullOpen = true;
                colorDialog.AnyColor = true;
                colorDialog.SolidColorOnly = false;
                colorDialog.Color = this._diagramColor;
                if (colorDialog.ShowDialog() == DialogResult.OK)
                {
                    this._diagramColor = colorDialog.Color;
                    this.toolStripTextBox_diagramColor.Text = $"#{colorDialog.Color.ToArgb() & 0xFFFFFF:X6}";
                }
            }
        }

        private void toolStripTextBox_percentageColor_DoubleClick(object sender, EventArgs e)
        {
            // Color picker dialog
            using (ColorDialog colorDialog = new())
            {
                colorDialog.AllowFullOpen = true;
                colorDialog.AnyColor = true;
                colorDialog.SolidColorOnly = false;
                colorDialog.Color = this._percentageColor ?? Color.White;
                if (colorDialog.ShowDialog() == DialogResult.OK)
                {
                    this._percentageColor = colorDialog.Color;
                    this.toolStripTextBox_percentageColor.Text = $"#{colorDialog.Color.ToArgb() & 0xFFFFFF:X6}";
                    this.toolStripTextBox_percentageColor.Enabled = true;
                }
            }
        }

        private void alwaysOnTopToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            this.TopMost = this.alwaysOnTopToolStripMenuItem.Checked;
            _ = (this._debugConsoleForm?.TopMost = this.alwaysOnTopToolStripMenuItem.Checked);
            this._persistentSettings.AlwaysOnTop = this.alwaysOnTopToolStripMenuItem.Checked;
            this.SavePersistentSettings();
        }

        private void toolStripTextBox_threshold_TextChanged(object sender, EventArgs e)
        {
            string text = this.toolStripTextBox_threshold.Text;

            // Try parsing as traffic speed with optional suffixes (e.g. "10 MB/s", "500 KB/s"), remove all spaces before parsing
            // Supported suffixes: B/s, kB/s, KB/s, mB/s, MB/s, gB/s, GB/s (kilo, kibi, mega, mebi, giga, giby -Bytes per second) (case-sensitive (!), s/S doesn't matter mean always seconds)
            text = text.Replace(" ", "");

            Regex regex = new(@"^([0-9]+(?:[.,][0-9]+)?)(?i:([kmg]?b)/(s|m|h|d))$");
            if (regex.IsMatch(text))
            {
                // Consecutive numbers substring with optional decimal point (invariant culture ('.' & ','))
                double? value = text.StartsWith("0x") && int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int hexVal)
                    ? hexVal
                    : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double numVal)
                        ? numVal
                        : (double?) null;
                if (value == null)
                {
                    return;
                }

                TrafficStats.ThresholdBytesPerSecond = 0; // determine by suffix and value, differentiate between kB/KB, mB/MB, gB/GB (kilo, kibi, mega, mebi, giga, giby -Bytes) (case-sensitive (!))
                string suffix = regex.Match(text).Groups[2].Value;
                long multiplier = suffix switch
                {
                    "B" => 1,
                    "kB" or "kib" => 1_000,
                    "KB" => 1_024,
                    "mB" or "mib" => 1_000_000,
                    "MB" => 1_048_576,
                    "gB" or "gib" => 1_000_000_000,
                    "GB" => 1_073_741_824,
                    _ => 0
                };

                // Consider time unit suffix (s, m, h, d) for seconds, minutes, hours, days, apply multiplier accordingly
                string timeSuffix = regex.Match(text).Groups[3].Value.ToLower();
                multiplier *= timeSuffix switch
                {
                    "s" => 1,
                    "m" => 60,
                    "h" => 3600,
                    "d" => 86400,
                    _ => 1
                };

                TrafficStats.ThresholdBytesPerSecond = value.Value * multiplier;
                this._persistentSettings.TrafficThresholdText = this.toolStripTextBox_threshold.Text;
                this.SavePersistentSettings();
            }
        }

        private void SavePersistentSettings()
        {
            // Save CMD window settings before saving widget settings
            this.SaveCmdWindowSettings();
            WidgetPersistentSettingsStore.Save(this._persistentSettings);
        }



        // Get top tasks with loads %
        internal static string GetTopTaskName(IReadOnlyList<(string processName, double cpuPercent)> topTasks, int index)
        {
            return index < topTasks.Count ? topTasks[index].processName : string.Empty;
        }

        internal static string GetTopTaskPercent(IReadOnlyList<(string processName, double cpuPercent)> topTasks, int index)
        {
            return index < topTasks.Count
                ? FormatRecordingNumber(topTasks[index].cpuPercent)
                : string.Empty;
        }


        private void UpdateOnnxGenaiServerMenuState()
        {
            List<Process> processes = WidgetStatics.GetOnnxGenaiServerProcesses();
            int processCount = processes.Count;
            foreach (Process process in processes)
            {
                process.Dispose();
            }

            bool serverRunning = processCount > 0;
            this.toolStripMenuItem_loadOnnxGenaiServer.Enabled = serverRunning
                || (this._onnxPythonEnvironmentCheckCompleted && this._onnxPythonEnvironmentReady);
            this.toolStripMenuItem_loadOnnxGenaiServer.Text = serverRunning
                ? $"Kill ONNX Server ({processCount})"
                : !this._onnxPythonEnvironmentCheckCompleted
                    ? "🔮 Load ONNX-Genai Server (checking...)"
                    : this._onnxPythonEnvironmentReady
                        ? "🔮 Load ONNX-Genai Server"
                        : "🔮 Load ONNX-Genai Server (Python Env Failed)";
            this.toolStripMenuItem_loadOnnxGenaiServer.ForeColor = serverRunning
                ? Color.Red
                : SystemColors.ControlText;

            foreach (ToolStripItem item in this.toolStripMenuItem_loadOnnxGenaiServer.DropDownItems)
            {
                item.Visible = !serverRunning;
            }
        }

        // Init / Update / Fill ctxmenu items etc.
        private void contextMenuStrip_widget_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Refresh Models (with multipart hint in the display name)
            this.RefreshGgufModels();

            // Get llama-server.exe Processes running
            var processes = WidgetStatics.GetLlamaServerProcesses();

            // Always remove both handlers first to ensure a clean state and avoid duplicates
            this.toolStripMenuItem_loadLlamaCppServer.Click -= this.toolStripMenuItem_loadLlamaCppServer_Click;
            this.toolStripMenuItem_loadLlamaCppServer.Click -= this.ToolStripMenuItem_killLlamaServer_Click;

            if (processes.Count > 0)
            {
                this.toolStripMenuItem_execModelLoadBat.Text = $"'{LlamaOllamaBridge.DetectedModelName}-{LlamaOllamaBridge.QuantizationLevel}'";
                this.toolStripMenuItem_execModelLoadBat.Enabled = false;
                this.toolStripMenuItem_loadLlamaCppServer.Text = $"Kill llama-server ({processes.Count})";
                this.toolStripMenuItem_loadLlamaCppServer.ForeColor = Color.Red;

                foreach (ToolStripItem item in this.toolStripMenuItem_loadLlamaCppServer.DropDownItems)
                {
                    item.Visible = false;
                }

                this.toolStripMenuItem_loadLlamaCppServer.Click -= this.toolStripMenuItem_loadLlamaCppServer_Click;
                this.toolStripMenuItem_loadLlamaCppServer.Click += this.ToolStripMenuItem_killLlamaServer_Click;
            }
            else
            {
                this.toolStripMenuItem_execModelLoadBat.Enabled = true;
                this.toolStripMenuItem_execModelLoadBat.Text = "📜 Execute Model Load .BAT";
                this.toolStripMenuItem_loadLlamaCppServer.Text = "⚙ Load Model (llama-server.exe)";
                this.toolStripMenuItem_loadLlamaCppServer.ForeColor = SystemColors.ControlText;

                foreach (ToolStripItem item in this.toolStripMenuItem_loadLlamaCppServer.DropDownItems)
                {
                    item.Visible = true;
                }

                this.rerouteAPILlamacppOllamaToolStripMenuItem.Checked = false;
                if (LlamaOllamaBridge.IsRunning)
                {
                    LlamaOllamaBridge.Stop();
                }

                this.toolStripMenuItem_loadLlamaCppServer.Click -= this.ToolStripMenuItem_killLlamaServer_Click;
                this.toolStripMenuItem_loadLlamaCppServer.Click += this.toolStripMenuItem_loadLlamaCppServer_Click;
            }

            this.UpdateOnnxGenaiServerMenuState();


            // Get & fill all .BAT files from EXE directory \ llama.cpp_load_BATs \ 
            string batsDirectory = GetModelLoadBatsDirectory();
            if (!Directory.Exists(batsDirectory))
            {
                Directory.CreateDirectory(batsDirectory);
            }

            string[] batFilePaths = Directory.GetFiles(batsDirectory, "*.bat").ToArray();
            batFilePaths = batFilePaths.OrderByDescending(File.GetLastWriteTime).ToArray();
            string[] batFileNames = batFilePaths.Select(path => Path.GetFileNameWithoutExtension(path)).ToArray();
            this.toolStripComboBox_modelLoadBats.Items.Clear();
            this.toolStripComboBox_modelLoadBats.Items.AddRange(batFileNames);
            if (this.toolStripComboBox_modelLoadBats.Items.Count > 0)
            {
                this.toolStripComboBox_modelLoadBats.SelectedIndex = 0;
            }

            // Refresh ONNX models list
            this.PopulateOnnxModelsList();

            // Refresh Remote hosting state (checked + text reflect the actual listener state)
            bool isHosting = this.IsRemoteHosting;
            this.remoteStartHostingToolStripMenuItem.Checked = isHosting;
            this.remoteStartHostingToolStripMenuItem.Text = isHosting ? "Stop hosting" : "Start hosting";

            this.UpdateCloudIpSyncMenuState();
        }

        private void toolStripTextBox_opacity_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            this.toolStripTextBox_opacity.Text = this.toolStripTextBox_opacity.Text.Trim().Replace(" ", "").Replace("%", "") + "%";

            float opacity = 0.0f;
            if (float.TryParse(this.toolStripTextBox_opacity.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedOpacity))
            {
                opacity = parsedOpacity;
            }
            else
            {
                // Try parse with percentage sign, e.g. "80%" or as int
                if (this.toolStripTextBox_opacity.Text.EndsWith("%") && float.TryParse(this.toolStripTextBox_opacity.Text.TrimEnd('%').Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedPercentage))
                {
                    opacity = parsedPercentage / 100f;
                }
                else if (int.TryParse(this.toolStripTextBox_opacity.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt))
                {
                    opacity = parsedInt / 100f;
                }
                else
                {
                    opacity = 0.0f;
                }
            }

            opacity = Math.Clamp(opacity, 0.1f, 1.0f);
            this.toolStripTextBox_opacity.Text = (opacity >= 0.99f ? "100" : (opacity * 100).ToString("0")) + "%";

            // Set form + elements + border opacity 
            // this.Opacity = opacity;

            // Wende die Opacity auf alle direkt enthaltenen Controls an
            int initialStyle = GetWindowLong(this.Handle, GWL_EXSTYLE);
            _ = SetWindowLong(this.Handle, GWL_EXSTYLE, initialStyle | WS_EX_LAYERED);
            byte alpha = (byte) (opacity * 255);
            _ = SetLayeredWindowAttributes(this.Handle, 0, alpha, 0x00000002);
            Logger.Log($"[OPACITY] TextBox-KeyDown apply: hwnd=0x{this.Handle.ToInt64():X} opacity={opacity:F2} alpha={alpha} source={sender?.GetType().Name}");
            if (this._debugConsoleForm != null)
            {
                this._debugConsoleForm.ApplyOpacity(opacity);
            }
            CustomOpacity = opacity;

            // Save persistent settings
            this._persistentSettings.WindowOpacity = (int) (opacity * 100);
            this.SavePersistentSettings();
        }

        private void toolStripMenuItem_blackOutMode_CheckedChanged(Object sender, EventArgs e)
        {
            bool useBlackOutMode = this.toolStripMenuItem_blackOutMode.Checked;

            // Call the helper that actually does the visual transformation
            this.ApplyBlackOutMode(useBlackOutMode);

            // Remember the choice so the widget can be opened in the same state next time
            this._persistentSettings.BlackOutMode = useBlackOutMode;
            this.SavePersistentSettings();
        }

        private void ApplyBlackOutMode(bool enabled)
        {
            // 1️⃣ Window handle – colour the layered window background black and set foreground to white
            if (this.IsHandleCreated)
            {
                // Make sure the window can receive layered‑window attributes
                int style = GetWindowLong(this.Handle, GWL_EXSTYLE);
                _ = SetWindowLong(this.Handle, GWL_EXSTYLE, style | WS_EX_LAYERED);

                // Apply the colour transformation – black background, white text
                // LWA_COLORKEY = 0x0001, LWA_ALPHA = 0x0002 – we use colour‑key with alpha 255 (opaque)

                // Scale current opacity float to byte 0..255
                byte alpha = (byte) (CustomOpacity >= 0.1f && CustomOpacity <= 1.0f ? CustomOpacity * 255 : 255);

                SetLayeredWindowAttributes(this.Handle, 0x0, alpha, 0x0002);
                Logger.Log($"[OPACITY] BlackOut apply: hwnd=0x{this.Handle.ToInt64():X} enabled={enabled} customOpacity={CustomOpacity:F2} alpha={alpha}");
            }

            // 2️⃣ Form background / foreground
            if (enabled)
            {
                this.BackColor = Color.Black;
                this.ForeColor = Color.White;
            }
            else
            {
                // Restore default colours (Control skin)
                this.BackColor = SystemColors.Control;
                this.ForeColor = SystemColors.ControlText;
            }

            // 3️⃣ Recursively adjust all Label controls
            foreach (Control ctrl in this.Controls)
            {
                AdjustLabelColours(ctrl, enabled);
            }

            // 4️⃣ Invert the Statistics‑Recorder button colours
            var controls = this.Controls;
            foreach (Control ctrl in controls)
            {
                InvertStatisticsRecorderButton(ctrl);
            }

            BlackOutModeEnabled = enabled;
            this._debugConsoleForm?.ApplyBlackOutMode(enabled);
        }

        private static void AdjustLabelColours(Control ctrl, bool enable)
        {
            if (ctrl is Label lbl)
            {
                // Target colour: grey‑white when black‑out is on, black when it is off
                Color target = enable ? Color.FromArgb(0xCCCCCC) : Color.Black;

                // If the label currently uses the default Control text colour or plain black, switch it
                if (lbl.ForeColor == SystemColors.ControlText || lbl.ForeColor == Color.Black)
                {
                    lbl.ForeColor = target;
                }

                // Ensure the label background stays black when the mode is active
                if (enable && lbl.BackColor != Color.Black)
                {
                    lbl.BackColor = Color.Black;
                }
            }

            // Recurse into child controls
            foreach (Control child in ctrl.Controls)
            {
                AdjustLabelColours(child, enable);
            }
        }

        private static void InvertStatisticsRecorderButton(Control ctrl)
        {
            if (ctrl is Button btn && btn.Name.Equals("button_recordUsages", StringComparison.OrdinalIgnoreCase))
            {
                Color swap = btn.BackColor;
                btn.BackColor = btn.ForeColor;
                btn.ForeColor = swap;
                return;
            }

            foreach (Control child in ctrl.Controls)
            {
                InvertStatisticsRecorderButton(child);
            }
        }




        [GeneratedRegex(@"(?<tps>\d+(?:\.\d+)?)\s*(?:tokens?/s|t/s)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, "de-DE")]
        private static partial Regex MyRegex();

    
    }
}
