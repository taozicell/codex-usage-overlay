using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CodexUsageOverlay
{
    internal sealed class SessionIndex
    {
        private readonly string home;

        internal SessionIndex(string home)
        {
            this.home = Path.GetFullPath(home);
        }

        internal static string DefaultHome()
        {
            string configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!String.IsNullOrWhiteSpace(configured))
                return configured;

            string profile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (String.IsNullOrWhiteSpace(profile))
                profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrWhiteSpace(profile))
                throw new IOException("找不到 Windows 用户目录。");
            return Path.Combine(profile, ".codex");
        }

        internal Session Find(IList<Guid> ids, IList<string> titles)
        {
            if (ids.Count == 0 && titles.Count == 0)
                return null;

            // Opening with SQLITE_OPEN_READONLY avoids creating or changing the Codex database.
            using (var db = new SQLiteReader(Path.Combine(home, "state_5.sqlite")))
            {
                var matches = new Dictionary<Guid, Session>();
                foreach (Guid id in ids)
                    db.Read("SELECT id, rollout_path FROM threads WHERE id = ?1 COLLATE NOCASE",
                        id.ToString("D"), matches);

                if (ids.Count == 0)
                {
                    // The main sidebar's title identifies a top-level chat. Attached chats
                    // can inherit that name and require an explicit conversation ID.
                    foreach (string title in titles)
                        db.Read("SELECT id, rollout_path FROM threads " +
                            "WHERE attached_thread_parent_id IS NULL " +
                            "AND COALESCE(NULLIF(name, ''), title) = ?1 COLLATE BINARY",
                            title, matches);
                }

                if (matches.Count != 1 || ids.Count > 1)
                    return null;

                foreach (Session entry in matches.Values)
                {
                    entry.Path = NormalizeRolloutPath(entry.Path);
                    return entry.Path == null ? null : entry;
                }
                return null;
            }
        }

        private string NormalizeRolloutPath(string path)
        {
            if (String.IsNullOrEmpty(path))
                return null;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path.Substring(4);
            if (path.Length < 3 || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
                return null;

            string fullPath = Path.GetFullPath(path);
            if (!fullPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                !fullPath.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                return null;

            if (Inside(fullPath, Path.Combine(home, "sessions")) ||
                Inside(fullPath, Path.Combine(home, "archived_sessions")))
                return fullPath;
            return null;
        }

        private static bool Inside(string path, string directory)
        {
            return path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class Session
    {
        internal Guid Id;
        internal string Path;
    }

    internal sealed class SQLiteReader : IDisposable
    {
        private const int Row = 100;
        private const int Done = 101;
        private IntPtr database;

        internal SQLiteReader(string path)
        {
            int result = sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"),
                out database, 1, IntPtr.Zero);
            if (result != 0)
            {
                Dispose();
                throw new IOException("无法打开 Codex 会话索引。SQLite " + result);
            }
        }

        internal void Read(string sql, string key, Dictionary<Guid, Session> matches)
        {
            IntPtr statement;
            Check(sqlite3_prepare_v2(database, Encoding.UTF8.GetBytes(sql + "\0"), -1,
                out statement, IntPtr.Zero));
            try
            {
                Check(sqlite3_bind_text16(statement, 1, key, -1, new IntPtr(-1)));
                int result;
                while ((result = sqlite3_step(statement)) == Row)
                {
                    Guid id;
                    if (Guid.TryParse(Marshal.PtrToStringUni(sqlite3_column_text16(statement, 0)), out id))
                        matches[id] = new Session {
                            Id = id, Path = Marshal.PtrToStringUni(sqlite3_column_text16(statement, 1))
                        };
                }
                if (result != Done)
                    Check(result);
            }
            finally
            {
                sqlite3_finalize(statement);
            }
        }

        public void Dispose()
        {
            if (database != IntPtr.Zero)
            {
                sqlite3_close(database);
                database = IntPtr.Zero;
            }
        }

        private static void Check(int code)
        {
            if (code != 0)
                throw new IOException("无法读取 Codex 会话索引。SQLite " + code);
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int sqlite3_bind_text16(IntPtr statement, int index, string value, int bytes, IntPtr destructor);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text16(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);
    }

    internal sealed class Usage
    {
        internal readonly long? Total;
        internal readonly long? Last;
        internal readonly long? Window;
        internal readonly long Compactions;

        internal Usage(long? total, long? last, long? window, long compactions = 0)
        {
            Total = total;
            Last = last;
            Window = window;
            Compactions = compactions;
        }

        internal long? Remaining
        {
            get { return Last.HasValue && Window > 0 ? Math.Max(0, Window.Value - Last.Value) : (long?)null; }
        }

        internal string RemainingText
        {
            get
            {
                long? remaining = Remaining;
                return remaining.HasValue
                    ? (100.0 * remaining.Value / Window.Value).ToString("0.0", CultureInfo.InvariantCulture)
                        + "%  ·  " + Format(remaining) + " Token"
                    : "暂缺窗口数据";
            }
        }

        internal static string Format(long? value)
        {
            return value.HasValue ? value.Value.ToString("N0", CultureInfo.InvariantCulture) : "—";
        }
    }

    internal sealed class RolloutReader
    {
        private const int MaxEventBytes = 8 * 1024 * 1024;
        private static readonly Regex CompactedEnvelope = new Regex(
            @"^\uFEFF?\s*\{\s*(?:""timestamp""\s*:\s*""[^""]*""\s*,\s*)?(?:""ordinal""\s*:\s*\d+\s*,\s*)?" +
            @"""type""\s*:\s*""compacted""\s*,\s*""payload""\s*:\s*\{",
            RegexOptions.CultureInvariant);
        private readonly Guid id;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = MaxEventBytes };
        private readonly byte[] buffer = new byte[64 * 1024];
        private readonly MemoryStream line = new MemoryStream();
        private readonly byte[] tail = new byte[64];
        private readonly byte[] previousTail = new byte[64];
        private int tailLength;
        private long offset;
        private string path;
        private FileIdentity identity;
        private bool compressedSnapshotRead;
        private bool hasHeader;
        private bool discardLine;
        private bool largeCompaction;
        private Usage latest;
        private long compactedRecords;
        private long legacyCompactions;

        internal RolloutReader(Guid id)
        {
            this.id = id;
        }

        internal Usage Read(string nextPath)
        {
            // Codex can compress an idle rollout without changing the indexed path.
            string plain = nextPath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                ? nextPath.Substring(0, nextPath.Length - 4) : nextPath;
            try
            {
                return ReadPlain(plain);
            }
            catch (FileNotFoundException)
            {
                return ReadCompressed(nextPath == plain ? plain + ".zst" : nextPath);
            }
        }

        private Usage ReadPlain(string nextPath)
        {
            using (var file = new FileStream(nextPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, buffer.Length))
            {
                FileIdentity nextIdentity = FileIdentity.Read(file.SafeFileHandle);
                if (!String.Equals(path, nextPath, StringComparison.OrdinalIgnoreCase) ||
                    !identity.Equals(nextIdentity) || file.Length < offset || TailChanged(file))
                {
                    Reset(nextPath, nextIdentity);
                }

                file.Position = offset;
                long end = file.Length;
                while (offset < end)
                {
                    int count = file.Read(buffer, 0, (int)Math.Min(buffer.Length, end - offset));
                    if (count == 0)
                        break;
                    ReadBytes(count);
                    offset += count;
                }

                tailLength = (int)Math.Min(offset, tail.Length);
                file.Position = offset - tailLength;
                if (file.Read(tail, 0, tailLength) != tailLength)
                    throw new IOException("Codex 会话日志正在替换。");
                return latest;
            }
        }

        private Usage ReadCompressed(string nextPath)
        {
            using (var file = new FileStream(nextPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                FileIdentity nextIdentity = FileIdentity.Read(file.SafeFileHandle);
                if (compressedSnapshotRead && String.Equals(path, nextPath, StringComparison.OrdinalIgnoreCase) &&
                    identity.SameSnapshot(nextIdentity))
                    return latest;

                Reset(nextPath, nextIdentity);
                ZstdRollout.Read(nextPath, buffer, ReadBytes);
                compressedSnapshotRead = true;
                return latest;
            }
        }

        private void Reset(string newPath, FileIdentity newIdentity)
        {
            path = newPath;
            identity = newIdentity;
            offset = 0;
            tailLength = 0;
            line.SetLength(0);
            hasHeader = false;
            discardLine = false;
            largeCompaction = false;
            compressedSnapshotRead = false;
            latest = null;
            compactedRecords = 0;
            legacyCompactions = 0;
        }

        private bool TailChanged(FileStream file)
        {
            if (tailLength == 0)
                return false;
            file.Position = offset - tailLength;
            if (file.Read(previousTail, 0, tailLength) != tailLength)
                return true;
            for (int i = 0; i < tailLength; i++)
                if (previousTail[i] != tail[i])
                    return true;
            return false;
        }

        private void ReadBytes(int count)
        {
            int start = 0;
            while (start < count)
            {
                int newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int length = (newline < 0 ? count : newline) - start;
                if (!discardLine)
                {
                    if (line.Length + length <= MaxEventBytes)
                        line.Write(buffer, start, length);
                    else
                    {
                        if (!hasHeader)
                            throw new IOException("Codex 会话日志的首行过长。");
                        discardLine = true;
                        // Large replacement histories can exceed the event buffer. Their
                        // top-level marker still fits in the retained envelope prefix.
                        largeCompaction = CompactedEnvelope.IsMatch(
                            Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)Math.Min(line.Length, 256)));
                        line.SetLength(0);
                    }
                }

                if (newline < 0)
                    break;

                if (!discardLine)
                    ReadEvent(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                else if (largeCompaction)
                    RecordCompaction(true);
                line.SetLength(0);
                discardLine = false;
                largeCompaction = false;
                start = newline + 1;
            }
        }

        private void ReadEvent(string text)
        {
            if (hasHeader && text.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0 &&
                text.IndexOf("\"compacted\"", StringComparison.Ordinal) < 0 &&
                text.IndexOf("\"context_compacted\"", StringComparison.Ordinal) < 0)
                return;

            Dictionary<string, object> item;
            try
            {
                item = json.DeserializeObject(text.TrimStart('\uFEFF')) as Dictionary<string, object>;
            }
            catch (ArgumentException)
            {
                item = null;
            }
            catch (InvalidOperationException)
            {
                item = null;
            }

            var payload = Map(item, "payload");
            string type = Field(item, "type") as string;
            if (!hasHeader)
            {
                Guid actual;
                if (type != "session_meta" ||
                    !Guid.TryParse(Field(payload, "id") as string, out actual) || actual != id)
                    throw new IOException("Codex 会话索引与日志身份不匹配。");
                hasHeader = true;
                return;
            }

            string payloadType = Field(payload, "type") as string;
            if (type == "compacted" || (type == "event_msg" && payloadType == "context_compacted"))
            {
                RecordCompaction(type == "compacted");
                return;
            }
            if (type != "event_msg" || payloadType != "token_count")
                return;

            var info = Map(payload, "info");
            long? total = Counter(Map(info, "total_token_usage"), "total_tokens");
            long? last = Counter(Map(info, "last_token_usage"), "total_tokens");
            if (total.HasValue || last.HasValue)
                latest = new Usage(total, last, Counter(info, "model_context_window"), CompactionCount);
        }

        private void RecordCompaction(bool canonical)
        {
            if (canonical)
                compactedRecords++;
            else
                legacyCompactions++;
            latest = new Usage(latest == null ? null : latest.Total,
                latest == null ? null : latest.Last, null, CompactionCount);
        }

        // Some older rollouts only recorded a notification. Canonical records take precedence
        // in a rollout that has both kinds, so the notification cannot double-count a reset.
        private long CompactionCount
        {
            get { return compactedRecords == 0 ? legacyCompactions : compactedRecords; }
        }

        private static long? Counter(Dictionary<string, object> map, string key)
        {
            object value = Field(map, key);
            if (value is int && (int)value >= 0)
                return (int)value;
            if (value is long && (long)value >= 0)
                return (long)value;
            return null;
        }

        private static Dictionary<string, object> Map(Dictionary<string, object> map, string key)
        {
            return Field(map, key) as Dictionary<string, object>;
        }

        private static object Field(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity
        {
            private uint attributes;
            private System.Runtime.InteropServices.ComTypes.FILETIME creation, access, write;
            private uint volume, sizeHigh, sizeLow, linkCount, indexHigh, indexLow;

            internal static FileIdentity Read(SafeFileHandle file)
            {
                FileIdentity result;
                if (!GetFileInformationByHandle(file, out result))
                    throw new IOException("无法识别 Codex 会话日志文件。");
                return result;
            }

            internal bool Equals(FileIdentity other)
            {
                return volume == other.volume && indexHigh == other.indexHigh && indexLow == other.indexLow;
            }

            internal bool SameSnapshot(FileIdentity other)
            {
                return Equals(other) && sizeHigh == other.sizeHigh && sizeLow == other.sizeLow &&
                    write.dwHighDateTime == other.write.dwHighDateTime &&
                    write.dwLowDateTime == other.write.dwLowDateTime;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity information);
        }
    }
}
