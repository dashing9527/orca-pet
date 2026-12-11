using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace OrcaPet.Core
{
    public static class CrashLogger
    {
        private static int _handled;

        public static string Stage = "Startup";
        public static string CurrentSkinId = "orca";
        public static int RunningCount = 0;

        /// <summary>
        /// Optional UI hook provided by the desktop shell (WPF/Avalonia) to notify user before exit.
        /// </summary>
        public static Action<string> OnFatalPrompt;

        public static string GetLogsDirectory()
        {
            string baseDir = RuntimeLogger.GetBaseDirectory();
            var dir = new DirectoryInfo(baseDir);
            string projectRoot = (dir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) && dir.Parent != null)
                ? dir.Parent.FullName
                : baseDir;
            return Path.Combine(projectRoot, "logs");
        }

        public static void HandleFatal(Exception ex, int exitCode, bool showPrompt)
        {
            if (Interlocked.Exchange(ref _handled, 1) != 0)
                return;

            string logPath = WriteCrashLog(ex, exitCode);
            RuntimeLogger.Error("Fatal crash logged to " + logPath, ex);

            if (showPrompt && OnFatalPrompt != null)
            {
                try { OnFatalPrompt(logPath); } catch { }
            }

            Environment.Exit(exitCode);
        }

        public static string WriteCrashLog(Exception ex, int exitCode)
        {
            string logsDir = GetLogsDirectory();
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string filePath = Path.Combine(logsDir, "crash-" + stamp + ".log");

            try
            {
                if (!Directory.Exists(logsDir))
                    Directory.CreateDirectory(logsDir);

                double memMb = 0;
                double privMb = 0;
                try
                {
                    using (var proc = Process.GetCurrentProcess())
                    {
                        memMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                        privMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
                    }
                }
                catch { }

                var sb = new StringBuilder();
                sb.AppendLine("=== Orca Pet Crash Report ===");
                sb.AppendLine("Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                sb.AppendLine("ExitCode: " + exitCode);
                sb.AppendLine("Stage: " + (Stage ?? "Unknown"));
                sb.AppendLine("Skin: " + (CurrentSkinId ?? "Unknown"));
                sb.AppendLine("RunningCount: " + RunningCount);
                sb.AppendLine($"WorkingSetMB: {memMb:F1}");
                sb.AppendLine($"PrivateMB: {privMb:F1}");
                sb.AppendLine();
                sb.AppendLine("--- Exception ---");
                sb.AppendLine(ex != null ? ex.ToString() : "(null exception object)");

                File.WriteAllText(filePath, RuntimeLogger.RedactSensitive(sb.ToString()), Encoding.UTF8);
            }
            catch { }

            return filePath;
        }
    }
}
