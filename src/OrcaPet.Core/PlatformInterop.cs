using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OrcaPet.Core
{
    public static class PlatformInterop
    {
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        public static string ResolveOrcaExecutable()
        {
            if (OperatingSystem.IsWindows())
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string candidate = Path.Combine(localAppData, "Programs", "orca", "resources", "bin", "orca.exe");
                if (File.Exists(candidate)) return candidate;
                return "orca.exe";
            }
            return "orca";
        }

        public static uint GetGdiObjectCount()
        {
            if (!OperatingSystem.IsWindows()) return 0;
            try
            {
                using var proc = Process.GetCurrentProcess();
                return GetGuiResources(proc.Handle, 0);
            }
            catch { return 0; }
        }

        public static uint GetUserObjectCount()
        {
            if (!OperatingSystem.IsWindows()) return 0;
            try
            {
                using var proc = Process.GetCurrentProcess();
                return GetGuiResources(proc.Handle, 1);
            }
            catch { return 0; }
        }

        public static bool IsFullscreenOrPresentationMode()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                if (SHQueryUserNotificationState(out int state) == 0)
                    return state == 2 || state == 3 || state == 4;
            }
            catch { }
            return false;
        }

        public static bool FocusOrcaWindow()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                IntPtr target = FindOrcaMainWindow();
                if (target == IntPtr.Zero) return false;

                ShowWindow(target, IsIconic(target) ? SW_RESTORE : SW_SHOW);

                IntPtr fg = GetForegroundWindow();
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint curThread = GetCurrentThreadId();

                bool attached = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
                try
                {
                    BringWindowToTop(target);
                    SetForegroundWindow(target);
                }
                finally
                {
                    if (attached) AttachThreadInput(curThread, fgThread, false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static IntPtr FindOrcaMainWindow()
        {
            var orcaPids = new HashSet<uint>();
            Process[] procs = Process.GetProcessesByName("Orca");
            IntPtr firstMain = IntPtr.Zero;

            for (int i = 0; i < procs.Length; i++)
            {
                try
                {
                    orcaPids.Add((uint)procs[i].Id);
                    IntPtr h = procs[i].MainWindowHandle;
                    if (h != IntPtr.Zero)
                    {
                        string title = procs[i].MainWindowTitle ?? "";
                        if (title.IndexOf("Orca", StringComparison.OrdinalIgnoreCase) >= 0)
                            return h;
                        if (firstMain == IntPtr.Zero)
                            firstMain = h;
                    }
                }
                catch { }
            }

            if (firstMain != IntPtr.Zero) return firstMain;
            if (orcaPids.Count == 0) return IntPtr.Zero;

            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!orcaPids.Contains(pid)) return true;

                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;

                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                if (sb.ToString().IndexOf("Orca", StringComparison.OrdinalIgnoreCase) >= 0 && (IsWindowVisible(hWnd) || IsIconic(hWnd)))
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        public static void ActivateWorktreeAndFocusOrca(string worktreeId)
        {
            FocusOrcaWindow();
            if (string.IsNullOrWhiteSpace(worktreeId)) return;

            string wt = worktreeId.Trim();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string orcaExe = ResolveOrcaExecutable();
                    string selector = wt.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                        || wt.StartsWith("folder:", StringComparison.OrdinalIgnoreCase)
                        || wt.StartsWith("identity:", StringComparison.OrdinalIgnoreCase)
                        ? wt
                        : ("id:" + wt);

                    var psi = new ProcessStartInfo
                    {
                        FileName = orcaExe,
                        Arguments = $"worktree activate --worktree \"{selector.Replace("\"", "")}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(4000);
                }
                catch { }
            });
        }
    }
}
