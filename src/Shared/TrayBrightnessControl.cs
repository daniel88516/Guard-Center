using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace GuardCenter
{
    internal sealed class TrayBrightnessControl : Forms.UserControl
    {
        private readonly Forms.Label caption;
        private readonly Forms.Label percentage;
        private readonly BrightnessSlider slider;
        private readonly Forms.ToolTip toolTip;

        public TrayBrightnessControl(Action<int> onChanged)
        {
            AutoScaleMode = Forms.AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            Size = new Size(250, 64);
            BackColor = SystemColors.Window;
            ForeColor = SystemColors.MenuText;
            caption = new Forms.Label
            {
                Text = "螢幕亮度",
                AutoSize = false,
                Location = new Point(12, 5),
                Size = new Size(140, 22),
                Anchor = Forms.AnchorStyles.Top | Forms.AnchorStyles.Left | Forms.AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleLeft
            };
            percentage = new Forms.Label
            {
                Text = "偵測中…",
                Location = new Point(152, 5),
                Size = new Size(86, 22),
                Anchor = Forms.AnchorStyles.Top | Forms.AnchorStyles.Right,
                ForeColor = SystemColors.GrayText,
                TextAlign = ContentAlignment.MiddleRight
            };
            slider = new BrightnessSlider
            {
                Location = new Point(12, 29),
                Size = new Size(226, 28),
                Anchor = Forms.AnchorStyles.Top | Forms.AnchorStyles.Left | Forms.AnchorStyles.Right,
                Enabled = false,
                AccessibleName = "螢幕亮度"
            };
            toolTip = new Forms.ToolTip();
            toolTip.SetToolTip(slider, "拖曳調整所有支援的螢幕，方向鍵每次調整 1%。");
            // Scroll is raised by user input, never by a monitor readback.
            slider.Scroll += delegate
            {
                percentage.Text = slider.Value + "%";
                onChanged(slider.Value);
            };
            Controls.Add(caption);
            Controls.Add(percentage);
            Controls.Add(slider);
        }

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            if (Parent is Forms.ToolStrip menu)
            {
                BackColor = menu.Renderer is Forms.ToolStripProfessionalRenderer renderer
                    ? renderer.ColorTable.ToolStripDropDownBackground : menu.BackColor;
                Font = menu.Font;
            }
        }

        public void UpdateMonitors(IList<DisplayGuardMonitorInfo> monitors)
        {
            // A hardware response must not move the thumb during a drag or queued write.
            if (slider.Capture)
            {
                return;
            }
            int count = 0;
            int total = 0;
            int first = -1;
            bool mixed = false;
            bool busy = false;
            string error = string.Empty;
            foreach (DisplayGuardMonitorInfo monitor in monitors)
            {
                if (!monitor.SupportsBrightness)
                {
                    continue;
                }
                int value = Math.Clamp(monitor.BrightnessPercent, 0, 100);
                if (first < 0) first = value;
                mixed |= first != value;
                total += value;
                count++;
                busy |= monitor.IsBusy;
                if (!string.IsNullOrWhiteSpace(monitor.LastError)) error = monitor.LastError;
            }
            slider.Enabled = count > 0;
            if (count == 0)
            {
                percentage.Text = "不支援";
                toolTip.SetToolTip(caption, "螢幕需支援 DDC/CI 或 Windows 亮度控制。");
                return;
            }
            if (busy) return;
            slider.Value = total / count;
            percentage.Text = slider.Value + "%"
                + (mixed ? "（平均）" : string.Empty)
                + (!string.IsNullOrEmpty(error) ? " ⚠" : string.Empty);
            toolTip.SetToolTip(caption, !string.IsNullOrEmpty(error) ? error
                : count > 1 ? "調整全部 " + count + " 個支援的螢幕。" : "調整螢幕亮度。");
        }

        private sealed class BrightnessSlider : Forms.Control
        {
            private int value;
            private bool hovered;
            private readonly Color accent = Color.FromArgb(0, 103, 192);
            public event EventHandler Scroll;

            public BrightnessSlider()
            {
                SetStyle(Forms.ControlStyles.UserPaint | Forms.ControlStyles.AllPaintingInWmPaint
                    | Forms.ControlStyles.OptimizedDoubleBuffer | Forms.ControlStyles.ResizeRedraw
                    | Forms.ControlStyles.Selectable, true);
                TabStop = true;
                AccessibleRole = Forms.AccessibleRole.Slider;
                Cursor = Forms.Cursors.Hand;
            }

            [System.ComponentModel.DesignerSerializationVisibility(
                System.ComponentModel.DesignerSerializationVisibility.Hidden)]
            public int Value
            {
                get { return value; }
                set { this.value = Math.Clamp(value, 0, 100); Invalidate(); }
            }

            private float ScaleFactor { get { return DeviceDpi / 96f; } }
            private float Inset { get { return 9 * ScaleFactor; } }

            protected override void OnPaint(Forms.PaintEventArgs e)
            {
                base.OnPaint(e);
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float y = Height / 2f;
                float end = Math.Max(Inset, Width - Inset);
                float x = Inset + (end - Inset) * Value / 100f;
                Color highlight = SystemInformationHighContrast ? SystemColors.Highlight : accent;
                using (var track = new Pen(SystemColors.ControlDark, 3 * ScaleFactor))
                using (var progress = new Pen(Enabled ? highlight : SystemColors.GrayText, 3 * ScaleFactor))
                {
                    track.StartCap = track.EndCap = progress.StartCap = progress.EndCap = LineCap.Round;
                    g.DrawLine(track, Inset, y, end, y);
                    if (Value > 0) g.DrawLine(progress, Inset, y, x, y);
                }
                float radius = 7 * ScaleFactor;
                using (var fill = new SolidBrush(SystemColors.Window))
                using (var border = new Pen(SystemColors.ControlLight, ScaleFactor))
                using (var dot = new SolidBrush(Enabled ? highlight : SystemColors.GrayText))
                {
                    g.FillEllipse(fill, x - radius, y - radius, radius * 2, radius * 2);
                    g.DrawEllipse(border, x - radius, y - radius, radius * 2, radius * 2);
                    float inner = (Capture ? 3 : hovered ? 5 : 4) * ScaleFactor;
                    g.FillEllipse(dot, x - inner, y - inner, inner * 2, inner * 2);
                }
                if (Focused && ShowFocusCues)
                    Forms.ControlPaint.DrawFocusRectangle(g, ClientRectangle);
            }

            private static bool SystemInformationHighContrast { get { return Forms.SystemInformation.HighContrast; } }

            private void ChangeValue(int next)
            {
                next = Math.Clamp(next, 0, 100);
                if (Value == next) return;
                Value = next;
                Scroll?.Invoke(this, EventArgs.Empty);
                AccessibilityNotifyClients(Forms.AccessibleEvents.ValueChange, -1);
            }

            private void ChangeFromMouse(int x)
            {
                ChangeValue((int)Math.Round((x - Inset) * 100 / Math.Max(1, Width - 2 * Inset)));
            }

            protected override void OnMouseDown(Forms.MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != Forms.MouseButtons.Left || !Enabled) return;
                Focus();
                Capture = true;
                ChangeFromMouse(e.X);
            }

            protected override void OnMouseMove(Forms.MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (Capture) ChangeFromMouse(e.X);
            }

            protected override void OnMouseUp(Forms.MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button != Forms.MouseButtons.Left || !Capture) return;
                ChangeFromMouse(e.X);
                Capture = false;
                Invalidate();
            }

            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
            protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); Invalidate(); }
            protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

            protected override bool IsInputKey(Forms.Keys keyData)
            {
                switch (keyData & Forms.Keys.KeyCode)
                {
                    case Forms.Keys.Left: case Forms.Keys.Right: case Forms.Keys.Up: case Forms.Keys.Down:
                    case Forms.Keys.Home: case Forms.Keys.End: case Forms.Keys.PageUp: case Forms.Keys.PageDown:
                        return true;
                    default: return base.IsInputKey(keyData);
                }
            }

            protected override void OnKeyDown(Forms.KeyEventArgs e)
            {
                base.OnKeyDown(e);
                switch (e.KeyCode)
                {
                    case Forms.Keys.Left: case Forms.Keys.Down: ChangeValue(Value - 1); break;
                    case Forms.Keys.Right: case Forms.Keys.Up: ChangeValue(Value + 1); break;
                    case Forms.Keys.PageDown: ChangeValue(Value - 10); break;
                    case Forms.Keys.PageUp: ChangeValue(Value + 10); break;
                    case Forms.Keys.Home: ChangeValue(0); break;
                    case Forms.Keys.End: ChangeValue(100); break;
                    default: return;
                }
                e.Handled = e.SuppressKeyPress = true;
            }

            protected override void OnMouseWheel(Forms.MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                if (e.Delta != 0) ChangeValue(Value + Math.Sign(e.Delta));
            }

            protected override Forms.AccessibleObject CreateAccessibilityInstance()
            {
                return new SliderAccessibleObject(this);
            }

            private sealed class SliderAccessibleObject : Forms.Control.ControlAccessibleObject
            {
                private readonly BrightnessSlider owner;
                public SliderAccessibleObject(BrightnessSlider owner) : base(owner) { this.owner = owner; }
                public override string Value
                {
                    get { return owner.Value + "%"; }
                    set
                    {
                        if (owner.Enabled && int.TryParse(value?.TrimEnd('%'), out int next))
                            owner.ChangeValue(next);
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) toolTip.Dispose();
            base.Dispose(disposing);
        }
    }
}
