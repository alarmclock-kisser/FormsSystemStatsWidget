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
                bool hasSecondGpu = GetGpu2(widget) is not null;
                int expectedHeight = hasSecondGpu ? 271 : 223;

                // Explizit auf None: die persistierte Settings-Datei des
                // Test-Nutzers kann NoWindowHandle=true enthalten und der
                // Konstruktor hat den Style dann schon umgeschaltet.
                widget.FormBorderStyle = FormBorderStyle.None;
                InvokeNonPublic(widget, "ApplyGpuLayout");

                Size expected = new(240, expectedHeight);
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
                bool hasSecondGpu = GetGpu2(widget) is not null;
                int expectedHeight = hasSecondGpu ? 271 : 223;

                // Explizit mit Rahmen (Designer-Default FixedToolWindow;
                // persistiertes NoWindowHandle kann schon auf None gestellt
                // haben — hier bewusst zurück).
                widget.FormBorderStyle = FormBorderStyle.FixedToolWindow;
                InvokeNonPublic(widget, "ApplyGpuLayout");

                Size expected = new(256, expectedHeight + 39);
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

        private static PictureBox FindPicture(RecordingWindowWidget widget)
        {
            PictureBox pictureBox = widget.Controls.OfType<PictureBox>().Single();
            EnsureHandle(pictureBox);
            return pictureBox;
        }

        private static DynamicGradientProgressBar FindProgRam(RecordingWindowWidget widget)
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
    }
}