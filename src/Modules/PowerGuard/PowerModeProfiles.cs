using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GuardCenter
{
    internal static class PowerModeNames
    {
        public const string Server = "server";
        public const string Balanced = "balanced";
        public const string Performance = "performance";

        public static string Normalize(string value)
        {
            if (string.Equals(value, Server, StringComparison.OrdinalIgnoreCase)) return Server;
            if (string.Equals(value, Balanced, StringComparison.OrdinalIgnoreCase)) return Balanced;
            if (string.Equals(value, Performance, StringComparison.OrdinalIgnoreCase)) return Performance;
            return null;
        }

        public static string Title(string value)
        {
            return value == Server ? "Always-on Server"
                : value == Balanced ? "平衡模式" : "效能模式";
        }
    }

    // -1 means inherit this setting from the original Windows scheme.
    internal sealed class PowerModeProfile
    {
        public int DisplayMinutes;
        public int SleepMinutes;
        public int HibernateMinutes = -1;
        public int ProcessorMinPercent = -1;
        public int ProcessorMaxPercent = 100;
        public int EnergyPreference = -1;
        public int PcieLinkState = -1;

        public static PowerModeProfile Recommended(string mode)
        {
            return new PowerModeProfile
            {
                DisplayMinutes = mode == PowerModeNames.Server ? 3 : mode == PowerModeNames.Balanced ? 10 : 15,
                SleepMinutes = mode == PowerModeNames.Server ? 0 : 60,
                HibernateMinutes = mode == PowerModeNames.Server ? 0 : -1,
                EnergyPreference = mode == PowerModeNames.Performance ? 20 : -1
            };
        }

        public PowerModeProfile Clone()
        {
            return (PowerModeProfile)MemberwiseClone();
        }

        public static bool IsValid(PowerModeProfile value, out string error)
        {
            if (value == null || value.DisplayMinutes < 0 || value.DisplayMinutes > 1440
                || value.SleepMinutes < 0 || value.SleepMinutes > 43200
                || value.HibernateMinutes < -1 || value.HibernateMinutes > 43200
                || value.ProcessorMinPercent < -1 || value.ProcessorMinPercent > 100
                || value.ProcessorMaxPercent < 1 || value.ProcessorMaxPercent > 100
                || (value.ProcessorMinPercent >= 0 && value.ProcessorMinPercent > value.ProcessorMaxPercent)
                || value.EnergyPreference < -1 || value.EnergyPreference > 100
                || value.PcieLinkState < -1 || value.PcieLinkState > 2)
            {
                error = "性能模式參數超出有效範圍。-1 表示繼承原本設定。";
                return false;
            }
            error = string.Empty;
            return true;
        }
    }

    internal sealed class PowerModesSettings
    {
        public bool Enabled;
        public string Selected = PowerModeNames.Balanced;
        public string StartupDefault = PowerModeNames.Balanced;
        public string OriginalScheme = string.Empty;
        public string ServerScheme = string.Empty;
        public string BalancedScheme = string.Empty;
        public string PerformanceScheme = string.Empty;
        public PowerModeProfile Server = PowerModeProfile.Recommended(PowerModeNames.Server);
        public PowerModeProfile Balanced = PowerModeProfile.Recommended(PowerModeNames.Balanced);
        public PowerModeProfile Performance = PowerModeProfile.Recommended(PowerModeNames.Performance);

        public PowerModeProfile Profile(string mode)
        {
            switch (PowerModeNames.Normalize(mode))
            {
                case PowerModeNames.Server: return Server;
                case PowerModeNames.Balanced: return Balanced;
                case PowerModeNames.Performance: return Performance;
                default: throw new ArgumentException("Unknown power mode.", nameof(mode));
            }
        }

        public string Scheme(string mode)
        {
            switch (PowerModeNames.Normalize(mode))
            {
                case PowerModeNames.Server: return ServerScheme;
                case PowerModeNames.Balanced: return BalancedScheme;
                case PowerModeNames.Performance: return PerformanceScheme;
                default: return string.Empty;
            }
        }

        public void SetScheme(string mode, string value)
        {
            switch (PowerModeNames.Normalize(mode))
            {
                case PowerModeNames.Server: ServerScheme = value; break;
                case PowerModeNames.Balanced: BalancedScheme = value; break;
                case PowerModeNames.Performance: PerformanceScheme = value; break;
                default: throw new ArgumentException("Unknown power mode.", nameof(mode));
            }
        }
    }

    // Own a separate scheme for each mode; never edit the user's original Windows power plan.
    internal sealed class WindowsPowerModeSchemes
    {
        private static readonly Regex GuidPattern = new Regex(
            @"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}",
            RegexOptions.Compiled);
        private readonly PowerModesSettings settings;
        private readonly Action save;

        public WindowsPowerModeSchemes(PowerModesSettings settings, Action save)
        {
            this.settings = settings;
            this.save = save;
        }

        public bool TryApply(string mode, out string error)
        {
            mode = PowerModeNames.Normalize(mode);
            if (mode == null)
            {
                error = "未知的性能模式。";
                return false;
            }
            var profile = settings.Profile(mode);
            if (!PowerModeProfile.IsValid(profile, out error)) return false;

            string baseline = settings.OriginalScheme;
            string check;
            if (!IsGuid(baseline) || !Run("/query", out check, baseline))
            {
                // Profiles copied from another PC can refer to power schemes that do not exist here.
                if (!TryGetActiveScheme(out baseline, out error)) return false;
            }

            // Every apply is transactional: construct an inactive copy, then activate it.
            // Existing Guard Center schemes and the user's baseline are left unchanged on failure.
            string old = settings.Scheme(mode);
            string id = Guid.NewGuid().ToString("D");
            // Prefer a Balanced-derived scheme, especially on Modern Standby laptops.
            // EPP changes performance preference; no mode disables GPU or caps CPU max speed.
            const string balancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
            string source = Run("/query", out check, balancedGuid) ? balancedGuid : baseline;
            // Performance mode can use EPP without forcing a high minimum CPU clock.
            if (!Run("/duplicatescheme", out error, source, id)) return false;
            bool activated = false;
            try
            {
                if (!Run("/changename", out error, id, "Guard Center - " + PowerModeNames.Title(mode))) return false;
                if (!Set(id, "SUB_VIDEO", "VIDEOIDLE", profile.DisplayMinutes * 60, out error)) return false;
                if (!Set(id, "SUB_SLEEP", "STANDBYIDLE", profile.SleepMinutes * 60, out error)) return false;
                if (profile.HibernateMinutes >= 0 &&
                    !Set(id, "SUB_SLEEP", "HIBERNATEIDLE", profile.HibernateMinutes * 60, out error)) return false;
                if (profile.ProcessorMinPercent >= 0 &&
                    !Set(id, "SUB_PROCESSOR", "PROCTHROTTLEMIN", profile.ProcessorMinPercent, out error)) return false;
                if (!Set(id, "SUB_PROCESSOR", "PROCTHROTTLEMAX", profile.ProcessorMaxPercent, out error)) return false;
                if (profile.EnergyPreference >= 0 &&
                    !Set(id, "SUB_PROCESSOR", "PERFEPP", profile.EnergyPreference, out error)) return false;
                if (profile.PcieLinkState >= 0 &&
                    !Set(id, "SUB_PCIEXPRESS", "ASPM", profile.PcieLinkState, out error)) return false;
                if (!Run("/setactive", out error, id)) return false;
                activated = true;
                settings.OriginalScheme = baseline;
                settings.SetScheme(mode, id);
                settings.Selected = mode;
                settings.Enabled = true;
                save();
                if (IsGuid(old) && !string.Equals(old, baseline, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(old, id, StringComparison.OrdinalIgnoreCase))
                {
                    // An old scheme may still be in use externally; failure to delete is harmless.
                    string ignored;
                    Run("/delete", out ignored, old);
                }
                error = string.Empty;
                return true;
            }
            finally
            {
                if (!activated)
                {
                    string ignored;
                    Run("/delete", out ignored, id);
                }
            }
        }

        public bool TryGetActiveScheme(out string id, out string error)
        {
            string output;
            if (!Run("/getactivescheme", out error, out output))
            {
                id = string.Empty;
                return false;
            }
            Match match = GuidPattern.Match(output);
            if (!match.Success)
            {
                id = string.Empty;
                error = "無法讀取 Windows 目前使用的電源配置 GUID。";
                return false;
            }
            id = match.Value.ToLowerInvariant();
            return true;
        }

        public bool TryRestoreOriginal(out string error)
        {
            if (!IsGuid(settings.OriginalScheme))
            {
                error = "尚未記錄 Windows 原本的電源配置。";
                return false;
            }
            if (!Run("/setactive", out error, settings.OriginalScheme)) return false;
            settings.Enabled = false;
            save();
            return true;
        }

        private static bool IsGuid(string value) { Guid parsed; return Guid.TryParse(value, out parsed); }

        private static bool Set(string scheme, string group, string setting, int value, out string error)
        {
            return Run("/setacvalueindex", out error, scheme, group, setting, value.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
        }

        private static bool Run(string command, out string error, params string[] args)
        {
            string output;
            return Run(command, out error, out output, args);
        }

        private static bool Run(string command, out string error, out string output, params string[] args)
        {
            output = string.Empty;
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add(command);
                foreach (string arg in args) start.ArgumentList.Add(arg);
                using (Process process = Process.Start(start))
                {
                    if (process == null) { error = "無法啟動 powercfg。"; return false; }
                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(15000))
                    {
                        try { process.Kill(); } catch { }
                        error = "powercfg 操作逾時。";
                        return false;
                    }
                    output = stdout + stderr;
                    if (process.ExitCode != 0)
                    {
                        error = "powercfg " + command + " 失敗（" + process.ExitCode + "）：" + output.Trim();
                        return false;
                    }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = "Windows 電源設定操作失敗：" + ex.Message;
                return false;
            }
        }
    }
}
