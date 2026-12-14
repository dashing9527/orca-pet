using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace OrcaPet.Core
{
    public static class SettingsStore
    {
        public static string GetSettingsPath()
        {
            return Path.Combine(RuntimeLogger.GetBaseDirectory(), "orca-pet.cfg");
        }

        public static string GetUserExitFlagPath(string overrideDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(overrideDir) ? RuntimeLogger.GetBaseDirectory() : overrideDir;
            return Path.Combine(dir, "user-exit.flag");
        }

        public static bool WriteUserExitFlag(string reason = "user", string overrideDir = null)
        {
            try
            {
                string path = GetUserExitFlagPath(overrideDir);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                string content = "reason=" + SanitizeCfgVal(string.IsNullOrWhiteSpace(reason) ? "user" : reason)
                    + "\r\nat=" + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + "\r\n";
                File.WriteAllText(path, content, Encoding.UTF8);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool ClearUserExitFlag(string overrideDir = null)
        {
            try
            {
                string path = GetUserExitFlagPath(overrideDir);
                if (File.Exists(path))
                    File.Delete(path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool HasUserExitFlag(string overrideDir = null)
        {
            try
            {
                return File.Exists(GetUserExitFlagPath(overrideDir));
            }
            catch
            {
                return false;
            }
        }

        public static AppSettings Load(string overridePath = null)
        {
            var settings = new AppSettings();
            try
            {
                string path = string.IsNullOrWhiteSpace(overridePath) ? GetSettingsPath() : overridePath;
                if (!File.Exists(path)) return settings;

                string[] lines = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var sr = new StreamReader(fs, Encoding.UTF8);
                        string content = sr.ReadToEnd();
                        lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                        break;
                    }
                    catch
                    {
                        System.Threading.Thread.Sleep(30);
                    }
                }
                if (lines == null) return settings;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    if (key == "Left" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double dLeft))
                    {
                        settings.Left = dLeft;
                        settings.HasSavedPosition = true;
                    }
                    else if (key == "Top" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double dTop))
                    {
                        settings.Top = dTop;
                    }
                    else if (key == "Skin")
                    {
                        if (val == "0") settings.SkinId = "orca";
                        else if (val == "1") settings.SkinId = "mikan";
                        else if (val == "2") settings.SkinId = "wisp";
                        else if (SkinManager.IsSafeSkinId(val)) settings.SkinId = val;
                    }
                    else if (key == "CountStyle")
                    {
                        string cs = (val ?? "").Trim().ToUpperInvariant();
                        if (cs == "A" || cs == "B" || cs == "C")
                            settings.CountStyle = cs;
                    }
                    else if (key == "PanelTheme")
                    {
                        string pt = (val ?? "").Trim().ToLowerInvariant();
                        if (pt == "orca" || pt == "light" || pt == "dark")
                            settings.PanelTheme = pt;
                    }
                    else if (key == "PrivacyMode")
                    {
                        settings.PrivacyMode = IsTruthy(val);
                    }
                    else if (key == "AutoDndFullscreen")
                    {
                        settings.AutoDndFullscreen = !IsFalsy(val);
                    }
                    else if (key == "ManualDnd")
                    {
                        settings.ManualDnd = IsTruthy(val);
                    }
                    else if (key == "StuckMinutes" && int.TryParse(val, out int stuck) && stuck >= 0 && stuck <= 60)
                    {
                        settings.StuckMinutes = stuck;
                    }
                    else if (key == "AutoStart")
                    {
                        if (IsFalsy(val)) settings.AutoStart = false;
                        else if (IsTruthy(val)) settings.AutoStart = true;
                    }
                    else if (key == "AutoSwitch")
                    {
                        if (IsFalsy(val)) settings.AutoSwitch = false;
                        else if (IsTruthy(val)) settings.AutoSwitch = true;
                    }
                    else if (key == "MiniMode")
                    {
                        if (IsTruthy(val)) settings.MiniMode = true;
                        else if (IsFalsy(val)) settings.MiniMode = false;
                    }
                    else if (key == "ResetPosition")
                    {
                        settings.PendingResetPosition = IsTruthy(val);
                    }
                    else if (key == "ReloadSkins")
                    {
                        settings.PendingReloadSkins = IsTruthy(val);
                    }
                    else if (key == "MinDwellSeconds" && int.TryParse(val, out int dwell) && dwell >= 0 && dwell <= 60)
                    {
                        settings.MinDwellSeconds = dwell;
                    }
                    else if (key == "FallbackPollSeconds" && int.TryParse(val, out int poll) && poll >= 15 && poll <= 300)
                    {
                        settings.FallbackPollSeconds = poll;
                    }
                    else if (key == "ShowStartToast" && bool.TryParse(val, out bool bStart))
                    {
                        settings.ShowStartToast = bStart;
                    }
                    else if (key == "ShowProgressToast" && bool.TryParse(val, out bool bProg))
                    {
                        settings.ShowProgressToast = bProg;
                    }
                    else if (key == "ShowFinishToast" && bool.TryParse(val, out bool bFin))
                    {
                        settings.ShowFinishToast = bFin;
                    }
                    else if (key == "ToastCooldownSeconds" && int.TryParse(val, out int cool) && cool >= 3 && cool <= 30)
                    {
                        settings.ToastCooldownSeconds = cool;
                    }
                    else if (key == "StateFilePath")
                    {
                        settings.StateFilePath = val;
                    }
                    else if (key == "DismissedNeedsYou")
                    {
                        settings.DismissedNeedsYou = val;
                    }
                }
            }
            catch { }
            return settings;
        }

        public static void Save(AppSettings settings, string overridePath = null)
        {
            if (settings == null) return;
            try
            {
                string safeSkin = SkinManager.IsSafeSkinId(settings.SkinId) ? settings.SkinId : "orca";
                var sb = new StringBuilder();
                if (settings.HasSavedPosition)
                {
                    sb.AppendLine("Left=" + settings.Left.ToString("0.##", CultureInfo.InvariantCulture));
                    sb.AppendLine("Top=" + settings.Top.ToString("0.##", CultureInfo.InvariantCulture));
                }
                sb.AppendLine("Skin=" + safeSkin);
                sb.AppendLine("CountStyle=" + SanitizeCfgVal(string.IsNullOrWhiteSpace(settings.CountStyle) ? "A" : settings.CountStyle));
                sb.AppendLine("PanelTheme=" + SanitizeCfgVal(string.IsNullOrWhiteSpace(settings.PanelTheme) ? "orca" : settings.PanelTheme));
                sb.AppendLine("PrivacyMode=" + (settings.PrivacyMode ? "1" : "0"));
                sb.AppendLine("AutoDndFullscreen=" + (settings.AutoDndFullscreen ? "1" : "0"));
                sb.AppendLine("ManualDnd=" + (settings.ManualDnd ? "1" : "0"));
                sb.AppendLine("StuckMinutes=" + settings.StuckMinutes);
                sb.AppendLine("AutoStart=" + (settings.AutoStart ? "1" : "0"));
                sb.AppendLine("AutoSwitch=" + (settings.AutoSwitch ? "1" : "0"));
                sb.AppendLine("MiniMode=" + (settings.MiniMode ? "1" : "0"));
                sb.AppendLine("MinDwellSeconds=" + settings.MinDwellSeconds);
                sb.AppendLine("FallbackPollSeconds=" + settings.FallbackPollSeconds);
                sb.AppendLine("ShowStartToast=" + settings.ShowStartToast);
                sb.AppendLine("ShowProgressToast=" + settings.ShowProgressToast);
                sb.AppendLine("ShowFinishToast=" + settings.ShowFinishToast);
                sb.AppendLine("ToastCooldownSeconds=" + settings.ToastCooldownSeconds);
                if (!string.IsNullOrWhiteSpace(settings.StateFilePath))
                    sb.AppendLine("StateFilePath=" + SanitizeCfgVal(settings.StateFilePath));
                if (!string.IsNullOrWhiteSpace(settings.DismissedNeedsYou))
                    sb.AppendLine("DismissedNeedsYou=" + SanitizeCfgVal(settings.DismissedNeedsYou));

                string targetPath = string.IsNullOrWhiteSpace(overridePath) ? GetSettingsPath() : overridePath;
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string tmpPath = targetPath + ".tmp." + Process.GetCurrentProcess().Id;
                File.WriteAllText(tmpPath, sb.ToString(), Encoding.UTF8);
                if (File.Exists(targetPath))
                    File.Replace(tmpPath, targetPath, null);
                else
                    File.Move(tmpPath, targetPath);
            }
            catch { }
        }

        private static bool IsTruthy(string v) =>
            v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

        private static bool IsFalsy(string v) =>
            v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);

        private static string SanitizeCfgVal(string raw) =>
            string.IsNullOrEmpty(raw) ? "" : raw.Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
