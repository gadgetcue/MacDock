// The dock's log (%LOCALAPPDATA%\MacDock\dock.log): levels, a background writer so logging never blocks the UI thread on
// disk, size-based rotation, and a once-per-place record of exceptions that code deliberately swallows.
//   Program.Log(string)    -> Info       Program.Log(Exception) -> Error (written at once, not queued)
//   DockLog.Debug/Info/Warn/Error        DockLog.Swallowed(ex) inside a catch that otherwise ignores the error
// MACDOCK_LOG=debug in the environment also writes Debug lines.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace MacDock
{
    enum LogLevel { Debug = 0, Info = 1, Warn = 2, Error = 3 }

    static class DockLog
    {
        public const long MaxBytes = 4L << 20;  // rotate at 4 MB
        public const int Keep = 2;              // dock.1.log, dock.2.log

        public static LogLevel MinLevel = string.Equals(Environment.GetEnvironmentVariable("MACDOCK_LOG"), "debug", StringComparison.OrdinalIgnoreCase) ? LogLevel.Debug : LogLevel.Info;

        // For tests: write somewhere else.
        internal static string DirOverride;
        static string Dir { get { return DirOverride ?? AppPaths.LogDir; } }
        static string FilePath { get { return Path.Combine(Dir, "dock.log"); } }

        static readonly object gate = new object();
        static readonly StringBuilder pending = new StringBuilder();
        static Timer writer;

        public static void Debug(string m) { Write(LogLevel.Debug, m); }
        public static void Info(string m) { Write(LogLevel.Info, m); }
        public static void Warn(string m) { Write(LogLevel.Warn, m); }
        public static void Error(string m) { Write(LogLevel.Error, m); }
        public static void Error(Exception ex) { Write(LogLevel.Error, ex == null ? "(null exception)" : ex.ToString()); }

        public static void Write(LogLevel level, string message)
        {
            if (level < MinLevel) return;
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + Tag(level) + " " + message + Environment.NewLine;
                lock (gate)
                {
                    pending.Append(line);
                    if (writer == null) writer = new Timer(_ => Flush(), null, 250, 250);
                }
                if (level >= LogLevel.Error || pending.Length > 64 * 1024) Flush(); // errors may come right before the process dies
            }
            catch { }
        }

        static string Tag(LogLevel l) { return l == LogLevel.Debug ? "DEBUG" : l == LogLevel.Info ? "INFO " : l == LogLevel.Warn ? "WARN " : "ERROR"; }

        // Writes everything queued. Safe to call from any thread, and before a deliberate exit or kill.
        public static void Flush()
        {
            lock (gate)
            {
                if (pending.Length == 0) return;
                try
                {
                    Directory.CreateDirectory(Dir);
                    Rotate();
                    File.AppendAllText(FilePath, pending.ToString());
                    pending.Clear();
                }
                catch (IOException) { if (pending.Length > 1 << 20) pending.Clear(); } // locked or full disk: retry next tick, never grow forever
                catch (UnauthorizedAccessException) { pending.Clear(); }
            }
        }

        static void Rotate()
        {
            var f = new FileInfo(FilePath);
            if (!f.Exists || f.Length < MaxBytes) return;
            for (int i = Keep; i >= 1; i--)
            {
                string older = Path.Combine(Dir, "dock." + i + ".log");
                string newer = i == 1 ? FilePath : Path.Combine(Dir, "dock." + (i - 1) + ".log");
                if (i == Keep && File.Exists(older)) File.Delete(older);
                if (File.Exists(newer)) File.Move(newer, older);
            }
        }

        // ---------- swallowed exceptions ----------
        // Many catches ignore errors on purpose (a window that closed, a file being written). Each place is logged once per run,
        // so a real problem shows up in the log without flooding it; later hits are only counted (Debug).
        static readonly Dictionary<string, int> swallowed = new Dictionary<string, int>();

        public static void Swallowed(Exception ex, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            try
            {
                string where = Path.GetFileName(file) + ":" + line;
                int n;
                lock (swallowed) { swallowed.TryGetValue(where, out n); swallowed[where] = ++n; }
                if (n == 1) Write(LogLevel.Info, "ignored " + (ex == null ? "error" : ex.GetType().Name + ": " + ex.Message) + " at " + where);
                else if (n == 10 || n == 100 || n == 1000) Write(LogLevel.Debug, "ignored " + n + " errors at " + where);
            }
            catch { }
        }

        internal static int SwallowedCount(string where) { lock (swallowed) { int n; return swallowed.TryGetValue(where, out n) ? n : 0; } }
    }
}
