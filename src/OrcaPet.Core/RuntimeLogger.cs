using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OrcaPet.Core
{
    /// <summary>
    /// Lightweight rolling runtime logger at bin/logs/runtime.log (max 1 MB x 3 files).
    /// Automatically redacts OS user profile names and local project paths.
    /// </summary>
    public static class RuntimeLogger
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object SyncLock = new object();
        private static readonly Regex UserPathRx = new Regex(@"([A-Za-z]:\\Users\\)[^\\/\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex UnixUserPathRx = new Regex(@"(/Users/|/home/)[^/\s]+", RegexOptions.Compiled);
        private static readonly Regex ProjectPathRx = new Regex(@"[A-Za-z]:\\[^\r\n""'<>|]*?\\orca-pet(?:-avalonia)?\\", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static string _logPath;

        public static string RedactSensitive(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = UserPathRx.Replace(text, "$1<user>");
            s = UnixUserPathRx.Replace(s, "$1<user>");
            return ProjectPathRx.Replace(s, "<orca-pet>\\");
        }

        public static string GetBaseDirectory()
        {
            string baseDir = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.GetDirectoryName(typeof(RuntimeLogger).Assembly.Location) ?? ".";
            }
            return baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static string GetLogPath()
        {
            if (!string.IsNullOrEmpty(_logPath)) return _logPath;
            _logPath = Path.Combine(GetBaseDirectory(), "logs", "runtime.log");
            return _logPath;
        }

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);

        public static void Error(string message, Exception ex)
        {
            string full = ex != null
                ? $"{message} | {ex.GetType().Name}: {ex.Message}"
                : message;
            Write("ERROR", full);
        }

        private static void Write(string level, string message)
        {
            try
            {
                string path = GetLogPath();
                lock (SyncLock)
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    RotateIfNeeded(path);

                    string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {RedactSensitive(message ?? "")}{Environment.NewLine}";
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never crash the pet
            }
        }

        private static void RotateIfNeeded(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                if (info.Length < MaxBytes) return;

                string rot1 = path + ".1";
                string rot2 = path + ".2";
                if (File.Exists(rot2)) File.Delete(rot2);
                if (File.Exists(rot1)) File.Move(rot1, rot2);
                File.Move(path, rot1);
            }
            catch { }
        }
    }
}
