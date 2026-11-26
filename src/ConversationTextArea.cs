using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Automation;
using System.Windows.Forms;
using UiRect = System.Windows.Rect;

namespace CodexUsageOverlay
{
    internal sealed class ConversationTextArea
    {
        internal readonly IntPtr Window;
        private readonly uint processId;
        private readonly Size windowSize;
        private readonly int dpi;
        private readonly Rectangle localBounds;

        internal ConversationTextArea(IntPtr window, uint processId, Size windowSize, int dpi, Rectangle localBounds)
        {
            Window = window;
            this.processId = processId;
            this.windowSize = windowSize;
            this.dpi = dpi;
            this.localBounds = localBounds;
        }

        internal Rectangle? Resolve(IntPtr window, uint currentProcessId, Rectangle currentBounds, int currentDpi)
        {
            if (window != Window || currentProcessId != processId ||
                currentBounds.Size != windowSize || currentDpi != dpi)
                return null;
            var screenBounds = localBounds;
            screenBounds.Offset(currentBounds.Location);
            return screenBounds;
        }

        internal static long? Estimate(IntPtr window, Rectangle screenBounds)
        {
            var root = AutomationElement.FromHandle(window);
            var area = new UiRect(screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height);
            return Estimate(root, root, area);
        }

        internal static bool TryEstimateTranscript(IntPtr window, out long? count)
        {
            var root = AutomationElement.FromHandle(window);
            AutomationElement transcript = null;
            UiRect area = UiRect.Empty;
            count = null;
            var cache = new CacheRequest();
            cache.Add(AutomationElement.ClassNameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            using (cache.Activate())
            {
                var groups = root.FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
                foreach (AutomationElement group in groups)
                {
                    var bounds = group.Cached.BoundingRectangle;
                    if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
                        Array.IndexOf(group.Cached.ClassName.Split(' '), "thread-scroll-container") < 0)
                        continue;
                    if (transcript != null)
                        return false;
                    transcript = group;
                    area = bounds;
                }
            }
            if (transcript == null)
                return false;
            count = Estimate(root, transcript, area);
            return true;
        }

        private static long? Estimate(AutomationElement root, AutomationElement scope, UiRect area)
        {
            var editorBounds = new List<UiRect>();
            long units = 0;
            var cache = new CacheRequest();
            cache.Add(AutomationElement.BoundingRectangleProperty);
            var visible = new PropertyCondition(AutomationElement.IsOffscreenProperty, false);
            using (cache.Activate())
            {
                var editors = root.FindAll(TreeScope.Descendants, new AndCondition(visible,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)));
                foreach (AutomationElement editor in editors)
                {
                    var bounds = editor.Cached.BoundingRectangle;
                    if (area.IntersectsWith(bounds))
                        editorBounds.Add(bounds);
                }

                var text = scope.FindAll(TreeScope.Descendants, new AndCondition(visible,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
                foreach (AutomationElement leaf in text)
                    if (IncludesText(area, leaf.Cached.BoundingRectangle, editorBounds))
                        units += VisibleTokenEstimate.CountUnits(leaf.Current.Name);
            }
            return units > 0 ? VisibleTokenEstimate.ToTokens(units) : (long?)null;
        }

        internal static bool IncludesText(UiRect area, UiRect text, IList<UiRect> editors)
        {
            if (text.IsEmpty || text.Width <= 0 || text.Height <= 0 || !area.Contains(text))
                return false;
            foreach (UiRect editor in editors)
                if (editor.IntersectsWith(text))
                    return false;
            return true;
        }
    }

    internal sealed class TextAreaSelection : Form
    {
        private Point? start;
        internal Rectangle SelectedBounds { get; private set; }

        internal TextAreaSelection(Rectangle windowBounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;
            Cursor = Cursors.Cross;
            BackColor = Color.FromArgb(15, 23, 34);
            Opacity = 0.38;
            Bounds = windowBounds;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                start = e.Location;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (start.HasValue)
            {
                SelectedBounds = DragBounds(start.Value, e.Location);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !start.HasValue)
                return;
            SelectedBounds = DragBounds(start.Value, e.Location);
            Capture = false;
            start = null;
            if (SelectedBounds.Width >= 24 && SelectedBounds.Height >= 24)
                DialogResult = DialogResult.OK;
            else
                Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
                DialogResult = DialogResult.Cancel;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            TextRenderer.DrawText(e.Graphics, "拖动框选聊天正文，按 Esc 取消", Font,
                new Rectangle(0, 12, ClientSize.Width, 32), Color.White, TextFormatFlags.HorizontalCenter);
            if (!SelectedBounds.IsEmpty)
            {
                e.Graphics.FillRectangle(Brushes.SteelBlue, SelectedBounds);
                e.Graphics.DrawRectangle(Pens.White, SelectedBounds);
            }
        }

        private Rectangle DragBounds(Point first, Point last)
        {
            return Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(
                Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
                Math.Max(first.X, last.X), Math.Max(first.Y, last.Y)));
        }
    }
}
