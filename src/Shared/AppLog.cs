using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GuardCenter
{
    internal static class AppLog
    {
        internal const long MaximumBytes = 2 * 1024 * 1024;
        internal static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);

        private static readonly LogFileWriter Writer = new LogFileWriter(AppPaths.LogPath,
            MaximumBytes, RepeatWindow);

        public static void Write(string area, string message)
        {
            try
            {
                AppPaths.EnsureRoot();
                Writer.Write(area, message, DateTime.Now);
            }
            catch
            {
                // Logging must never make a system operation fail.
            }
        }

        // For messages that can recur every few seconds: the first one is written, repeats with
        // the same key are counted, and the count is added to the next one after the window.
        public static void WriteRepeating(string area, string key, string message)
        {
            try
            {
                AppPaths.EnsureRoot();
                Writer.WriteRepeating(area, key, message, DateTime.Now);
            }
            catch
            {
                // Logging must never make a system operation fail.
            }
        }

        public static void Clear()
        {
            AppPaths.EnsureRoot();
            Writer.Clear();
        }
    }

    internal sealed class LogFileWriter
    {
        private const int MaximumRepeatKeys = 256;

        private readonly object sync = new object();
        private readonly string path;
        private readonly long maximumBytes;
        private readonly TimeSpan repeatWindow;
        private readonly Dictionary<string, RepeatState> repeats =
            new Dictionary<string, RepeatState>(StringComparer.Ordinal);

        private sealed class RepeatState
        {
            public DateTime LastWritten;
            public int Suppressed;
        }

        public LogFileWriter(string path, long maximumBytes, TimeSpan repeatWindow)
        {
            this.path = path;
            this.maximumBytes = maximumBytes;
            this.repeatWindow = repeatWindow;
        }

        public string PreviousPath
        {
            get
            {
                return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(path) + ".previous" + Path.GetExtension(path));
            }
        }

        public void Write(string area, string message, DateTime now)
        {
            lock (sync)
            {
                Append(area, message, now);
            }
        }

        public void WriteRepeating(string area, string key, string message, DateTime now)
        {
            lock (sync)
            {
                string repeatKey = (area ?? string.Empty) + "\n" + (key ?? string.Empty);
                string suffix = string.Empty;
                RepeatState state;
                if (repeats.TryGetValue(repeatKey, out state))
                {
                    // A clock moved backwards must not silence a message indefinitely.
                    if (now >= state.LastWritten && now - state.LastWritten < repeatWindow)
                    {
                        state.Suppressed++;
                        return;
                    }
                    if (state.Suppressed > 0)
                    {
                        suffix = " (repeated " + state.Suppressed + " more times since "
                            + state.LastWritten.ToString("yyyy-MM-dd HH:mm:ss") + ")";
                    }
                }
                else
                {
                    if (repeats.Count >= MaximumRepeatKeys)
                    {
                        repeats.Clear();
                    }
                    state = new RepeatState();
                    repeats[repeatKey] = state;
                }

                state.LastWritten = now;
                state.Suppressed = 0;
                Append(area, (message ?? string.Empty) + suffix, now);
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                repeats.Clear();
                File.WriteAllText(path, string.Empty, Encoding.UTF8);
                File.Delete(PreviousPath);
            }
        }

        private void Append(string area, string message, DateTime now)
        {
            RotateIfNeeded();
            string safeArea = string.IsNullOrWhiteSpace(area) ? "Guard Center" : area.Trim();
            // Elevated helper processes write to the same file, so it stays shareable.
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + safeArea + "] "
                    + (message ?? string.Empty) + Environment.NewLine);
            }
        }

        private void RotateIfNeeded()
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length >= maximumBytes)
                {
                    File.Move(path, PreviousPath, true);
                }
            }
            catch (IOException)
            {
                // Another process has the file open; keep appending and rotate next time.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
