using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using FormsSystemStatsWidget.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace FormsSystemStatsWidget.Tests
{
    /// <summary>
    /// Forms-spezifische Regressionstests für die Window-Mode-Features
    /// (a)–(f): echte Klick-Simulation über Control.Handle, Render-Simulation
    /// via Paint-Events, Designer-Struktur, ContextMenuStrip-Keep-Open-Wiring
    /// und Persistenz der Window-Mode-Felder.
    ///
    /// Determinismus: Wie in ChildDragFilterTests wird der Drag-Anywhere-Zustand
    /// per Reflection gesetzt (die echte Settings-Datei des Test-Nutzers kann
    /// NoWindowHandle=true enthalten) und am Ende disposed, damit
    /// SavePersistentSettings die Datei nicht überschreibt.
    /// </summary>
    [TestClass]
    public class WindowModeRegressionTests
    {
        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private WindowWidget _widget = null!;

        [TestInitialize]
        public void Setup()
        {
            _widget = new WindowWidget();
            _widget.CreateControl();
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (typeof(WindowWidget).GetField("UpdateTimer", NonPublicInstance)?.GetValue(_widget)
                    is WinFormsTimer timer)
            {
                timer.Stop();
            }

            _widget.Dispose();
        }

        // ── (c) Echte Klick-Simulation ─────────────────────────────────────────

        [TestMethod]
        [STAThread]
        public void RaiseMouse_LeftClickOnPictureBox_FiresMouseDownAndUp()
        {
            PictureBox pictureBox = EnsurePicture();
            int downCount = 0;
            int upCount = 0;
            MouseButtons? lastButton = null;

            pictureBox.MouseDown += (s, e) => { downCount++; lastButton = e.Button; };
            pictureBox.MouseUp += (s, e) => upCount++;

            _widget.RaiseMouse(pictureBox, MouseButtons.Left, new Point(10, 10));

            Assert.AreEqual(1, downCount, "WM_LBUTTONDOWN muss das Managed-MouseDown-Event auslösen.");
            Assert.AreEqual(1, upCount, "WM_LBUTTONUP muss das Managed-MouseUp-Event auslösen.");
            Assert.AreEqual(MouseButtons.Left, lastButton);
        }

        [TestMethod]
        [STAThread]
        public void RaiseMouse_LeftClickOnForm_FiresFormMouseDown()
        {
            int formDownCount = 0;
            _widget.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    formDownCount++;
                }
            };

            _widget.RaiseFormMouse(MouseButtons.Left, new Point(5, 5));

            Assert.AreEqual(1, formDownCount, "Klick auf der Formularfläche muss das Form-MouseDown auslösen.");
        }

        [TestMethod]
        [STAThread]
        public void RaiseMouse_RightClick_FiresRightButtonDownUp()
        {
            PictureBox pictureBox = EnsurePicture();
            MouseButtons? lastButton = null;

            pictureBox.MouseDown += (s, e) => lastButton = e.Button;
            pictureBox.MouseUp += (s, e) => { };

            _widget.RaiseMouse(pictureBox, MouseButtons.Right, new Point(10, 10));

            Assert.AreEqual(MouseButtons.Right, lastButton);
        }

        // ── (c) Drag-Anywhere: Klick über Kind => Filter + Deferral ────────────

        [TestMethod]
        [STAThread]
        public void ChildMouseDown_WithDragAnywhereEnabled_GoesThroughFilterChain()
        {
            RecordingWindowWidget widget = CreateRecordingWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = EnsurePicture(widget);

                // Der Klick läuft durch die ECHTE Application-Message-Filter-
                // Kette (FilterMessage = ProcessFilters): der Filter schluckt
                // das WM_LBUTTONDOWN, bevor es die Kind-WndProc erreicht.
                Message message = CreateMessage(pictureBox.Handle, 0x0201);
                bool swallowed = Application.FilterMessage(ref message);

                Assert.IsTrue(swallowed, "Drag-anywhere aktiv => Klick auf Kind wird vom Filter geschluckt.");
                Assert.AreEqual(1, widget.ChildDrags.Count);
                Assert.AreEqual(pictureBox.Handle, widget.ChildDrags[0].ChildHandle);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void ChildMouseDown_WithDragAnywhereDisabled_ReachesChildWndProc()
        {
            RecordingWindowWidget widget = CreateRecordingWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, false);
                SetNonPublicField("_clickThroughEnabled", widget, false);
                PictureBox pictureBox = EnsurePicture(widget);

                int childMouseDowns = 0;
                pictureBox.MouseDown += (s, e) => childMouseDowns++;

                // Ohne Drag-anywhere: der Klick durchläuft die Filterkette
                // ungehindert und landet in der Kind-WndProc.
                Message message = CreateMessage(pictureBox.Handle, 0x0201);
                bool swallowed = Application.FilterMessage(ref message);
                Assert.IsFalse(swallowed);

                // Direct-SendMessage simuliert die Windows-Dispo des (nun
                // nicht mehr geschluckten) Klicks auf dem Kind-Handle.
                _widget.RaiseMouse(pictureBox, MouseButtons.Left, new Point(10, 10));

                Assert.AreEqual(1, childMouseDowns, "Klick muss beim Kind ankommen.");
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) WndProc WM_NCHITTEST: Drag-Anywhere-Entscheidung ───────────────

        [TestMethod]
        [STAThread]
        public void DragAnywhereHitTest_Caption_WhenEnabledAndNoRightButton()
        {
            SetNonPublicField("_noWindowHandleEnabled", _widget, true);

            Assert.IsTrue(_widget.DragAnywhereHitTestShouldBeCaption(rightButtonDown: false),
                "Links-Klick ohne rechte Taste => HTCAPTION (Move-Loop).");
        }

        [TestMethod]
        [STAThread]
        public void DragAnywhereHitTest_Client_WhenRightButtonDown()
        {
            SetNonPublicField("_noWindowHandleEnabled", _widget, true);

            Assert.IsFalse(_widget.DragAnywhereHitTestShouldBeCaption(rightButtonDown: true),
                "Rechte Maustaste down => HTCLIENT (ContextMenuStrip).");
        }

        [TestMethod]
        [STAThread]
        public void DragAnywhereHitTest_Client_WhenDisabled()
        {
            SetNonPublicField("_noWindowHandleEnabled", _widget, false);
            SetNonPublicField("_clickThroughEnabled", _widget, false);

            Assert.IsFalse(_widget.DragAnywhereHitTestShouldBeCaption(rightButtonDown: false),
                "Drag-anywhere aus => HTCLIENT.");
        }

        [TestMethod]
        [STAThread]
        public void DragAnywhereHitTest_Caption_WhenClickThroughEnabled()
        {
            SetNonPublicField("_noWindowHandleEnabled", _widget, false);
            SetNonPublicField("_clickThroughEnabled", _widget, true);

            Assert.IsTrue(_widget.DragAnywhereHitTestShouldBeCaption(rightButtonDown: false),
                "Click-Through (Modifier-Bypass) aktiviert Drag-anywhere ebenfalls.");
        }

        // ── (c) Render-Simulation ──────────────────────────────────────────────

        [TestMethod]
        [STAThread]
        public void Render_PaintEvent_FiresForWidgetAndChildControls()
        {
            PictureBox pictureBox = EnsurePicture();
            int widgetPaints = 0;
            int pictureBoxPaints = 0;

            _widget.Paint += (s, e) => widgetPaints++;
            pictureBox.Paint += (s, e) => pictureBoxPaints++;

            _widget.Invalidate();
            pictureBox.Invalidate();

            // Render-Simulation: Paint-Events direkt auslösen (wie der
            // Message-Loop es beim Malen tun würde) — prüft, dass die
            // Paint-Handler verdrahtet sind und mit echtem Graphics-
            // Context durchlaufen.
            RaisePaint(_widget);
            RaisePaint(pictureBox);

            Assert.AreEqual(1, widgetPaints, "Form-Paint muss feuern.");
            Assert.AreEqual(1, pictureBoxPaints, "PictureBox-Paint muss feuern.");
        }

        [TestMethod]
        [STAThread]
        public void Render_PaintEvent_UsesRealGraphicsContext()
        {
            // Der Paint-Event-Handler bekommt einen echten GraphicsContext —
            // Zeichenoperationen dürfen nicht krachen.
            bool drewOk = false;
            _widget.Paint += (s, e) =>
            {
                e.Graphics.Clear(Color.Black);
                e.Graphics.DrawLine(Pens.White, 0, 0, 10, 10);
                drewOk = true;
            };

            RaisePaint(_widget);

            Assert.IsTrue(drewOk, "Paint-Handler mit echtem Graphics-Context muss durchlaufen.");
        }

        [TestMethod]
        [STAThread]
        public void Render_ProgressBarPaints_WithRealGraphics()
        {
            // DynamicGradientProgressBar overridingt OnPaint OHNE base.OnPaint
            // (UserPaint) => das Paint-Event feuert nicht. Gerendert wird
            // direkt: Hintergrund + Füllverlauf + Rahmen. Der Test ruft
            // OnPaint mit echtem Graphics auf und prüft, dass gemalt wurde.
            DynamicGradientProgressBar bar = FindProgRam();
            bar.Value = 60;

            Bitmap bitmap = new(bar.Width, bar.Height);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                PaintEventArgs args = new(g, new Rectangle(Point.Empty, bar.Size));
                MethodInfo onPaint = typeof(Control).GetMethod(
                    "OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!;
                onPaint.Invoke(bar, new object[] { args });
            }

            // (1) Füllung bei 60%: der Füllverlauf reicht bis 60% der Breite
            // (bei 240px also bis x=144) — Pixel bei x=10 muss gefüllt sein
            // (grün-stichig, nicht Hintergrundgrau).
            Color fill = bitmap.GetPixel(10, bar.Height / 2);
            Assert.IsTrue(
                fill.R != 230 || fill.G != 230 || fill.B != 230,
                $"Bei 60% muss der Füllverlauf sichtbar sein, war aber: {fill}.");
            Assert.IsTrue(fill.G > fill.B, $"Füllfarbe muss grün-stichig sein, war: {fill}.");

            // (2) Hintergrund: RGB(230,230,230) im UNGEFÜLLTEN Bereich
            // (x > 60% der Breite).
            Color background = bitmap.GetPixel(bar.Width - 20, bar.Height / 2);
            Assert.AreEqual(230, background.R, "Hintergrund muss gefüllt sein.");
            Assert.AreEqual(230, background.G);
            Assert.AreEqual(230, background.B);

            // (3) Rahmen: oberste Zeile ist Rahmenfarbe (180,180,180).
            Color border = bitmap.GetPixel(10, 0);
            Assert.AreEqual(180, border.R, "Rahmen muss gezeichnet sein.");

            bitmap.Dispose();
        }

        // ── (a) ContextMenuStrip-Struktur + Keep-Open-Wiring ───────────────────

        /// <summary>
        /// Rekursive Suche: "Click Through"/"No Window Handle" hängen im
        /// "Opacity"-Submenü (Designer: toolStripMenuItem_opacity.DropDownItems).
        /// </summary>
        private static ToolStripMenuItem? FindMenuItem(ToolStripItemCollection items, string text)
        {
            foreach (ToolStripItem item in items)
            {
                if (item is ToolStripMenuItem menuItem)
                {
                    if (menuItem.Text == text)
                    {
                        return menuItem;
                    }

                    ToolStripMenuItem? found = FindMenuItem(menuItem.DropDownItems, text);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }

            return null;
        }

        [TestMethod]
        [STAThread]
        public void ContextMenuStrip_ContainsWindowModeItems()
        {
            ContextMenuStrip menu = _widget.ContextMenuStrip;
            Assert.IsNotNull(menu);

            Assert.IsNotNull(FindMenuItem(menu.Items, "Click Through"));
            Assert.IsNotNull(FindMenuItem(menu.Items, "No Window Handle"));
        }

        [TestMethod]
        [STAThread]
        public void ContextMenuStrip_WindowModeItems_AreCheckable()
        {
            ContextMenuStrip menu = _widget.ContextMenuStrip;
            ToolStripMenuItem clickThrough = FindMenuItem(menu.Items, "Click Through")!;
            ToolStripMenuItem noWindowHandle = FindMenuItem(menu.Items, "No Window Handle")!;

            Assert.IsTrue(clickThrough.CheckOnClick);
            Assert.IsTrue(noWindowHandle.CheckOnClick);
        }

        [TestMethod]
        [STAThread]
        public void ContextMenuStrip_KeepOpen_IsWiredOnClickThroughAndNoWindowHandle()
        {
            // (a) Depth-Counter hochzählen: Klick auf ein Checkable-Item.
            ContextMenuStrip menu = _widget.ContextMenuStrip;
            ToolStripMenuItem clickThrough = FindMenuItem(menu.Items, "Click Through")!;
            ToolStripMenuItem noWindowHandle = FindMenuItem(menu.Items, "No Window Handle")!;

            // Der Depth-Counter wird per Reflection gelesen (privates Feld).
            int depthBefore = GetKeepMenuOpenDepth();
            Assert.AreEqual(0, depthBefore);

            clickThrough.PerformClick();
            Assert.AreEqual(1, GetKeepMenuOpenDepth(), "Click auf Checkable-Item erhöht den Depth-Counter.");

            noWindowHandle.PerformClick();
            Assert.AreEqual(2, GetKeepMenuOpenDepth());
        }

        [TestMethod]
        [STAThread]
        public void ContextMenuStrip_KeepOpen_ClosingCancelOnItemClicked()
        {
            // (a) Depth-Counter + Closing-Cancel: ein ItemClicked-Close wird
            // gecancelt und der Counter dekrementiert. Das Closing-Event ist
            // mit KeepDropDownOpenOnCheckableItemClick verdrahtet (private
            // WindowWidget-Methode) — direkt aufrufen wie der echte
            // DropDown-Close.
            SetNonPublicField("_keepMenuOpenDepth", _widget, 1);

            MethodInfo keepOpen = typeof(WindowWidget).GetMethod(
                "KeepDropDownOpenOnCheckableItemClick", NonPublicInstance)!;

            ToolStripDropDownClosingEventArgs args = new(ToolStripDropDownCloseReason.ItemClicked)
            {
                Cancel = false
            };

            keepOpen.Invoke(_widget, new object?[] { _widget.ContextMenuStrip, args });

            Assert.IsTrue(args.Cancel, "ItemClicked-Close muss gecancelt werden (Depth > 0).");
            Assert.AreEqual(0, GetKeepMenuOpenDepth(), "Depth-Counter wird dekrementiert.");
        }

        // ── Persistenz: Window-Mode-Felder ─────────────────────────────────────

        [TestMethod]
        public void WidgetPersistentSettings_WindowModeFields_Defaults()
        {
            WidgetPersistentSettings settings = new();

            Assert.IsFalse(settings.ClickThroughEnabled);
            Assert.AreEqual("Ctrl", settings.ClickThroughModifier);
            Assert.IsFalse(settings.NoWindowHandle);
        }

        [TestMethod]
        public void WidgetPersistentSettings_WindowModeFields_RoundTrip()
        {
            WidgetPersistentSettings settings = new()
            {
                ClickThroughEnabled = true,
                ClickThroughModifier = "Alt",
                NoWindowHandle = true
            };

            string json = JsonSerializer.Serialize(settings);
            WidgetPersistentSettings restored = JsonSerializer.Deserialize<WidgetPersistentSettings>(json)!;

            Assert.IsTrue(restored.ClickThroughEnabled);
            Assert.AreEqual("Alt", restored.ClickThroughModifier);
            Assert.IsTrue(restored.NoWindowHandle);
        }

        // ── Designer-Struktur: Kind-Controls ───────────────────────────────────

        [TestMethod]
        [STAThread]
        public void Designer_ChildControls_ArePresent()
        {
            Assert.IsNotNull(_widget.Controls.OfType<PictureBox>().SingleOrDefault(c => c.Name == "pictureBox_cpu"));
            Assert.IsNotNull(_widget.Controls.OfType<DynamicGradientProgressBar>().SingleOrDefault(c => c.Name == "progRam"));
            Assert.IsNotNull(_widget.Controls.OfType<DynamicGradientProgressBar>().SingleOrDefault(c => c.Name == "progVram"));
        }

        [TestMethod]
        [STAThread]
        public void Designer_ProgressBars_ReplaceLegacyBars()
        {
            // InitializeProgressBars blendet die Legacy-ProgressBar aus und
            // ersetzt sie durch die DynamicGradientProgressBar.
            ProgressBar legacyRam = _widget.Controls.OfType<ProgressBar>().Single(c => c.Name == "progressBar_ram");
            Assert.IsFalse(legacyRam.Visible, "Legacy-ProgressBar muss unsichtbar sein.");

            DynamicGradientProgressBar progRam = FindProgRam();
            Assert.AreEqual(legacyRam.Size, progRam.Size);
            Assert.AreEqual(legacyRam.Location, progRam.Location);
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        private int GetKeepMenuOpenDepth() =>
            (int)(typeof(WindowWidget).GetField("_keepMenuOpenDepth", NonPublicInstance)!.GetValue(_widget) ?? 0);

        private static void RaisePaint(Control control)
        {
            MethodInfo onPaint = typeof(Control).GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using PaintEventArgs args = new(control.CreateGraphics(), new Rectangle(Point.Empty, control.Size));
            onPaint.Invoke(control, new object[] { args });
        }

        private static RecordingWindowWidget CreateRecordingWidget()
        {
            RecordingWindowWidget widget = new();
            widget.CreateControl();
            return widget;
        }

        private static void DisposeWidget(WindowWidget widget)
        {
            if (typeof(WindowWidget).GetField("UpdateTimer", NonPublicInstance)?.GetValue(widget)
                    is WinFormsTimer timer)
            {
                timer.Stop();
            }

            widget.Dispose();
        }

        private PictureBox EnsurePicture() => EnsurePicture(_widget);

        private static PictureBox EnsurePicture(WindowWidget widget)
        {
            PictureBox pictureBox = widget.Controls.OfType<PictureBox>().Single(c => c.Name == "pictureBox_cpu");
            if (!pictureBox.IsHandleCreated)
            {
                pictureBox.CreateControl();
            }

            if (!pictureBox.IsHandleCreated)
            {
                MethodInfo? createHandle = typeof(Control).GetMethod(
                    "CreateHandle", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                createHandle?.Invoke(pictureBox, Array.Empty<object?>());
            }

            Assert.IsTrue(pictureBox.IsHandleCreated);
            return pictureBox;
        }

        private DynamicGradientProgressBar FindProgRam()
        {
            DynamicGradientProgressBar bar = _widget.Controls
                .OfType<DynamicGradientProgressBar>()
                .Single(c => c.Name == "progRam");
            if (!bar.IsHandleCreated)
            {
                bar.CreateControl();
            }

            if (!bar.IsHandleCreated)
            {
                MethodInfo? createHandle = typeof(Control).GetMethod(
                    "CreateHandle", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                createHandle?.Invoke(bar, Array.Empty<object?>());
            }

            Assert.IsTrue(bar.IsHandleCreated);
            return bar;
        }

        private static void SetNonPublicField(string name, object target, object? value) =>
            typeof(WindowWidget).GetField(name, NonPublicInstance)!.SetValue(target, value);

        private static Message CreateMessage(IntPtr hWnd, int msg)
        {
            Message message = default;
            message.HWnd = hWnd;
            message.Msg = msg;
            return message;
        }

        private sealed class RecordingWindowWidget : WindowWidget
        {
            internal readonly List<(IntPtr ChildHandle, IntPtr LParam)> ChildDrags = new();

            internal override void BeginChildControlDrag(IntPtr childHandle, IntPtr lParam)
            {
                ChildDrags.Add((childHandle, lParam));
            }
        }
    }
}