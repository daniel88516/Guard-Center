using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GuardCenter
{
    internal enum HealthSeverity
    {
        Info,
        Warning,
        Critical
    }

    internal sealed class HealthRule
    {
        public string Id;
        public string Title;
        public HealthSeverity Severity;
        public string Description;
        // Reported when it happens, or at the next start when Guard Center was not running.
        public bool Notify;
        public bool NotifyAfterRestart;
        // A notification needs this many occurrences within a day.
        public int NotifyAfter = 1;
        // Windows writes the event as information, also when nothing is wrong.
        public bool Informational;
        public Predicate<SystemEvent> Applies;
        public Dictionary<string, int[]> Events =
            new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
    }

    // The event ids and their meaning come from the message files that ship with Windows.
    internal static class HealthRules
    {
        internal const string NetworkPorts = "network-ports";
        internal const string UnexpectedRestart = "unexpected-restart";
        internal const string ShortSleep = "short-sleep";
        private const string WakeProvider = "Microsoft-Windows-Power-Troubleshooter";
        private const string PowerButtonWake = "1";
        private static readonly TimeSpan ShortSleepLimit = TimeSpan.FromMinutes(2);

        public static readonly IReadOnlyList<HealthRule> All = new List<HealthRule>
        {
            new HealthRule
            {
                Id = UnexpectedRestart,
                Title = "電腦沒有正常關機",
                Severity = HealthSeverity.Critical,
                Description = "Windows 沒有正常關機就重新啟動，可能是藍畫面、當機或斷電。",
                Notify = true,
                NotifyAfterRestart = true,
                Events =
                {
                    { "Microsoft-Windows-Kernel-Power", new[] { 41 } },
                    { "Microsoft-Windows-WER-SystemErrorReporting", new[] { 1001 } }
                }
            },
            new HealthRule
            {
                Id = "hardware-fatal",
                Title = "硬體嚴重錯誤",
                Severity = HealthSeverity.Critical,
                Description = "處理器、記憶體或匯流排回報無法修正的錯誤。先取消超頻並檢查散熱與記憶體。",
                Notify = true,
                NotifyAfterRestart = true,
                Events = { { "Microsoft-Windows-WHEA-Logger", new[] { 1, 18, 20, 46 } } }
            },
            new HealthRule
            {
                Id = "disk-failure",
                Title = "磁碟可能損壞",
                Severity = HealthSeverity.Critical,
                Description = "磁碟回報壞軌、硬體錯誤、即將故障，或檔案系統損毀。請先備份重要資料。",
                Notify = true,
                NotifyAfterRestart = true,
                Events =
                {
                    { "disk", new[] { 7, 52, 154 } },
                    { "Ntfs", new[] { 55 } },
                    { "Microsoft-Windows-Ntfs", new[] { 55 } }
                }
            },
            new HealthRule
            {
                Id = "disk-io",
                Title = "磁碟讀寫異常",
                Severity = HealthSeverity.Warning,
                Description = "讀寫需要重試、逾時重設或寫入失敗。外接磁碟先檢查線材與連接埠；內接磁碟反覆出現就先備份。",
                Notify = true,
                Events =
                {
                    { "disk", new[] { 11, 51, 153 } },
                    { "stornvme", new[] { 11, 129 } },
                    { "storahci", new[] { 11, 129 } },
                    { "Microsoft-Windows-Ntfs", new[] { 140 } }
                }
            },
            new HealthRule
            {
                Id = "hardware-corrected",
                Title = "硬體錯誤（已自動修正）",
                Severity = HealthSeverity.Warning,
                Description = "硬體出錯但已自動修正。次數持續增加時，檢查超頻、記憶體設定與散熱。",
                Notify = true,
                Events = { { "Microsoft-Windows-WHEA-Logger", new[] { 17, 19, 47 } } }
            },
            new HealthRule
            {
                Id = NetworkPorts,
                Title = "網路連接埠不足",
                Severity = HealthSeverity.Warning,
                Description = "Windows 分配不到新的連接埠，嚴重時程式會連不上網路。發生時會記下用量最多的程式。",
                Notify = true,
                Events = { { "Tcpip", new[] { 4227, 4231, 4266 } } }
            },
            new HealthRule
            {
                Id = ShortSleep,
                Title = "剛睡著就被喚醒",
                Severity = HealthSeverity.Warning,
                Description = "電腦睡眠不到兩分鐘就醒來。反覆發生時，電腦整晚都不會真的睡著。可在裝置管理員開啟喚醒來源的內容，於「電源管理」取消「允許這個裝置喚醒電腦」；接在它上面的鍵盤與滑鼠可能也會無法再喚醒電腦。",
                Notify = true,
                NotifyAfter = 3,
                Informational = true,
                Applies = IsShortSleep,
                Events = { { WakeProvider, new[] { 1 } } }
            },
            new HealthRule
            {
                Id = "low-memory",
                Title = "虛擬記憶體不足",
                Severity = HealthSeverity.Warning,
                Description = "Windows 判定虛擬記憶體不足。即時提醒由 GPU Guard 的虛擬記憶體警告負責。",
                Events = { { "Microsoft-Windows-Resource-Exhaustion-Detector", new[] { 2004 } } }
            },
            new HealthRule
            {
                Id = "restore-points",
                Title = "還原點被刪除",
                Severity = HealthSeverity.Info,
                Description = "還原點的儲存空間不夠，舊的還原點已被刪除或中止。需要還原點時，可在「系統保護」調高空間上限。",
                Events = { { "volsnap", new[] { 25, 35, 36 } } }
            },
            new HealthRule
            {
                Id = "iommu",
                Title = "裝置記憶體存取錯誤",
                Severity = HealthSeverity.Info,
                Description = "IOMMU 攔下某個裝置不合法的記憶體存取。單獨出現通常只需留意，若伴隨當機再查該裝置的驅動程式。",
                Events = { { "Microsoft-Windows-HAL", new[] { 15 } } }
            },
            new HealthRule
            {
                Id = "processor-limited",
                Title = "處理器被韌體降速",
                Severity = HealthSeverity.Info,
                Description = "主機板韌體限制了處理器速度，常見於過熱或供電限制。",
                Events = { { "Microsoft-Windows-Kernel-Processor-Power", new[] { 37 } } }
            }
        };

        public static HealthRule Find(string provider, int eventId)
        {
            for (int i = 0; i < All.Count; i++)
            {
                int[] ids;
                if (All[i].Events.TryGetValue(provider ?? string.Empty, out ids)
                    && Array.IndexOf(ids, eventId) >= 0)
                {
                    return All[i];
                }
            }
            return null;
        }

        // Event ids are checked in Find: Windows limits how many conditions one query can have.
        public static string CreateSelector()
        {
            return "(((" + CreateProviderCondition(false) + ") and (Level=1 or Level=2 or Level=3)) or "
                + CreateProviderCondition(true) + ")";
        }

        private static string CreateProviderCondition(bool informational)
        {
            var providers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < All.Count; i++)
            {
                if (All[i].Informational == informational)
                {
                    providers.UnionWith(All[i].Events.Keys);
                }
            }
            var conditions = new List<string>();
            foreach (string provider in providers)
            {
                conditions.Add("Provider[@Name='" + provider + "']");
            }
            return string.Join(" or ", conditions);
        }

        // Windows records every wake. Only a sleep that ended at once is a problem, and not when
        // someone pressed the power button.
        private static bool IsShortSleep(SystemEvent item)
        {
            TimeSpan slept;
            return TryGetSleepTime(item, out slept) && slept < ShortSleepLimit
                && GetValue(item, 12) != PowerButtonWake;
        }

        private static bool TryGetSleepTime(SystemEvent item, out TimeSpan slept)
        {
            DateTime start;
            DateTime end;
            bool valid = DateTime.TryParse(GetValue(item, 0), CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
                & DateTime.TryParse(GetValue(item, 1), CultureInfo.InvariantCulture, DateTimeStyles.None, out end);
            slept = valid ? end - start : TimeSpan.Zero;
            return valid && slept >= TimeSpan.Zero;
        }

        public static string FormatDetail(SystemEvent item)
        {
            string first = GetValue(item, 0);
            if (string.Equals(item.Provider, "Microsoft-Windows-WER-SystemErrorReporting",
                StringComparison.OrdinalIgnoreCase))
            {
                int end = first.IndexOf(' ');
                return "藍畫面代碼 " + (end > 0 ? first.Substring(0, end) : first);
            }
            if (string.Equals(item.Provider, "Microsoft-Windows-Resource-Exhaustion-Detector",
                StringComparison.OrdinalIgnoreCase))
            {
                // The three programs that use the most virtual memory.
                var names = new List<string>();
                for (int index = 20; index <= 34; index += 7)
                {
                    string name = GetValue(item, index);
                    if (name.Length > 0) names.Add(name);
                }
                return names.Count == 0 ? string.Empty : "用量最高：" + string.Join("、", names);
            }
            if (string.Equals(item.Provider, WakeProvider, StringComparison.OrdinalIgnoreCase))
            {
                TimeSpan slept;
                TryGetSleepTime(item, out slept);
                // The device, or the program that set a wake timer.
                string source = GetValue(item, 14).Length > 0 ? GetValue(item, 14) : GetValue(item, 18);
                return "睡了 " + (int)slept.TotalSeconds + " 秒，喚醒來源："
                    + (source.Length > 0 ? source : "不明");
            }
            if (string.Equals(item.Provider, "Tcpip", StringComparison.OrdinalIgnoreCase))
            {
                return item.EventId == 4231 ? "TCP" : item.EventId == 4266 ? "UDP" : "TCP 位址重複使用過快";
            }
            if (string.Equals(item.Provider, "Microsoft-Windows-HAL", StringComparison.OrdinalIgnoreCase))
            {
                // A PCI requester id: 8 bits bus, 5 bits device, 3 bits function. Device Manager
                // shows the same numbers as the location of the device.
                int id;
                return int.TryParse(first, out id) && id > 0 && id <= 0xFFFF
                    ? "PCI 匯流排 " + (id >> 8) + "、裝置 " + ((id >> 3) & 31) + "、功能 " + (id & 7)
                    : string.Empty;
            }

            for (int i = 0; i < item.Values.Count; i++)
            {
                Match disk = Regex.Match(item.Values[i], @"^\\Device\\Harddisk(\d+)\\", RegexOptions.IgnoreCase);
                if (disk.Success)
                {
                    return "磁碟 " + disk.Groups[1].Value;
                }
                if (Regex.IsMatch(item.Values[i], "^[A-Z]:$", RegexOptions.IgnoreCase))
                {
                    return "磁碟區 " + item.Values[i].ToUpperInvariant();
                }
            }
            return string.Empty;
        }

        private static string GetValue(SystemEvent item, int index)
        {
            return index < item.Values.Count ? (item.Values[index] ?? string.Empty).Trim() : string.Empty;
        }
    }
}