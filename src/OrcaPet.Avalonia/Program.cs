using System;
using System.Threading;
using Avalonia;
using OrcaPet.Core;

namespace OrcaPet.Avalonia
{
    internal static class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        public static void Main(string[] args)
        {
            bool simulateCrash = false;
            bool silentCrash = false;
            bool enableHwRender = false;
            bool enableMemLog = string.Equals(Environment.GetEnvironmentVariable("ORCA_PET_MEMLOG"), "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.GetEnvironmentVariable("ORCA_PET_MEMLOG"), "true", StringComparison.OrdinalIgnoreCase);

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--simulate-crash", StringComparison.OrdinalIgnoreCase)) simulateCrash = true;
                    else if (string.Equals(args[i], "--silent-crash", StringComparison.OrdinalIgnoreCase)) silentCrash = true;
                    else if (string.Equals(args[i], "--hw-render", StringComparison.OrdinalIgnoreCase)) enableHwRender = true;
                    else if (string.Equals(args[i], "--memlog", StringComparison.OrdinalIgnoreCase)) enableMemLog = true;
                }
            }

            App.EnableMemLog = enableMemLog;
            App.IsSoftwareRender = !enableHwRender;

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                CrashLogger.HandleFatal(e.ExceptionObject as Exception, 1, !silentCrash);
            };

            if (simulateCrash)
            {
                CrashLogger.Stage = "SimulateCrash";
                CrashLogger.CurrentSkinId = "orca";
                CrashLogger.RunningCount = 2;
                CrashLogger.HandleFatal(new InvalidOperationException("Simulated crash for Avalonia crash-log verification."), 1, !silentCrash);
                return;
            }

            _singleInstanceMutex = new Mutex(true, "Local\\OrcaPetAvaloniaDesktopWidgetSingleton", out bool createdNew);
            if (!createdNew)
                return;

            try
            {
                BuildAvaloniaApp(enableHwRender).StartWithClassicDesktopLifetime(args);
            }
            catch (Exception ex)
            {
                CrashLogger.HandleFatal(ex, 1, !silentCrash);
            }
            finally
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _singleInstanceMutex.Dispose();
            }
        }

        private static AppBuilder BuildAvaloniaApp(bool enableHwRender)
        {
            var builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace();

            if (!enableHwRender)
            {
                // Default to Software + RedirectionSurface on Windows so Avalonia skips ANGLE/D3D11/DirectComposition
                // and avoids committing 60-150 MB of GPU/WARP private memory on virtual display adapters.
                builder = builder.With(new Win32PlatformOptions
                {
                    RenderingMode = new[] { Win32RenderingMode.Software },
                    CompositionMode = new[] { Win32CompositionMode.RedirectionSurface }
                });
            }

            return builder;
        }
    }
}
