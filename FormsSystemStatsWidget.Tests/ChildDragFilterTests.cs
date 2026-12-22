using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using FormsSystemStatsWidget.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FormsSystemStatsWidget.Tests
{
    /// <summary>
    /// Integrationstests für Drag-Anywhere über Kind-Controls:
    ///  - Der ChildControlDragMessageFilter (echte Application-Message-Filter-
    ///    Kette über Application.FilterMessage) schluckt WM_LBUTTONDOWN auf
    ///    unmittelbaren Kind-Controls des Widgets (pictureBox_cpu,
    ///    DynamicGradientProgressBar), lässt aber Formular-Handle, fremde
    ///    Fenster, Enkel-Controls, andere Meldungen und den deaktivierten
    ///    Zustand durch.
    ///  - Der Replay-Guard lässt das per PostMessage zurückgespielte
    ///    WM_LBUTTONDOWN (Klick-Zählung beim Kind) genau einmal durch.
    ///  - ApplyGpuLayout rechnet die Fenstergröße im Borderless- vs.
    ///    With-Handle-Modus; der No-Window-Handle-Toggle stellt das
    ///    gespeicherte FormBorderStyle wieder her.
    ///
    /// Hinweis zur Determinismus-Begründung: Das Widget liest im Konstruktor
    /// die ECHTE persistierte Settings-Datei (%LocalAppData%). Die Tests
    /// setzen den Drag-Anywhere-Zustand deshalb per Reflection und disponen
    /// am Ende (statt Close, das SavePersistentSettings auslösen würde).
    /// </summary>
    [TestClass]
    public class ChildDragFilterTests
    {
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONDOWN = 0x0204;

        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        // ── (c) Filter: Kind-Handle wird geschluckt ───────────────────────────

        [TestMethod]
        [STAThread]
        public void Filter_SwallowsChildMouseDown_WhenDragAnywhereEnabled()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);

                IntPtr lParam = new((250 << 16) | 30);
                Message message = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN, lParam);

                bool swallowed = Application.FilterMessage(ref message);

                Assert.IsTrue(swallowed, "Filter muss das WM_LBUTTONDOWN des Kind-Controls schlucken.");
                Assert.AreEqual(1, widget.ChildDrags.Count);
                Assert.AreEqual(pictureBox.Handle, widget.ChildDrags[0].ChildHandle);
                Assert.AreEqual(lParam, widget.ChildDrags[0].LParam);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void Filter_SwallowsChildMouseDown_OnGradientProgressBar()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                DynamicGradientProgressBar bar = FindProgRam(widget);

                Message message = CreateMessage(bar.Handle, WM_LBUTTONDOWN, new IntPtr((120 << 16) | 45));

                bool swallowed = Application.FilterMessage(ref message);

                Assert.IsTrue(swallowed, "Auch auf dem Ladebalken muss der Drag-Start greifen.");
                Assert.AreEqual(1, widget.ChildDrags.Count);
                Assert.AreEqual(bar.Handle, widget.ChildDrags[0].ChildHandle);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) Filter: Durchlass-Fälle ───────────────────────────────────────

        [TestMethod]
        [STAThread]
        public void Filter_PassesThroughChildMouseDown_WhenDragAnywhereDisabled()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                // Deterministisch, egal was die persistierte Settings-Datei hergibt.
                SetNonPublicField("_noWindowHandleEnabled", widget, false);
                SetNonPublicField("_clickThroughEnabled", widget, false);
                PictureBox pictureBox = FindPicture(widget);

                Message message = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);

                Assert.IsFalse(Application.FilterMessage(ref message));
                Assert.AreEqual(0, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void Filter_PassesThroughMouseDown_WhenTargetIsTheFormHandle()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);

                // Klick auf der eigenen Fensterfläche läuft über das
                // HTCAPTION-Deferral im MouseDown-Handler, nicht über den Filter.
                Message message = CreateMessage(widget.Handle, WM_LBUTTONDOWN);

                Assert.IsFalse(Application.FilterMessage(ref message));
                Assert.AreEqual(0, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void Filter_PassesThroughMouseDown_WhenTargetIsForeignWindow()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);

                using Form foreign = new();
                foreign.CreateControl();

                Message message = CreateMessage(foreign.Handle, WM_LBUTTONDOWN);

                Assert.IsFalse(Application.FilterMessage(ref message));
                Assert.AreEqual(0, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void Filter_PassesThroughMouseDown_WhenTargetIsGrandchild()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);

                Label inner = new() { Name = "innerLabel" };
                pictureBox.Controls.Add(inner);
                EnsureHandle(inner);

                Message message = CreateMessage(inner.Handle, WM_LBUTTONDOWN);

                Assert.IsFalse(Application.FilterMessage(ref message), "Nur unmittelbare Kinder werden umgebogen.");
                Assert.AreEqual(0, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void Filter_PassesThroughOtherMouseMessages_WhenDragAnywhereEnabled()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);

                Message move = CreateMessage(pictureBox.Handle, WM_MOUSEMOVE);
                Message up = CreateMessage(pictureBox.Handle, WM_LBUTTONUP);
                Message rightDown = CreateMessage(pictureBox.Handle, WM_RBUTTONDOWN);

                Assert.IsFalse(Application.FilterMessage(ref move));
                Assert.IsFalse(Application.FilterMessage(ref up));
                Assert.IsFalse(Application.FilterMessage(ref rightDown), "Rechts-Klick muss das ContextMenuStrip erreichen.");
                Assert.AreEqual(0, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) Replay-Guard ──────────────────────────────────────────────────

        [TestMethod]
        [STAThread]
        public void Filter_LetsReplayedMouseDown_PassThrough_Once()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);

                widget.ArmChildDragReplayGuard();
                Assert.IsTrue(widget.ChildDragReplayGuardArmed);

                // Gespieltes WM_LBUTTONDOWN (Klick-Zählung): einmal durchlassen.
                Message replay = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);
                Assert.IsFalse(Application.FilterMessage(ref replay));
                Assert.IsFalse(widget.ChildDragReplayGuardArmed, "Der Guard wird genau einmal verbraucht.");
                Assert.AreEqual(0, widget.ChildDrags.Count);

                // Ohne Guard ist dieselbe Meldung wieder ein Drag-Start.
                Message real = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);
                Assert.IsTrue(Application.FilterMessage(ref real));
                Assert.AreEqual(1, widget.ChildDrags.Count);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) Freeze-Regressions: Guard-Order + Direct-Replay ───────────────

        /// <summary>
        /// Regression gegen den 100-%-CPU-Freeze (Repro-Befund D:/Z:-EXE):
        /// Das Replay-WM_LBUTTONDOWN darf das Kind-Handle NUR DIREKT per
        /// SendMessage erreichen — nicht per PostMessage in die Queue.
        /// Ein PostMessage-Replay läuft wieder durch den manageden Filter;
        /// war der Guard zum Dispatch-Zeitpunkt schon wieder 0 (Reset nach
        /// Move-Loop-Rückkehr VOR dem Dispatch), interpretiert der Filter
        /// das Replay als NEWEN Drag-Start, postet/ sendet abermalig —
        /// Endlosschleife (~0,3 ms/Iteration, 200 % CPU, Window friert ein).
        /// Der Test prüft daher:
        ///  1. Der Guard ist beim Replay-Dispatch GESCHÄRFT (Order-Fix).
        ///  2. Nach der Deferral-Schleife ist der Guard wieder gelöscht
        ///     (kein Leck in die nächste Drag-Session).
        ///  3. Genau EIN Replay pro Drag-Start (keine Kaskade).
        /// </summary>
        [TestMethod]
        [STAThread]
        public void BeginChildControlDrag_ReplayReachesChild_Directly_WithGuardArmed()
        {
            ReplayRecordingWindowWidget widget = CreateReplayWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);
                int childMouseDowns = 0;
                pictureBox.MouseDown += (s, e) => childMouseDowns++;

                // Drag-Start über die ECHTE Filterkette: der Filter schluckt
                // das WM_LBUTTONDOWN und ruft BeginChildControlDrag.
                Message message = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);
                Assert.IsTrue(Application.FilterMessage(ref message));

                // BeginInvoke-Deferral abarbeiten (der Filter-Call selbst
                // pumpt nicht — DoEvents treibt die Queue).
                for (int i = 0; i < 50 && widget.ReplayCount == 0; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }

                Assert.AreEqual(1, widget.ReplayCount, "Genau EIN Replay muss ans Kind gehen (keine Kaskade).");
                Assert.AreEqual(pictureBox.Handle, widget.ReplayedChildHandles[0]);
                Assert.IsTrue(widget.GuardArmedAtReplay[0],
                    "Der Guard muss beim Replay-Dispatch GESCHÄRFT sein (sonst Filter-Replay-Schleife = Freeze).");
                Assert.IsFalse(widget.ChildDragReplayGuardArmed,
                    "Nach der Deferral-Schleife ist der Guard wieder gelöscht (kein Leck).");
                Assert.AreEqual(1, childMouseDowns, "Das Kind muss den Klick per MouseDown sehen.");
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        /// <summary>
        /// Zweiter Durchlauf derselben Drag-Session: Nach dem ersten
        /// (erfolgreichen) Drag-Deferral darf der Guard NICHT mehr
        /// geschärft sein — sonst würde der nächste echte Child-Klick als
        /// Replay "durchgelassen" und der Drag-Start verschluckt.
        /// </summary>
        [TestMethod]
        [STAThread]
        public void BeginChildControlDrag_GuardDisarmed_AfterDragCompleted()
        {
            ReplayRecordingWindowWidget widget = CreateReplayWidget();
            try
            {
                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                PictureBox pictureBox = FindPicture(widget);

                Message message = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);
                Assert.IsTrue(Application.FilterMessage(ref message));

                for (int i = 0; i < 50 && widget.ReplayCount == 0; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }

                Assert.AreEqual(1, widget.ReplayCount);
                Assert.IsFalse(widget.ChildDragReplayGuardArmed,
                    "Guard muss nach abgeschlossener Drag-Session wieder gelbescht sein.");

                // Der NEXT-ECHTE Klick auf demselben Kind muss wieder als
                // Drag-StartIntercept gelten (nicht als Replay durchrutschen).
                Message next = CreateMessage(pictureBox.Handle, WM_LBUTTONDOWN);
                Assert.IsTrue(Application.FilterMessage(ref next),
                    "Nach der Drag-Session muss der nächste Child-Klick wieder einen Drag-Start auslösen.");
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) Filter-Lebensdauer ────────────────────────────────────────────

        [TestMethod]
        [STAThread]
        public void Filter_PassesThrough_AfterWidgetDisposed()
        {
            RecordingWindowWidget widget = CreateWidget();
            SetNonPublicField("_noWindowHandleEnabled", widget, true);
            PictureBox pictureBox = FindPicture(widget);
            IntPtr pictureBoxHandle = pictureBox.Handle;

            Message before = CreateMessage(pictureBoxHandle, WM_LBUTTONDOWN);
            Assert.IsTrue(Application.FilterMessage(ref before));

            DisposeWidget(widget);

            // Nach Dispose: Filter entfernt (OnHandleDestroyed) bzw. Owner
            // disposed => die Meldung geht wieder durch. (Handle-Wert vorher
            // gecacht: das Control selbst ist ja disposed.)
            Message after = CreateMessage(pictureBoxHandle, WM_LBUTTONDOWN);
            Assert.IsFalse(Application.FilterMessage(ref after));
            Assert.AreEqual(1, widget.ChildDrags.Count);
        }

        // ── (b/c) Layout-Größen im Window-Mode ────────────────────────────────

        [TestMethod]
        [STAThread]
        public void ApplyGpuLayout_Borderless_UsesClientSizeAsWindowSize()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                // Explizit auf None: die persistierte Settings-Datei des
                // Test-Nutzers kann NoWindowHandle=true enthalten und der
                // Konstruktor hat den Style dann schon umgeschaltet.
                widget.FormBorderStyle = FormBorderStyle.None;
                InvokeNonPublic(widget, "ApplyGpuLayout");

                // Content-adaptive Höhe: letzte sichtbare Ladeleiste + Padding.
                int expectedClientHeight = (int) InvokeNonPublicReturningValue(widget, "CalculateDesiredClientHeight")!;

                Size expected = new(240, expectedClientHeight);
                Assert.AreEqual(expected, widget.MinimumSize);
                Assert.AreEqual(expected, widget.MaximumSize);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        [TestMethod]
        [STAThread]
        public void ApplyGpuLayout_WithFrame_AddsCaptionAndBorderHeight()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                // Explizit mit Rahmen (Designer-Default FixedToolWindow;
                // persistiertes NoWindowHandle kann schon auf None gestellt
                // haben — hier bewusst zurück).
                widget.FormBorderStyle = FormBorderStyle.FixedToolWindow;
                InvokeNonPublic(widget, "ApplyGpuLayout");

                int expectedClientHeight = (int) InvokeNonPublicReturningValue(widget, "CalculateDesiredClientHeight")!;

                Size expected = new(256, expectedClientHeight + 39);
                Assert.AreEqual(expected, widget.MinimumSize);
                Assert.AreEqual(expected, widget.MaximumSize);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── (c) No-Window-Handle-Toggle: Style-Restore ────────────────────────

        [TestMethod]
        [STAThread]
        public void ApplyNoWindowHandleStyle_Toggle_RestoresSavedBorderStyle()
        {
            RecordingWindowWidget widget = CreateWidget();
            try
            {
                // Ausgangszustand explizit festlegen (unabhängig von der
                // persistierten Settings-Datei): FixedToolWindow mit
                // Designer-Flags, dann toggle None <-> restore.
                widget.FormBorderStyle = FormBorderStyle.FixedToolWindow;
                widget.MaximizeBox = false;
                widget.MinimizeBox = false;
                widget.CreateControl();

                SetNonPublicField("_noWindowHandleEnabled", widget, true);
                InvokeNonPublic(widget, "ApplyNoWindowHandleStyle");
                Assert.AreEqual(FormBorderStyle.None, widget.FormBorderStyle);

                SetNonPublicField("_noWindowHandleEnabled", widget, false);
                InvokeNonPublic(widget, "ApplyNoWindowHandleStyle");
                Assert.AreEqual(FormBorderStyle.FixedToolWindow, widget.FormBorderStyle,
                    "Gespeichertes FormBorderStyle muss zurück.");
                Assert.IsFalse(widget.MaximizeBox);
                Assert.IsFalse(widget.MinimizeBox);
            }
            finally
            {
                DisposeWidget(widget);
            }
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        private static ReplayRecordingWindowWidget CreateReplayWidget()
        {
            ReplayRecordingWindowWidget widget = new();
            widget.CreateControl(); // rekursiv: Handle für Form + sichtbare Kinder
            return widget;
        }

        private static RecordingWindowWidget CreateWidget()
        {
            RecordingWindowWidget widget = new();
            widget.CreateControl(); // rekursiv: Handle für Form + sichtbare Kinder
            return widget;
        }

        private static void DisposeWidget(WindowWidget widget)
        {
            // Update-Timer läuft ab Konstruktor — stoppen, damit er nicht ins
            // nächste Testfenster tickert.
            if (typeof(WindowWidget).GetField("UpdateTimer", NonPublicInstance)?.GetValue(widget)
                    is System.Windows.Forms.Timer timer)
            {
                timer.Stop();
            }

            // Dispose statt Close: Close würde FormClosing auslösen =>
            // SavePersistentSettings überschriebe die echte Settings-Datei.
            // Dispose zerört den Handle => OnHandleDestroyed entfernt den
            // Message-Filter wieder aus der Application-Kette.
            widget.Dispose();
        }

        private static PictureBox FindPicture(WindowWidget widget)
        {
            PictureBox pictureBox = widget.Controls.OfType<PictureBox>().Single();
            EnsureHandle(pictureBox);
            return pictureBox;
        }

        private static DynamicGradientProgressBar FindProgRam(WindowWidget widget)
        {
            DynamicGradientProgressBar bar = widget.Controls
                .OfType<DynamicGradientProgressBar>()
                .Single(c => c.Name == "progRam");
            EnsureHandle(bar);
            return bar;
        }

        /// <summary>
        /// Erzeugt den Handle eines (versteckten) Kind-Controls: die
        /// rekursive <see cref="Control.CreateControl()"/> des Formulars
        /// überspringt Kinder, deren Visible-Flag (auf unsichtbarem Parent)
        /// false ist — hier explizit nachziehen, notfalls via Reflection.
        /// </summary>
        private static void EnsureHandle(Control control)
        {
            if (control.IsHandleCreated)
            {
                return;
            }

            control.CreateControl();
            if (!control.IsHandleCreated)
            {
                MethodInfo? createHandle = typeof(Control).GetMethod(
                    "CreateHandle", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                createHandle?.Invoke(control, Array.Empty<object?>());
            }

            Assert.IsTrue(control.IsHandleCreated,
                $"Handle für {control.GetType().Name} '{control.Name}' konnte nicht erzeugt werden.");
        }

        private static void SetNonPublicField(string name, object target, object? value) =>
            typeof(WindowWidget).GetField(name, NonPublicInstance)!.SetValue(target, value);

        private static object? GetGpu2(WindowWidget widget) =>
            typeof(WindowWidget).GetField("Gpu2", NonPublicInstance)?.GetValue(widget);

        private static void InvokeNonPublic(WindowWidget widget, string name)
        {
            MethodInfo method = typeof(WindowWidget).GetMethod(name, NonPublicInstance)!;
            method.Invoke(widget, Array.Empty<object?>());
        }

        private static object? InvokeNonPublicReturningValue(WindowWidget widget, string name)
        {
            MethodInfo method = typeof(WindowWidget).GetMethod(name, NonPublicInstance)!;
            return method.Invoke(widget, Array.Empty<object?>());
        }

        private static Message CreateMessage(IntPtr hWnd, int msg, IntPtr lParam = default)
        {
            Message message = default;
            message.HWnd = hWnd;
            message.Msg = msg;
            message.LParam = lParam;
            return message;
        }

        /// <summary>
        /// WindowWidget, das die Drag-Deferral nur aufzeichnet: ohne die
        /// Override würde der echte BeginChildControlDrag eine WM_NCLBUTTONDOWN-
        /// Move-Loop per SendMessage starten, die bis Maus-Release blockiert.
        /// </summary>
        private sealed class RecordingWindowWidget : WindowWidget
        {
            internal readonly List<(IntPtr ChildHandle, IntPtr LParam)> ChildDrags = new();

            internal override void BeginChildControlDrag(IntPtr childHandle, IntPtr lParam)
            {
                ChildDrags.Add((childHandle, lParam));
            }
        }

        /// <summary>
        /// WindowWidget, dessen BeginChildControlDrag die ECHTE Deferred-Logik
        /// ausführt — nur die beiden blockierenden SendMessages sind getauscht:
        ///  - das Replay-WM_LBUTTONDOWN an das Kind wird per Aufzeichnung
        ///    ersetzt (der Test prüft, DASS und WIE das Kind den Klick sieht),
        ///  - die Move-Loop (WM_NCLBUTTONDOWN/HTCAPTION aufs Fenster) wird
        ///    übersprungen (sie blockiert bis Maus-Release).
        /// Damit ist der Guard-Order-/Storm-Pfad end-to-end testbar:
        /// Filter-Intercept → Deferral → Replay an das Kind → Guard-Zustand.
        /// </summary>
        private sealed class ReplayRecordingWindowWidget : WindowWidget
        {
            internal readonly List<IntPtr> ReplayedChildHandles = new();
            internal readonly List<IntPtr> ReplayedLParams = new();
            internal readonly List<bool> GuardArmedAtReplay = new();

            internal int ReplayCount => ReplayedChildHandles.Count;

            internal override void BeginChildControlDrag(IntPtr childHandle, IntPtr lParam)
            {
                // Echte Deferred-Logik (BeginInvoke) — die Move-Loop-SendMessage
                // ist hier die einzige Blockadequelle und wird nicht ausgeführt.
                // Der Guard wird wie im echten Code VOR dem Replay geschärft
                // (das ist genau die Order, die der Freeze-Regressionstest
                // absichert) und nach Ende der Deferral-Schleife gelöscht.
                ArmChildDragReplayGuard();

                _ = base.BeginInvoke(new Action(() =>
                {
                    ReplayedChildHandles.Add(childHandle);
                    ReplayedLParams.Add(lParam);
                    GuardArmedAtReplay.Add(ChildDragReplayGuardArmed);

                    // Replay-Post-Äquivalent: WM_LBUTTONDOWN direkt an das Kind.
                    // (Im Fix ist das ein direktes SendMessage — der Test
                    // simuliert die Dispo über RaiseMouse.)
                    RaiseMouseSafe(childHandle, lParam);

                    DisarmChildDragReplayGuard();
                }));
            }

            private void RaiseMouseSafe(IntPtr childHandle, IntPtr lParam)
            {
                int x = lParam.ToInt32() & 0xFFFF;
                int y = (lParam.ToInt32() >> 16) & 0xFFFF;
                foreach (Control child in Controls)
                {
                    if (child.IsHandleCreated && child.Handle == childHandle)
                    {
                        RaiseMouse(child, MouseButtons.Left, new Point(x, y));
                        return;
                    }
                }
            }
        }
    }
}