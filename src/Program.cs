using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodexUsageOverlay
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool created;
            using (var reopen = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexUsageOverlay.Reopen"))
            using (var singleton = new Mutex(true, @"Local\CodexUsageOverlay", out created))
            {
                if (!created)
                {
                    reopen.Set();
                    return;
                }
                Application.EnableVisualStyles();
                using (var context = new OverlayContext(reopen))
                    Application.Run(context);
            }
        }
    }

    internal sealed class OverlayContext : ApplicationContext
    {
        private enum StripMode { Expanded, Collapsed, Minimized }

        private readonly UsageStrip strip;
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 120 };
        private readonly NotifyIcon tray;
        private readonly ToolStripMenuItem stopArea;
        private readonly ToolStripMenuItem minimizeItem;
        private readonly EventWaitHandle reopen;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private IntPtr lastForeground;
        private IntPtr lastDesktopWindow;
        private IntPtr target;
        private bool foregroundIsCodex;
        private bool showingEstimate;
        private StripMode mode;
        private bool restorePending;
        private bool disposed;
        private int generation;
        private long completedAt;
        private long nextSampleAt;
        private Task sample;
        private SessionMonitor monitor;
        private ConversationTextArea textArea;

        internal OverlayContext(EventWaitHandle reopen)
        {
            this.reopen = reopen;
            var selectArea = new ToolStripMenuItem("框选普通 ChatGPT 正文区域");
            selectArea.Click += delegate { SelectTextArea(); };
            menu.Items.Add(selectArea);
            stopArea = new ToolStripMenuItem("停止区域文字估算") { Enabled = false };
            stopArea.Click += delegate { ChangeTextArea(null); };
            menu.Items.Add(stopArea);
            var estimate = new ToolStripMenuItem("估算已复制文字的 Token");
            estimate.Click += delegate { ShowClipboardEstimate(); };
            menu.Items.Add(estimate);
            menu.Items.Add(new ToolStripSeparator());
            minimizeItem = new ToolStripMenuItem("最小化到托盘");
            minimizeItem.Click += delegate
            {
                if (mode == StripMode.Minimized)
                    RestoreStrip();
                else
                    MinimizeStrip();
            };
            menu.Items.Add(minimizeItem);
            var exit = new ToolStripMenuItem("退出 Codex 用量浮窗");
            exit.Click += delegate { ExitThread(); };
            menu.Items.Add(exit);
            strip = new UsageStrip(menu);
            strip.ToggleRequested += delegate
            {
                if (mode == StripMode.Collapsed)
                    RestoreStrip();
                else
                    CollapseStrip();
            };
            tray = new NotifyIcon {
                Icon = SystemIcons.Information, ContextMenuStrip = menu,
                Text = "Codex 会话用量浮窗", Visible = true
            };
            tray.MouseClick += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button == MouseButtons.Left)
                    RestoreStrip();
            };
            timer.Tick += OnTick;
            timer.Start();
        }

        private void MinimizeStrip()
        {
            mode = StripMode.Minimized;
            restorePending = false;
            minimizeItem.Text = "恢复浮窗";
            target = IntPtr.Zero;
            generation++;
            strip.Hide();
        }

        private void CollapseStrip()
        {
            mode = StripMode.Collapsed;
            restorePending = false;
            target = IntPtr.Zero;
            generation++;
            strip.Display(null, null);
        }

        private void RestoreStrip()
        {
            mode = StripMode.Expanded;
            restorePending = true;
            minimizeItem.Text = "最小化到托盘";
        }

        private void SelectTextArea()
        {
            IntPtr window = lastDesktopWindow;
            Rectangle bounds;
            int dpi;
            if (!CodexWindow.IsCodex(window) || !CodexWindow.TryBounds(window, out bounds, out dpi))
            {
                MessageBox.Show("先打开普通 ChatGPT 聊天窗口，再从托盘选择框选。", "区域文字估算",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            uint processId = CodexWindow.ProcessId(window);
            strip.Hide();
            using (var selection = new TextAreaSelection(bounds))
            {
                if (selection.ShowDialog() != DialogResult.OK)
                    return;
                Rectangle currentBounds;
                int currentDpi;
                if (!CodexWindow.TryBounds(window, out currentBounds, out currentDpi) ||
                    currentBounds != bounds || currentDpi != dpi || CodexWindow.ProcessId(window) != processId)
                {
                    MessageBox.Show("框选期间窗口位置或尺寸发生变化，请重新框选。", "区域文字估算",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                ChangeTextArea(new ConversationTextArea(window, processId, bounds.Size, dpi, selection.SelectedBounds));
            }
        }

        private void ChangeTextArea(ConversationTextArea area)
        {
            textArea = area;
            stopArea.Enabled = area != null;
            generation++;
            completedAt = clock.ElapsedMilliseconds;
            nextSampleAt = completedAt;
            showingEstimate = false;
            strip.Display(null, "正在识别当前会话…");
        }

        private static void ShowClipboardEstimate()
        {
            string message;
            try
            {
                long tokens = VisibleTokenEstimate.ToTokens(
                    VisibleTokenEstimate.CountUnits(Clipboard.GetText(TextDataFormat.UnicodeText)));
                message = tokens == 0 ? "先复制你想估算的聊天文字。" :
                    "已复制的文字约 " + Usage.Format(tokens) + " Token。";
            }
            catch (ExternalException)
            {
                message = "暂时读不到剪贴板，请稍后重试。";
            }
            MessageBox.Show(message, "文字 Token 估算", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnTick(object sender, EventArgs args)
        {
            if (reopen.WaitOne(0))
                RestoreStrip();

            // A popup can temporarily become the foreground window while the user selects an action.
            if (menu.Visible || strip.IsDragging)
                return;

            IntPtr foreground = CodexWindow.Foreground();
            if (foreground != lastForeground)
            {
                lastForeground = foreground;
                foregroundIsCodex = CodexWindow.IsCodex(foreground);
            }

            Rectangle targetBounds;
            int dpi;
            if (!foregroundIsCodex || !CodexWindow.TryBounds(foreground, out targetBounds, out dpi))
            {
                if (target != IntPtr.Zero)
                {
                    target = IntPtr.Zero;
                    generation++;
                }
                if (restorePending)
                {
                    strip.Display(null, "浮窗已恢复\n切回 Codex 或 ChatGPT 查看用量");
                    if (!strip.Visible)
                    {
                        Rectangle lastBounds;
                        int lastDpi;
                        if (CodexWindow.IsCodex(lastDesktopWindow) &&
                            CodexWindow.TryBounds(lastDesktopWindow, out lastBounds, out lastDpi))
                            strip.Follow(lastBounds, Screen.FromHandle(lastDesktopWindow).WorkingArea, lastDpi, false);
                        else
                        {
                            Rectangle cursorScreen = Screen.FromPoint(Cursor.Position).WorkingArea;
                            strip.Follow(cursorScreen, cursorScreen, 96, false);
                        }
                        strip.Show();
                    }
                }
                else if (strip.Visible)
                    strip.Hide();
                return;
            }

            lastDesktopWindow = foreground;
            if (mode == StripMode.Minimized)
                return;
            restorePending = false;
            Rectangle workArea = Screen.FromHandle(foreground).WorkingArea;
            bool collapsed = mode == StripMode.Collapsed;
            long now = clock.ElapsedMilliseconds;
            if (!collapsed && target != foreground)
            {
                target = foreground;
                generation++;
                completedAt = now;
                nextSampleAt = now;
                showingEstimate = false;
                strip.Display(null, "正在识别当前会话…");
            }
            else if (!collapsed && now - completedAt >= (showingEstimate ? 1700 : 900))
            {
                strip.Display(null, "无法识别当前会话");
            }

            strip.Follow(targetBounds, workArea, dpi, collapsed);
            if (!strip.Visible)
                strip.Show();

            if (collapsed)
                return;

            if (now >= nextSampleAt && (sample == null || sample.IsCompleted))
            {
                nextSampleAt = now + 220;
                int ticket = generation;
                ConversationTextArea area = textArea != null && textArea.Window == foreground ? textArea : null;
                sample = Task.Run(delegate
                {
                    try
                    {
                        if (monitor == null)
                            monitor = new SessionMonitor();
                        monitor.Read(foreground, ticket, area,
                            (usage, status, estimate) => Report(ticket, usage, status, estimate));
                    }
                    catch (COMException)
                    {
                        Report(ticket, null, "无法识别当前会话");
                    }
                    catch (System.Windows.Automation.ElementNotAvailableException)
                    {
                        Report(ticket, null, "窗口正在切换，暂未读到文字");
                    }
                    catch (IOException)
                    {
                        Report(ticket, null, "会话数据暂时无法读取");
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Report(ticket, null, "没有读取会话数据的权限");
                    }
                    catch (ArgumentException)
                    {
                        Report(ticket, null, "会话数据路径无效");
                    }
                });
            }
        }

        private void Report(int ticket, Usage usage, string status, bool estimate = false)
        {
            try
            {
                strip.BeginInvoke((Action)delegate
                {
                    if (!disposed && ticket == generation && target == CodexWindow.Foreground())
                    {
                        completedAt = clock.ElapsedMilliseconds;
                        showingEstimate = estimate;
                        if (estimate)
                            nextSampleAt = completedAt + 750;
                        strip.Display(usage, status, estimate);
                    }
                });
            }
            catch (InvalidOperationException)
            {
                // The user can exit while a background read is still in progress.
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                timer.Dispose();
                tray.Visible = false;
                tray.Dispose();
                strip.Dispose();
                menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SessionMonitor
    {
        private readonly ActiveSession active = new ActiveSession();
        private readonly SessionIndex index = new SessionIndex(SessionIndex.DefaultHome());
        private RolloutReader reader;
        private Session previous;
        private int previousTicket;

        internal void Read(IntPtr window, int ticket, ConversationTextArea area, Action<Usage, string, bool> report)
        {
            Session current = active.Read(window, index);
            if (current == null)
            {
                previous = null;
                reader = null;
                if (CodexWindow.Foreground() != window)
                    return;
                if (area == null)
                {
                    long? visible;
                    if (ConversationTextArea.TryEstimateTranscript(window, out visible))
                        report(null, visible.HasValue ? "可见正文约 " + Usage.Format(visible) + " Token" :
                            "暂未读到可见聊天正文", true);
                    else
                        report(null, "无法识别当前会话\n可从菜单框选聊天正文", false);
                    return;
                }

                Rectangle bounds;
                int dpi;
                Rectangle? screenArea = CodexWindow.TryBounds(window, out bounds, out dpi)
                    ? area.Resolve(window, CodexWindow.ProcessId(window), bounds, dpi) : null;
                if (!screenArea.HasValue)
                {
                    report(null, "窗口尺寸或缩放已改变，请重新框选", true);
                    return;
                }
                long? count = ConversationTextArea.Estimate(window, screenArea.Value);
                report(null, count.HasValue ? "框选区域约 " + Usage.Format(count) + " Token" :
                    "框选区域未读到可见文字", true);
                return;
            }

            if (previous == null || previous.Id != current.Id || previousTicket != ticket ||
                !String.Equals(previous.Path, current.Path, StringComparison.OrdinalIgnoreCase))
            {
                report(null, "正在读取当前会话…", false);
                reader = new RolloutReader(current.Id);
                previous = current;
                previousTicket = ticket;
            }

            Usage usage;
            var elapsed = Stopwatch.StartNew();
            try
            {
                usage = reader.Read(current.Path);
            }
            catch (FileNotFoundException)
            {
                // The desktop can index a new session before creating its rollout.
                usage = null;
            }
            catch (IOException)
            {
                previous = null;
                reader = null;
                throw;
            }
            if (elapsed.ElapsedMilliseconds >= 220)
            {
                Session confirmed = active.Read(window, index);
                if (confirmed == null || confirmed.Id != current.Id ||
                    !String.Equals(confirmed.Path, current.Path, StringComparison.OrdinalIgnoreCase))
                {
                    previous = null;
                    reader = null;
                    report(null, "正在识别当前会话…", false);
                    return;
                }
            }
            report(usage, usage == null ? "等待首条用量记录" : null, false);
        }
    }

    internal sealed class UsageStrip : Form
    {
        private const uint NoSize = 0x01, NoZOrder = 0x04, NoActivate = 0x10;
        private static readonly Color Background = Color.FromArgb(26, 31, 40);
        private static readonly Color Foreground = Color.FromArgb(238, 241, 247);
        private static readonly Color Secondary = Color.FromArgb(179, 191, 210);
        private static readonly Color Accent = Color.FromArgb(128, 222, 200);
        private readonly Font headingFont = new Font("Microsoft YaHei UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font bodyFont = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font valueFont = new Font("Microsoft YaHei UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Button menuButton;
        private readonly Button toggleButton;
        internal event EventHandler ToggleRequested;
        internal bool IsDragging { get; private set; }
        private bool collapsed;
        private Point hostOrigin;
        private Point? positionOffset;
        private Point? pressPoint;
        private Point dragOrigin;
        private int displayDpi = 96;
        private Usage usage;
        private string status;
        private bool estimateMode;

        internal UsageStrip(ContextMenuStrip menu)
        {
            Text = "Codex 会话用量";
            AccessibleName = Text;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = Background;
            ContextMenuStrip = menu;
            menuButton = CreateHeaderButton("菜单", "打开浮窗菜单", menu);
            menuButton.Click += delegate
            {
                menu.Show(menuButton, new Point(menuButton.Width, menuButton.Height), ToolStripDropDownDirection.BelowLeft);
            };
            Controls.Add(menuButton);
            toggleButton = CreateHeaderButton("−", "收起用量浮窗", menu);
            toggleButton.Click += delegate
            {
                var handler = ToggleRequested;
                if (handler != null)
                    handler(this, EventArgs.Empty);
            };
            Controls.Add(toggleButton);
            MouseDown += BeginDrag;
            MouseMove += MoveDrag;
            MouseUp += EndDrag;
            toggleButton.MouseDown += BeginDrag;
            toggleButton.MouseMove += MoveDrag;
            toggleButton.MouseUp += EndDrag;
            toggleButton.MouseCaptureChanged += delegate
            {
                if (!IsDragging && !toggleButton.Capture)
                    pressPoint = null;
            };
        }

        private static Button CreateHeaderButton(string label, string accessibleName, ContextMenuStrip menu)
        {
            var button = new Button {
                Text = label, AccessibleName = accessibleName, TabStop = false,
                FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
                ForeColor = Foreground, BackColor = Color.FromArgb(39, 48, 64),
                ContextMenuStrip = menu
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(77, 95, 121);
            return button;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                const int noActivate = 0x08000000, toolWindow = 0x80;
                parameters.ExStyle |= noActivate | toolWindow;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            const int mouseActivate = 0x0021, noActivate = 3;
            if (message.Msg == mouseActivate)
            {
                message.Result = new IntPtr(noActivate);
                return;
            }
            base.WndProc(ref message);
        }

        private void BeginDrag(object sender, MouseEventArgs args)
        {
            var source = (Control)sender;
            if (args.Button != MouseButtons.Left ||
                (source == this ? collapsed || args.Y >= CodexWindow.Scale(34, displayDpi) : !collapsed))
                return;

            pressPoint = source.PointToScreen(args.Location);
            dragOrigin = Location;
        }

        private void MoveDrag(object sender, MouseEventArgs args)
        {
            var source = (Control)sender;
            if (source == this)
                Cursor = IsDragging || (!collapsed && args.Y < CodexWindow.Scale(34, displayDpi))
                    ? Cursors.SizeAll : Cursors.Default;

            if (!pressPoint.HasValue)
                return;

            Point pointer = source.PointToScreen(args.Location);
            int dx = pointer.X - pressPoint.Value.X;
            int dy = pointer.Y - pressPoint.Value.Y;
            if (!IsDragging)
            {
                Size threshold = SystemInformation.DragSize;
                if (Math.Abs(dx) <= threshold.Width / 2 && Math.Abs(dy) <= threshold.Height / 2)
                    return;
                IsDragging = true;
                Capture = true;
            }

            var desired = new Rectangle(dragOrigin.X + dx, dragOrigin.Y + dy, Width, Height);
            var visible = CodexWindow.KeepOnScreen(desired, Screen.FromPoint(pointer).WorkingArea);
            SetWindowPos(Handle, IntPtr.Zero, visible.X, visible.Y, 0, 0, NoSize | NoZOrder | NoActivate);
        }

        private void EndDrag(object sender, MouseEventArgs args)
        {
            if (args.Button == MouseButtons.Left)
                FinishDrag();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
                FinishDrag();
        }

        private void FinishDrag()
        {
            pressPoint = null;
            if (!IsDragging)
                return;

            positionOffset = new Point(
                (int)Math.Round((Left - hostOrigin.X) * 96d / displayDpi, MidpointRounding.AwayFromZero),
                (int)Math.Round((Top - hostOrigin.Y) * 96d / displayDpi, MidpointRounding.AwayFromZero));
            IsDragging = false;
            Capture = false;
            Cursor = Cursors.Default;
        }

        internal void Follow(Rectangle host, Rectangle workArea, int dpi, bool compact)
        {
            if (IsDragging)
                return;

            hostOrigin = host.Location;
            Rectangle bounds = CodexWindow.Place(host, workArea, dpi, compact);
            if (positionOffset.HasValue)
            {
                Point offset = positionOffset.Value;
                bounds.Location = new Point(host.X + CodexWindow.Scale(offset.X, dpi),
                    host.Y + CodexWindow.Scale(offset.Y, dpi));
                bounds = CodexWindow.KeepOnScreen(bounds, Screen.FromRectangle(bounds).WorkingArea);
            }
            Place(bounds, dpi, compact);
        }

        internal void Place(Rectangle bounds, int dpi, bool compact = false)
        {
            bool repaint = dpi != displayDpi;
            displayDpi = dpi;
            if (collapsed != compact)
            {
                collapsed = compact;
                menuButton.Visible = !compact;
                toggleButton.Text = compact ? "用量 +" : "−";
                toggleButton.AccessibleName = compact ? "展开用量浮窗" : "收起用量浮窗";
                repaint = true;
            }
            if (Bounds != bounds)
                SetWindowPos(Handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, NoActivate);
            if (compact)
                toggleButton.Bounds = ClientRectangle;
            else
            {
                int menuWidth = CodexWindow.Scale(46, dpi);
                int toggleWidth = CodexWindow.Scale(27, dpi);
                int menuLeft = ClientSize.Width - menuWidth - CodexWindow.Scale(8, dpi);
                int top = CodexWindow.Scale(5, dpi);
                int height = CodexWindow.Scale(25, dpi);
                menuButton.SetBounds(menuLeft, top, menuWidth, height);
                toggleButton.SetBounds(menuLeft - toggleWidth - CodexWindow.Scale(5, dpi), top, toggleWidth, height);
            }
            if (repaint)
                Invalidate();
        }

        internal void Display(Usage next, string state, bool estimate = false)
        {
            if (estimateMode == estimate && String.Equals(status, state, StringComparison.Ordinal) &&
                ((usage == null && next == null) ||
                 (usage != null && next != null && usage.Total == next.Total &&
                  usage.Last == next.Last && usage.Window == next.Window && usage.Compactions == next.Compactions)))
                return;

            usage = next;
            status = state;
            estimateMode = estimate;
            AccessibleName = estimate ? "可见文字估算" : Text;
            string description = usage == null ? state :
                "会话累计 " + Usage.Format(usage.Total) + " Token，最近一次请求 " +
                Usage.Format(usage.Last) + " Token，上下文剩余 " + usage.RemainingText +
                "，上下文压缩 " + Usage.Format(usage.Compactions) + " 次";
            if (AccessibleDescription != description)
                AccessibleDescription = description;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (collapsed)
                return;
            Graphics g = e.Graphics;
            float scale = displayDpi / 96f;
            float width = ClientSize.Width / scale;
            float height = ClientSize.Height / scale;
            g.ScaleTransform(scale, scale);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var line = new Pen(Color.FromArgb(64, 78, 99)))
            using (var light = new SolidBrush(Foreground))
            using (var secondary = new SolidBrush(Secondary))
            using (var accent = new SolidBrush(Accent))
            {
                g.DrawRectangle(line, 0.5f, 0.5f, width - 1f, height - 1f);
                g.DrawString(estimateMode ? "可见文字估算" : "Codex 会话用量", headingFont, light, 12, 9);
                g.DrawLine(line, 12, 34, width - 12, 34);
                if (usage == null)
                {
                    g.DrawString(status ?? "正在识别当前会话…", bodyFont, secondary, 12, 49);
                    return;
                }
                using (var right = new StringFormat { Alignment = StringAlignment.Far,
                    Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    g.DrawString("会话累计", bodyFont, secondary, 12, 42);
                    g.DrawString("最近一次请求", bodyFont, secondary, 12, 65);
                    g.DrawString("上下文剩余", bodyFont, secondary, 12, 88);
                    g.DrawString("上下文压缩", bodyFont, secondary, 12, 111);
                    g.DrawString(WithUnit(usage.Total), valueFont, light, new RectangleF(106, 42, width - 118, 20), right);
                    g.DrawString(WithUnit(usage.Last), valueFont, light, new RectangleF(106, 65, width - 118, 20), right);
                    g.DrawString(usage.RemainingText, valueFont, accent, new RectangleF(106, 88, width - 118, 20), right);
                    g.DrawString(Usage.Format(usage.Compactions) + " 次", valueFont, light,
                        new RectangleF(106, 111, width - 118, 20), right);
                }
            }
        }

        private static string WithUnit(long? value)
        {
            return value.HasValue ? Usage.Format(value) + " Token" : "—";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                headingFont.Dispose();
                bodyFont.Dispose();
                valueFont.Dispose();
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
