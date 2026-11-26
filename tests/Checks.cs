using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation.Provider;
using System.Windows.Forms;

namespace CodexUsageOverlay
{
    internal static class Checks
    {
        private static readonly Guid A = new Guid("00000000-0000-7000-8000-000000000001");
        private static readonly Guid B = new Guid("00000000-0000-7000-8000-000000000002");
        private static int assertions;

        [STAThread]
        private static int Main(string[] args)
        {
            string fixture = Path.Combine(Path.GetTempPath(), "codex-overlay-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fixture);
            try
            {
                CheckRollout(fixture);
                CheckLargeCompaction(fixture);
                CheckCompressedRollout(fixture);
                CheckIndexAndSelection(fixture);
                CheckVisibleEstimate();
                CheckTextArea();
                CheckLayout();
                CheckStripMenu();
                CheckDrag();
                CheckRestore();
                Console.WriteLine("PASS: {0} assertions, including native UIA A → B → A.", assertions);
                if (Array.IndexOf(args, "--live-data") >= 0)
                    CheckLiveData();
                if (Array.IndexOf(args, "--live-window") >= 0)
                    CheckLiveWindow();
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
            finally
            {
                foreach (string file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                    File.Delete(file);
                string sessions = Path.Combine(fixture, "sessions");
                if (Directory.Exists(sessions))
                    Directory.Delete(sessions);
                Directory.Delete(fixture);
            }
        }

        private static void CheckRollout(string fixture)
        {
            string path = Path.Combine(fixture, "rollout.jsonl");
            var reader = new RolloutReader(A);
            File.WriteAllText(path, Header(A), Encoding.UTF8);
            Assert(reader.Read(path) == null, "new session has no counters");
            File.AppendAllText(path, Count(10, 9, 100).TrimEnd('\n'));
            Assert(reader.Read(path) == null, "incomplete line is held");
            File.AppendAllText(path, "\n" + "{bad \"token_count\"}\n" +
                "{\"type\":\"response_item\",\"payload\":{\"type\":\"token_count\"}}\n");
            AssertUsage(reader.Read(path), 10, 9, 91);
            Assert(reader.Read(path).Compactions == 0, "new usage starts at zero compactions");
            File.AppendAllText(path, Count(5000000000L, 110, 100));
            AssertUsage(reader.Read(path), 5000000000L, 110, 0);
            File.AppendAllText(path, "{\"type\":\"compacted\",\"payload\":{}}\n");
            AssertUsage(reader.Read(path), 5000000000L, 110, null);
            Assert(reader.Read(path).Compactions == 1, "one completed compaction is counted once");
            File.AppendAllText(path, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"context_compacted\"}}\n");
            Assert(reader.Read(path).Compactions == 1, "a legacy notification cannot duplicate a canonical compaction");
            File.AppendAllText(path, Count(5000000120L, 22, 100));
            AssertUsage(reader.Read(path), 5000000120L, 22, 78);
            Assert(reader.Read(path).Compactions == 1, "new usage retains the compaction count");
            Assert(reader.Read(path).RemainingText == "78.0%  ·  78 Token", "remaining percentage and count");
            File.AppendAllText(path, Count(5000000121L, 23, null));
            AssertUsage(reader.Read(path), 5000000121L, 23, null);
            File.AppendAllText(path, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":null}}\n");
            AssertUsage(reader.Read(path), 5000000121L, 23, null);

            string replacement = Path.Combine(fixture, "next.jsonl");
            File.WriteAllText(replacement, Header(A) + Count(15, 15, 50));
            File.Replace(replacement, path, null);
            AssertUsage(reader.Read(path), 15, 15, 35);
            Assert(reader.Read(path).Compactions == 0, "replacing the rollout resets the count");
            File.WriteAllText(path, Header(A) + Count(30, 29, 300) + Count(32, 2, 300));
            AssertUsage(reader.Read(path), 32, 2, 298);
            File.AppendAllText(path, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"context_compacted\"}}\n");
            Assert(reader.Read(path).Compactions == 1, "legacy-only rollout reports its compaction");
            File.WriteAllText(path, Header(B) + Count(12, 11, 100));
            bool wrongId = false;
            try { reader.Read(path); }
            catch (IOException) { wrongId = true; }
            Assert(wrongId, "wrong session ID must fail");
        }

        private static void CheckIndexAndSelection(string fixture)
        {
            string sessions = Path.Combine(fixture, "sessions");
            Directory.CreateDirectory(sessions);
            string logA = Path.Combine(sessions, "a.jsonl");
            string logB = Path.Combine(sessions, "b.jsonl");
            Guid attached = new Guid("00000000-0000-7000-8000-000000000004");
            string attachedLog = Path.Combine(sessions, "attached.jsonl");
            File.WriteAllText(logA, Header(A) + Count(100, 20, 100));
            File.WriteAllText(logB, Header(B) + Count(250, 50, 100));
            File.WriteAllText(attachedLog, Header(attached) + Count(150, 30, 100));
            string indexFile = Path.Combine(fixture, "state_5.sqlite");
            ExecuteFixtureSql(indexFile, "CREATE TABLE threads (id TEXT PRIMARY KEY, title TEXT, name TEXT, " +
                "rollout_path TEXT, attached_thread_parent_id TEXT);" +
                "INSERT INTO threads VALUES ('" + A + "','中文标题',NULL,'" + Quote(logA) + "',NULL);" +
                "INSERT INTO threads VALUES ('" + B + "','初始标题','中文标题','" + Quote(logB) + "',NULL);" +
                "INSERT INTO threads VALUES ('" + attached + "','附属聊天','任务 B','" +
                Quote(attachedLog) + "','" + B + "');");
            var index = new SessionIndex(fixture);
            Assert(index.Find(new Guid[0], new[] { "中文标题" }) == null, "duplicate titles are ambiguous");
            Assert(index.Find(new[] { A }, new[] { "中文标题" }).Id == A, "direct ID wins");
            Assert(index.Find(new[] { A, B }, new string[0]) == null, "multiple selected IDs are ambiguous");
            ExecuteFixtureSql(indexFile, "UPDATE threads SET name='任务 B' WHERE id='" + B + "';");
            Assert(index.Find(new Guid[0], new[] { "任务 B" }).Id == B, "attached chat does not make its parent's title ambiguous");
            Session byAttachedId = index.Find(new[] { attached }, new[] { "任务 B" });
            Assert(byAttachedId.Id == attached && new RolloutReader(attached).Read(byAttachedId.Path).Total == 150,
                "direct ID still resolves the attached chat's own token usage");
            Assert(index.Find(new Guid[0], new[] { "初始标题" }) == null, "display name takes precedence over the stored title");
            Guid id;
            Assert(ActiveSession.TrySessionId("app://codex/local/" + A + "?example=1", false, out id)
                && id == A, "native route ID");
            Assert(!ActiveSession.TrySessionId("https://example.invalid/c/" + A, false, out id), "non-local route");
            Assert(!ActiveSession.IsCurrentPage("name=current=page;current=pager"), "exact ARIA value");
            Assert(ActiveSession.IsCurrentPage("expanded=true;current=page"), "compound ARIA properties");
            ExecuteFixtureSql(indexFile, "UPDATE threads SET rollout_path='" +
                Quote(Path.Combine(fixture, "rollout.jsonl")) + "' WHERE id='" + B + "';");
            Assert(index.Find(new[] { B }, new string[0]) == null, "rollout path must be in a session directory");
            ExecuteFixtureSql(indexFile, "UPDATE threads SET rollout_path='" + Quote(logB) + "' WHERE id='" + B + "';");
            ExecuteFixtureSql(indexFile, "INSERT INTO threads VALUES ('00000000-0000-7000-8000-000000000003','中文标题','', '" + Quote(logA) + "',NULL);");

            using (var form = new FixtureWindow())
            {
                form.Show();
                try
                {
                    var active = Task.Run(() => new ActiveSession());
                    WaitFor(active);
                    IntPtr hwnd = form.Handle;
                    foreach (int selection in new[] { 0, 1, 0, -1 })
                    {
                        form.Selected = selection;
                        var watch = Stopwatch.StartNew();
                        Task<Session> resolve = Task.Run(() => active.Result.Read(hwnd, index));
                        WaitFor(resolve);
                        Assert(watch.ElapsedMilliseconds < 1000, "selected idle task resolves in under one second");
                        if (selection < 0)
                        {
                            Assert(resolve.Result == null, "no visible selection clears result");
                            continue;
                        }
                        Guid expected = selection == 0 ? A : B;
                        Assert(resolve.Result != null && resolve.Result.Id == expected, "native UIA selects the right idle task");
                        Usage usage = new RolloutReader(expected).Read(resolve.Result.Path);
                        Assert(usage.Total == (selection == 0 ? 100 : 250), "selected task counters do not leak across switches");
                    }
                }
                finally { form.Hide(); }
            }
        }

        private static void CheckLargeCompaction(string fixture)
        {
            string path = Path.Combine(fixture, "large-compaction.jsonl");
            var reader = new RolloutReader(A);
            File.WriteAllText(path, Header(A) + Count(10, 9, 100));
            string record = "{\"timestamp\":\"2026-02-01T00:00:00Z\",\"ordinal\":77,\"type\":\"compacted\"," +
                "\"payload\":{\"replacement_history\":\"" + new string('a', 8 * 1024 * 1024) + "\"}}";
            File.AppendAllText(path, record);
            Assert(reader.Read(path).Compactions == 0, "large compaction is held until the line is complete");
            File.AppendAllText(path, "\n" + Count(20, 4, 100));
            Assert(reader.Read(path).Compactions == 1, "large compaction is counted after its newline");
            AssertUsage(reader.Read(path), 20, 4, 96);
        }

        private static void CheckVisibleEstimate()
        {
            Assert(VisibleTokenEstimate.ToTokens(VisibleTokenEstimate.CountUnits("   ")) == 0,
                "empty text estimates zero");
            Assert(VisibleTokenEstimate.ToTokens(VisibleTokenEstimate.CountUnits("abcd 你好")) == 3,
                "mixed Chinese and Latin text produces an approximate count");
            Assert(VisibleTokenEstimate.ToTokens(VisibleTokenEstimate.CountUnits("😀")) == 2,
                "a surrogate pair is one code point");
        }

        private static void CheckTextArea()
        {
            var hwnd = new IntPtr(1);
            var selection = new ConversationTextArea(hwnd, 42, new Size(900, 700), 96, new Rectangle(200, 60, 500, 400));
            var moved = new Rectangle(-800, 20, 900, 700);
            Assert(selection.Resolve(hwnd, 42, moved, 96) == new Rectangle(-600, 80, 500, 400),
                "the selected region follows a window move");
            Assert(selection.Resolve(hwnd, 42, new Rectangle(-800, 20, 850, 700), 96) == null,
                "resizing invalidates the selected region");
            Assert(selection.Resolve(hwnd, 42, moved, 144) == null, "changing DPI invalidates the selected region");
            Assert(selection.Resolve(hwnd, 43, moved, 96) == null, "selecting a different process invalidates the region");
            Assert(selection.Resolve(new IntPtr(2), 42, moved, 96) == null, "a different window cannot use the selection");

            var area = new System.Windows.Rect(100, 20, 500, 300);
            var editors = new[] { new System.Windows.Rect(100, 250, 500, 55) };
            Assert(ConversationTextArea.IncludesText(area, new System.Windows.Rect(130, 45, 100, 40), editors),
                "read only text fully inside the chosen region");
            Assert(!ConversationTextArea.IncludesText(area, new System.Windows.Rect(0, 45, 120, 40), editors),
                "exclude text crossing the sidebar boundary");
            Assert(!ConversationTextArea.IncludesText(area, new System.Windows.Rect(130, 270, 100, 20), editors),
                "exclude text overlapping an editor");
        }

        private static void CheckCompressedRollout(string fixture)
        {
            string plain = Path.Combine(fixture, "压缩会话.jsonl");
            string compressed = plain + ".zst";
            var reader = new RolloutReader(A);
            WriteZstdFixture(compressed, Header(A) + Count(900, 90, 200));
            Usage first = reader.Read(plain);
            AssertUsage(first, 900, 90, 110);
            Assert(Object.ReferenceEquals(first, reader.Read(compressed)),
                "unchanged compressed snapshots reuse the decoded usage");

            File.WriteAllText(plain, Header(A) + Count(901, 91, 200));
            AssertUsage(reader.Read(compressed), 901, 91, 109);
            File.Delete(plain);
            AssertUsage(reader.Read(plain), 900, 90, 110);

            string replacement = Path.Combine(fixture, "replacement.zst");
            WriteZstdFixture(replacement, Header(A) + "{\"type\":\"compacted\",\"payload\":{}}\n" + Count(1000, 20, 200));
            File.Replace(replacement, compressed, null);
            AssertUsage(reader.Read(plain), 1000, 20, 180);
            Assert(reader.Read(plain).Compactions == 1, "compressed history includes the completed compaction");

            File.WriteAllText(compressed, Header(A) + Count(30, 29, 200));
            bool invalidFormat = false;
            try { reader.Read(plain); }
            catch (IOException) { invalidFormat = true; }
            Assert(invalidFormat, "a plain file with a compressed extension is rejected");
        }

        private static void WriteZstdFixture(string path, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            // A one-segment Zstandard frame with one raw block keeps the fixture dependency-free.
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0xFD2FB528u);
                writer.Write((byte)0xA0);
                writer.Write((uint)data.Length);
                int header = (data.Length << 3) | 1;
                writer.Write((byte)header);
                writer.Write((byte)(header >> 8));
                writer.Write((byte)(header >> 16));
                writer.Write(data);
            }
        }

        private static void CheckLayout()
        {
            var space = new Rectangle(-1920, 0, 1920, 1040);
            var target = new Rectangle(-1400, 200, 720, 700);
            Rectangle normal = CodexWindow.Place(target, space, 96);
            Assert(normal.Left == target.Right + 8 && normal.Width == 306, "right-hand docking at 96 DPI");
            Rectangle left = CodexWindow.Place(new Rectangle(-600, 30, 600, 900), space, 144);
            Assert(left.Left == -600 - 12 - 459 && left.Width == 459, "left-hand docking at 150%");
            Rectangle max = CodexWindow.Place(space, space, 192);
            Assert(space.Contains(max) && max.Right == space.Right - 16, "maximized window at 200%");
            Rectangle compactRight = CodexWindow.Place(target, space, 96, true);
            Assert(compactRight.Left == normal.Left && compactRight.Top == normal.Top && compactRight.Size == new Size(72, 32),
                "the compact button follows the same right-side anchor");
            Rectangle compactLeft = CodexWindow.Place(new Rectangle(-600, 30, 600, 900), space, 144, true);
            Assert(compactLeft.Right == left.Right && compactLeft.Top == left.Top, "left docking retains the edge on expansion");
            Rectangle compactMax = CodexWindow.Place(space, space, 192, true);
            Assert(space.Contains(compactMax) && compactMax.Right == max.Right && compactMax.Size == new Size(144, 64),
                "maximized docking stays inside the work area at 200%");
            using (var menu = new ContextMenuStrip())
            using (var strip = new UsageStrip(menu))
            {
                strip.Place(normal, 96);
                strip.Display(new Usage(100, 20, 100, 2), null);
                strip.Show();
                Application.DoEvents();
                Assert(strip.Visible && strip.Bounds == normal, "real strip appears at the calculated bounds");
                Assert(strip.AccessibleDescription.Contains("上下文压缩 2 次"), "Codex strip exposes the compaction count");
                strip.Display(null, "框选区域约 18 Token", true);
                Assert(strip.AccessibleName == "可见文字估算" &&
                    strip.AccessibleDescription == "框选区域约 18 Token", "the estimate is labeled apart from Codex counters");
                strip.Place(max, 192);
                Assert(strip.Bounds == max, "real strip moves and resizes");
                strip.Hide();
                Assert(!strip.Visible, "real strip hides");
            }
        }

        private static void CheckStripMenu()
        {
            using (var menu = new ContextMenuStrip())
            using (var strip = new UsageStrip(menu))
            {
                bool picked = false;
                var select = menu.Items.Add("框选普通 ChatGPT 正文区域");
                select.Click += delegate { picked = true; };
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                strip.Place(new Rectangle(work.Left + 20, work.Top + 20, 306, 145), 96);
                strip.Show();
                Application.DoEvents();

                int style = GetWindowLong(strip.Handle, -20);
                Assert((style & 0x20) == 0 && (style & 0x08000000) != 0,
                    "the strip accepts mouse clicks without activating");
                var button = (Button)strip.Controls[0];
                Assert(button.Visible && strip.ClientRectangle.Contains(button.Bounds), "menu button is visible in the strip");
                button.PerformClick();
                Application.DoEvents();
                Assert(menu.Visible, "the strip button opens the shared menu");
                menu.Close();
                Application.DoEvents();

                const int contextMenuMessage = 0x007B;
                Point screen = strip.PointToScreen(new Point(20, 50));
                int coordinates = (screen.X & 0xffff) | ((screen.Y & 0xffff) << 16);
                SendMessage(strip.Handle, contextMenuMessage, strip.Handle, new IntPtr(coordinates));
                Application.DoEvents();
                Assert(menu.Visible && menu.Items[0] == select, "native right-click opens the same menu");
                select.PerformClick();
                Assert(picked, "the menu invokes the existing area-selection action");
                menu.Close();

                var toggle = (Button)strip.Controls[1];
                Assert(toggle.Visible && strip.ClientRectangle.Contains(toggle.Bounds) &&
                    !toggle.Bounds.IntersectsWith(button.Bounds), "collapse and menu have separate hit targets");
                var panel = new Rectangle(work.Left + 20, work.Top + 20, 612, 290);
                var compact = new Rectangle(panel.Location, new Size(144, 64));
                strip.Place(panel, 192);
                Assert(strip.ClientRectangle.Contains(toggle.Bounds) && !toggle.Bounds.IntersectsWith(button.Bounds),
                    "the collapse control remains separate at 200 percent DPI");
                bool collapsed = false;
                strip.ToggleRequested += delegate
                {
                    collapsed = !collapsed;
                    strip.Place(collapsed ? compact : panel, 192, collapsed);
                };
                toggle.PerformClick();
                Assert(strip.Visible && strip.Bounds == compact && !button.Visible && toggle.Bounds == strip.ClientRectangle &&
                    toggle.Text == "用量 +", "collapse leaves one clickable button in the same window");
                toggle.PerformClick();
                Assert(strip.Visible && strip.Bounds == panel && button.Visible && toggle.Text == "−",
                    "clicking the compact button reopens the full panel");
            }
        }

        private static void CheckDrag()
        {
            using (var menu = new ContextMenuStrip())
            using (var strip = new UsageStrip(menu))
            {
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                var host = new Rectangle(work.Left + 100, work.Top + 70, 250, 340);
                strip.Follow(host, work, 96, false);
                strip.Show();
                Application.DoEvents();

                var start = new Point(40, 15);
                var delta = new Size(-20, 75);
                Point original = strip.Location;
                MouseMessage(strip, 0x0201, 1, start);
                MouseMessage(strip, 0x0200, 1, start + delta);
                Assert(strip.IsDragging && strip.Location == original + delta, "dragging the title moves the visible panel");
                strip.Follow(host, work, 96, false);
                Assert(strip.Location == original + delta, "following the host does not override an active drag");
                MouseMessage(strip, 0x0202, 0, start);
                Assert(!strip.IsDragging, "releasing the title commits the position");

                var hostMove = new Size(27, 30);
                host.Offset(hostMove.Width, hostMove.Height);
                strip.Follow(host, work, 96, true);
                Assert(strip.Location == original + delta + hostMove, "the saved offset follows the host when collapsed");

                var toggle = (Button)strip.Controls[1];
                int clicks = 0;
                strip.ToggleRequested += delegate { clicks++; };
                original = strip.Location;
                start = new Point(10, 10);
                delta = new Size(-65, 28);
                MouseMessage(toggle, 0x0201, 1, start);
                MouseMessage(toggle, 0x0200, 1, start + new Size(1, 0));
                Assert(!strip.IsDragging && strip.Location == original, "small pointer movements remain ordinary clicks");
                MouseMessage(toggle, 0x0200, 1, start + delta);
                Assert(strip.IsDragging && strip.Capture && strip.Location == original + delta,
                    "a drag on the compact button moves the strip and takes pointer capture");
                MouseMessage(strip, 0x0202, 0, start);
                Assert(clicks == 0 && !strip.IsDragging, "dragging the compact button does not expand it");
                toggle.PerformClick();
                Assert(clicks == 1, "the compact button still expands on click");

                var bounds = CodexWindow.Place(host, work, 144);
                int dx = strip.Left - host.Left;
                int dy = strip.Top - host.Top;
                bounds.Location = new Point(host.Left + CodexWindow.Scale(dx, 144), host.Top + CodexWindow.Scale(dy, 144));
                strip.Follow(host, work, 144, false);
                Assert(strip.Bounds == CodexWindow.KeepOnScreen(bounds, work), "expansion at a different DPI preserves the offset and stays visible");
            }
        }

        private static void MouseMessage(Control control, int message, int buttons, Point location)
        {
            int coordinates = (location.X & 0xffff) | ((location.Y & 0xffff) << 16);
            SendMessage(control.Handle, message, new IntPtr(buttons), new IntPtr(coordinates));
        }

        private static void CheckRestore()
        {
            using (var reopen = new EventWaitHandle(false, EventResetMode.AutoReset))
            using (var context = new OverlayContext(reopen))
            {
                reopen.Set();
                UsageStrip strip = null;
                PumpUntil(delegate
                {
                    foreach (Form form in Application.OpenForms)
                        if (form is UsageStrip && form.Visible)
                            strip = (UsageStrip)form;
                    return strip != null;
                });
                Assert(strip != null, "relaunch displays the strip even without a foreground chat");

                var menu = strip.ContextMenuStrip;
                ToolStripItem minimize = null;
                foreach (ToolStripItem item in menu.Items)
                    if (item.Text == "最小化到托盘")
                        minimize = item;
                Assert(minimize != null, "minimize to tray is still available from the menu");
                minimize.PerformClick();
                Assert(!strip.Visible, "the real overlay context minimizes the strip");
                PumpUntil(() => strip.Visible, 350);
                Assert(!strip.Visible, "the timer does not reopen a minimized strip");
                Assert(minimize.Text == "恢复浮窗", "the tray action offers to restore the same strip");
                minimize.PerformClick();
                PumpUntil(() => strip.Visible);
                Assert(strip.Visible, "the shared tray menu restores the minimized strip");

                minimize.PerformClick();
                reopen.Set();
                PumpUntil(() => strip.Visible);
                Assert(strip.Visible, "the relaunch signal also restores a minimized strip");
            }
        }

        private static void PumpUntil(Func<bool> done, int timeout = 2500)
        {
            var elapsed = Stopwatch.StartNew();
            while (!done() && elapsed.ElapsedMilliseconds < timeout)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowLong(IntPtr window, int index);

        private static void CheckLiveData()
        {
            string home = SessionIndex.DefaultHome();
            var options = SearchOption.AllDirectories;
            var paths = new List<string>(Directory.GetFiles(Path.Combine(home, "sessions"), "*.jsonl", options));
            paths.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
            var index = new SessionIndex(home);
            var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
            int count = 0;
            foreach (string path in paths)
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var input = new StreamReader(file))
                {
                    var header = json.DeserializeObject(input.ReadLine()) as Dictionary<string, object>;
                    object kind, payload;
                    if (header == null || !header.TryGetValue("type", out kind) || !Object.Equals(kind, "session_meta") ||
                        !header.TryGetValue("payload", out payload))
                        continue;
                    var meta = (Dictionary<string, object>)payload;
                    object rawId;
                    Guid id;
                    if (!meta.TryGetValue("id", out rawId) || !Guid.TryParse(rawId as string, out id))
                        continue;
                    Session session = index.Find(new[] { id }, new string[0]);
                    if (session == null || !String.Equals(session.Path, path, StringComparison.OrdinalIgnoreCase))
                        continue;
                    Usage actual = new RolloutReader(id).Read(path);
                    if (actual == null)
                        continue;
                    Usage expected = ReadExpected(input, json);
                    if (expected == null || actual.Total != expected.Total || actual.Last != expected.Last ||
                        actual.Window != expected.Window)
                        continue; // A live rollout may append a newer sample between the two reads.
                    AssertUsage(actual, expected.Total, expected.Last, expected.Remaining);
                    if (++count == 3)
                        break;
                }
            }
            Assert(count == 3, "three live rollout snapshots match independent reads");
            Console.WriteLine("PASS: 3 live Codex rollouts matched their stored counters and context arithmetic.");
        }

        private static Usage ReadExpected(StreamReader input, JavaScriptSerializer json)
        {
            Usage latest = null;
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0 &&
                    line.IndexOf("\"compacted\"", StringComparison.Ordinal) < 0)
                    continue;
                var item = json.DeserializeObject(line) as Dictionary<string, object>;
                object rawPayload, rawInfo;
                if (Object.Equals(item["type"], "compacted") && latest != null)
                    latest = new Usage(latest.Total, latest.Last, null);
                if (!Object.Equals(item["type"], "event_msg") || !item.TryGetValue("payload", out rawPayload))
                    continue;
                var payload = (Dictionary<string, object>)rawPayload;
                if (!Object.Equals(payload["type"], "token_count") || !payload.TryGetValue("info", out rawInfo) || rawInfo == null)
                    continue;
                var info = (Dictionary<string, object>)rawInfo;
                var total = (Dictionary<string, object>)info["total_token_usage"];
                var last = (Dictionary<string, object>)info["last_token_usage"];
                long? window = info["model_context_window"] == null ? (long?)null : Convert.ToInt64(info["model_context_window"]);
                latest = new Usage(Convert.ToInt64(total["total_tokens"]), Convert.ToInt64(last["total_tokens"]), window);
            }
            return latest;
        }

        private static void CheckLiveWindow()
        {
            Console.WriteLine("Foreground the Codex main window, then switch A → B (idle) → A within 25 seconds.");
            var active = new ActiveSession();
            var index = new SessionIndex(SessionIndex.DefaultHome());
            var observed = new List<Guid>();
            var elapsed = Stopwatch.StartNew();
            bool sawCodex = false;
            while (elapsed.Elapsed.TotalSeconds < 25)
            {
                IntPtr foreground = CodexWindow.Foreground();
                if (CodexWindow.IsCodex(foreground))
                {
                    sawCodex = true;
                    Session session = active.Read(foreground, index);
                    if (session != null && (observed.Count == 0 || observed[observed.Count - 1] != session.Id))
                    {
                        observed.Add(session.Id);
                        Console.WriteLine("Selected session changed ({0}).", observed.Count);
                        if (observed.Count >= 3 && observed[observed.Count - 3] == session.Id)
                        {
                            Console.WriteLine("PASS: actual Codex window followed A → B → A.");
                            return;
                        }
                    }
                }
                Thread.Sleep(200);
            }
            if (!sawCodex)
                throw new Exception("No foreground Codex window was visible from this Windows desktop.");
            throw new Exception("The interactive Codex A → B → A check was not observed.");
        }

        private static void WaitFor(Task task)
        {
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted && watch.ElapsedMilliseconds < 4000)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Assert(task.IsCompleted, "automation call completed");
            task.GetAwaiter().GetResult();
        }

        private static string Quote(string value) { return value.Replace("'", "''"); }
        private static string Header(Guid id) { return "{\"type\":\"session_meta\",\"payload\":{\"id\":\"" + id + "\"}}\n"; }

        private static string Count(long total, long last, long? window)
        {
            return "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{" +
                "\"total_token_usage\":{\"total_tokens\":" + total +
                "},\"last_token_usage\":{\"total_tokens\":" + last +
                "},\"model_context_window\":" + (window.HasValue ? window.ToString() : "null") + "}}}\n";
        }

        private static void AssertUsage(Usage usage, long? total, long? last, long? remaining)
        {
            Assert(usage != null && usage.Total == total && usage.Last == last && usage.Remaining == remaining,
                "usage fields equal the expected values");
        }

        private static void Assert(bool condition, string description)
        {
            if (!condition)
                throw new Exception(description);
            assertions++;
        }

        private static void ExecuteFixtureSql(string path, string sql)
        {
            IntPtr db;
            int code = sqlite3_open16(path, out db);
            try
            {
                Assert(code == 0, "fixture database opens");
                Assert(sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0,
                    "fixture database setup succeeds");
            }
            finally { sqlite3_close(db); }
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int sqlite3_open16(string path, out IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr argument, IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        private sealed class FixtureWindow : Form
        {
            private readonly FixtureProvider provider;
            internal volatile int Selected = -1;

            internal FixtureWindow()
            {
                Text = "Codex Usage Overlay test fixture";
                provider = new FixtureProvider(this);
            }

            protected override void WndProc(ref Message message)
            {
                if (message.Msg == 0x003D && message.LParam.ToInt64() == AutomationInteropProvider.RootObjectId)
                {
                    message.Result = AutomationInteropProvider.ReturnRawElementProvider(
                        message.HWnd, message.WParam, message.LParam, provider);
                    return;
                }
                base.WndProc(ref message);
            }
        }

        private sealed class FixtureProvider : IRawElementProviderFragmentRoot
        {
            private readonly FixtureWindow form;
            private readonly FixtureProvider root;
            private readonly FixtureProvider[] rows;
            private readonly int row;

            internal FixtureProvider(FixtureWindow form)
            {
                this.form = form;
                root = this;
                row = -1;
                rows = new[] { new FixtureProvider(this, 0), new FixtureProvider(this, 1) };
            }

            private FixtureProvider(FixtureProvider root, int row)
            {
                form = root.form;
                this.root = root;
                this.row = row;
            }

            public ProviderOptions ProviderOptions { get { return ProviderOptions.ServerSideProvider; } }
            public IRawElementProviderSimple HostRawElementProvider
            {
                get { return row < 0 ? AutomationInteropProvider.HostProviderFromHandle(form.Handle) : null; }
            }
            public IRawElementProviderFragmentRoot FragmentRoot { get { return root; } }
            public System.Windows.Rect BoundingRectangle { get { return new System.Windows.Rect(24, 24, 160, 48); } }

            public object GetPatternProvider(int patternId) { return null; }
            public object GetPropertyValue(int propertyId)
            {
                switch (propertyId)
                {
                    case 30003: return row < 0 ? 50033 : row == 0 ? 50005 : 50026;
                    case 30005: return row == 0 ? "中文标题" : row == 1 ? "任务 B" : "";
                    case 30011: return row == 0 ? A.ToString("D") : "";
                    case 30016:
                    case 30017: return true;
                    case 30022: return false;
                    case 30093: return row == 0 ? "app://codex/local/" + A : null;
                    case 30102: return row >= 0 && form.Selected == row ? "expanded=true;current=page" : "";
                    default: return null;
                }
            }

            public int[] GetRuntimeId() { return row < 0 ? null : new[] { AutomationInteropProvider.AppendRuntimeId, row + 1 }; }
            public IRawElementProviderSimple[] GetEmbeddedFragmentRoots() { return null; }
            public void SetFocus() { }
            public IRawElementProviderFragment ElementProviderFromPoint(double x, double y) { return root; }
            public IRawElementProviderFragment GetFocus() { return null; }

            public IRawElementProviderFragment Navigate(NavigateDirection direction)
            {
                if (row < 0)
                {
                    if (direction == NavigateDirection.FirstChild) return rows[0];
                    if (direction == NavigateDirection.LastChild) return rows[1];
                }
                else
                {
                    if (direction == NavigateDirection.Parent) return root;
                    if (direction == NavigateDirection.NextSibling && row == 0) return root.rows[1];
                    if (direction == NavigateDirection.PreviousSibling && row == 1) return root.rows[0];
                }
                return null;
            }
        }
    }
}
