using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace GuardCenter
{
    internal sealed class HealthGuardSettings
    {
        public bool Enabled = true;
        public bool NotifyProblems = true;
    }

    internal sealed class HealthNote
    {
        public DateTime Time { get; set; }
        public string RuleId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    internal sealed class HealthState
    {
        internal const int MaximumNotes = 200;

        public DateTime LastSeen { get; set; } = DateTime.MinValue;
        public List<HealthNote> Notes { get; set; } = new List<HealthNote>();

        public static HealthState Load(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    HealthState loaded = JsonSerializer.Deserialize<HealthState>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        loaded.Notes = loaded.Notes ?? new List<HealthNote>();
                        loaded.Notes.RemoveAll(delegate(HealthNote note) { return note == null; });
                        return loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Health Guard", "Reading saved details failed: " + ex.Message);
            }
            return new HealthState();
        }

        public void Save(string path)
        {
            if (Notes.Count > MaximumNotes)
            {
                Notes.RemoveRange(0, Notes.Count - MaximumNotes);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
    }

    internal sealed class HealthOccurrence
    {
        public DateTime Time;
        public string Detail = string.Empty;
    }

    internal sealed class HealthProblem
    {
        public HealthRule Rule;
        // Newest first.
        public List<HealthOccurrence> Occurrences = new List<HealthOccurrence>();
    }

    // Shows the problems that Windows writes to the System log, where nobody looks. It waits for
    // events and has no timer.
    internal sealed class HealthGuardModule : IDisposable
    {
        internal static readonly TimeSpan HistoryAge = TimeSpan.FromDays(60);
        internal static readonly TimeSpan NotificationCooldown = TimeSpan.FromHours(12);
        // Windows also logs a port problem when most ports are free, which does not affect programs.
        internal const double PortNotificationPercent = 50;
        private static readonly TimeSpan RestartRecordWindow = TimeSpan.FromMinutes(2);
        private const int MaximumEvents = 2000;

        private readonly object sync = new object();
        private readonly HealthGuardSettings settings;
        private readonly ISystemEventSource eventSource;
        private readonly IPortUsageReader portReader;
        private readonly string statePath;
        private readonly List<SystemEvent> events = new List<SystemEvent>();
        private readonly HashSet<long> recordIds = new HashSet<long>();
        private readonly Dictionary<string, DateTime> lastNotifications =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private HealthState state = new HealthState();
        private bool running;
        private bool disposed;
        private string startError = string.Empty;

        public event EventHandler StatusChanged;
        public event EventHandler<GuardNotificationEventArgs> NotificationRequested;

        public HealthGuardModule(HealthGuardSettings settings)
            : this(settings, new WindowsSystemEventSource("Health Guard", HealthRules.CreateSelector()),
                new WindowsPortUsageReader(), Path.Combine(AppPaths.SharedRoot, "health-guard.json"))
        {
        }

        internal HealthGuardModule(HealthGuardSettings settings, ISystemEventSource eventSource,
            IPortUsageReader portReader, string statePath)
        {
            this.settings = settings;
            this.eventSource = eventSource;
            this.portReader = portReader;
            this.statePath = statePath;
        }

        public string StatusText
        {
            get
            {
                if (!settings.Enabled)
                {
                    return "Health Guard 已關閉。";
                }
                if (startError.Length > 0)
                {
                    return "Health Guard 無法讀取系統事件：" + startError;
                }
                int count = GetProblems().Count;
                return "Health Guard 監看中，近 " + (int)HistoryAge.TotalDays + " 天"
                    + (count == 0 ? "沒有發現問題。" : "有 " + count + " 種問題。");
            }
        }

        // Reading the event log can take a moment, so it stays off the UI thread.
        public Task StartAsync()
        {
            return Task.Run(new Action(Start));
        }

        internal void Start()
        {
            lock (sync)
            {
                if (disposed || running || !settings.Enabled)
                {
                    return;
                }
                running = true;
                state = HealthState.Load(statePath);
            }

            try
            {
                DateTime lastSeen = state.LastSeen;
                // Subscribe first: record IDs remove the overlap with the history below.
                eventSource.Start(OnEvent);
                List<SystemEvent> history = eventSource.ReadSince(HistoryAge);
                var missed = new List<SystemEvent>();
                lock (sync)
                {
                    for (int i = 0; i < history.Count; i++)
                    {
                        HealthRule rule = AddEventNoLock(history[i]);
                        if (rule != null && rule.NotifyAfterRestart && lastSeen != DateTime.MinValue
                            && history[i].Time > lastSeen)
                        {
                            missed.Add(history[i]);
                        }
                    }
                }
                startError = string.Empty;
                RememberSeen();
                NotifyMissed(missed);
            }
            catch (Exception ex)
            {
                startError = ex.Message;
                AppLog.Write("Health Guard", "Reading system events failed: " + ex);
            }
            RaiseStatusChanged();
        }

        public void Stop()
        {
            lock (sync)
            {
                if (!running)
                {
                    return;
                }
                running = false;
            }
            eventSource.Stop();
            RaiseStatusChanged();
        }

        public void ApplySettings()
        {
            if (settings.Enabled)
            {
                StartAsync();
            }
            else
            {
                Stop();
            }
        }

        public PortUsage CapturePortUsage()
        {
            return portReader.Capture();
        }

        // The most serious problems first, then the most recent.
        public List<HealthProblem> GetProblems()
        {
            var result = new List<HealthProblem>();
            lock (sync)
            {
                DateTime oldest = DateTime.Now - HistoryAge;
                for (int i = 0; i < events.Count; i++)
                {
                    SystemEvent item = events[i];
                    if (item.Time < oldest)
                    {
                        continue;
                    }
                    HealthRule rule = HealthRules.Find(item.Provider, item.EventId);
                    HealthProblem problem = result.Find(delegate(HealthProblem candidate)
                    {
                        return ReferenceEquals(candidate.Rule, rule);
                    });
                    if (problem == null)
                    {
                        problem = new HealthProblem { Rule = rule };
                        result.Add(problem);
                    }
                    problem.Occurrences.Add(new HealthOccurrence
                    {
                        Time = item.Time,
                        Detail = CreateDetailNoLock(item, rule)
                    });
                }
            }

            for (int i = 0; i < result.Count; i++)
            {
                result[i].Occurrences.Sort(delegate(HealthOccurrence left, HealthOccurrence right)
                {
                    return right.Time.CompareTo(left.Time);
                });
                if (result[i].Rule.Id == HealthRules.UnexpectedRestart)
                {
                    MergeRestartRecords(result[i].Occurrences);
                }
            }
            result.Sort(delegate(HealthProblem left, HealthProblem right)
            {
                int bySeverity = right.Rule.Severity.CompareTo(left.Rule.Severity);
                return bySeverity != 0 ? bySeverity
                    : right.Occurrences[0].Time.CompareTo(left.Occurrences[0].Time);
            });
            return result;
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }
                disposed = true;
                running = false;
            }
            eventSource.Dispose();
        }

        // Windows writes one event for the restart and another for the blue screen that caused it.
        private static void MergeRestartRecords(List<HealthOccurrence> occurrences)
        {
            for (int i = occurrences.Count - 1; i > 0; i--)
            {
                HealthOccurrence older = occurrences[i];
                HealthOccurrence newer = occurrences[i - 1];
                if (newer.Time - older.Time <= RestartRecordWindow
                    && (older.Detail.Length == 0 || newer.Detail.Length == 0))
                {
                    newer.Detail = newer.Detail.Length > 0 ? newer.Detail : older.Detail;
                    newer.Time = older.Time;
                    occurrences.RemoveAt(i);
                }
            }
        }

        private string CreateDetailNoLock(SystemEvent item, HealthRule rule)
        {
            string detail = HealthRules.FormatDetail(item);
            for (int i = 0; i < state.Notes.Count; i++)
            {
                HealthNote note = state.Notes[i];
                if (note.Time == item.Time && string.Equals(note.RuleId, rule.Id, StringComparison.Ordinal))
                {
                    return detail + (detail.Length > 0 ? "，" : string.Empty) + "當時用量 " + note.Text;
                }
            }
            return detail;
        }

        private HealthRule AddEventNoLock(SystemEvent item)
        {
            HealthRule rule = HealthRules.Find(item.Provider, item.EventId);
            if (rule == null || (rule.Applies != null && !rule.Applies(item)) || !recordIds.Add(item.RecordId))
            {
                return null;
            }
            events.Add(item);
            if (events.Count > MaximumEvents)
            {
                events.RemoveRange(0, MaximumEvents / 5);
            }
            return rule;
        }

        private int CountLastDayNoLock(HealthRule rule, DateTime end)
        {
            int count = 0;
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].Time <= end && end - events[i].Time < TimeSpan.FromDays(1)
                    && ReferenceEquals(HealthRules.Find(events[i].Provider, events[i].EventId), rule))
                {
                    count++;
                }
            }
            return count;
        }

        private void OnEvent(SystemEvent item)
        {
            HealthRule rule;
            bool notify;
            lock (sync)
            {
                if (disposed || !running)
                {
                    return;
                }
                rule = AddEventNoLock(item);
                notify = rule != null && rule.Notify && CountLastDayNoLock(rule, item.Time) >= rule.NotifyAfter;
            }
            if (rule == null)
            {
                return;
            }

            string detail = HealthRules.FormatDetail(item);
            AppLog.WriteRepeating("Health Guard", rule.Id + ":" + item.EventId, rule.Title + " (" + item.Provider
                + " " + item.EventId + ")" + (detail.Length > 0 ? " " + detail : string.Empty));
            if (rule.Id == HealthRules.NetworkPorts)
            {
                // Runs on the event thread: the reading is only useful while the problem lasts.
                RecordPortUsage(item, rule);
            }
            else
            {
                RememberSeen();
                if (notify)
                {
                    Notify(rule, detail);
                }
            }
            RaiseStatusChanged();
        }

        private void RecordPortUsage(SystemEvent item, HealthRule rule)
        {
            PortUsage usage = portReader.Capture();
            lock (sync)
            {
                state.Notes.Add(new HealthNote { Time = item.Time, RuleId = rule.Id, Text = usage.ToString() });
            }
            RememberSeen();
            AppLog.WriteRepeating("Health Guard", "port-usage", "Ports in use: " + usage);
            if (usage.Percent >= PortNotificationPercent)
            {
                Notify(rule, usage.ToString());
            }
        }

        private void NotifyMissed(List<SystemEvent> missed)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < missed.Count; i++)
            {
                HealthRule rule = HealthRules.Find(missed[i].Provider, missed[i].EventId);
                if (!done.Add(rule.Id))
                {
                    continue;
                }
                // A blue screen writes two events, and only one of them has the code.
                string detail = string.Empty;
                for (int j = i; j < missed.Count && detail.Length == 0; j++)
                {
                    if (ReferenceEquals(HealthRules.Find(missed[j].Provider, missed[j].EventId), rule))
                    {
                        detail = HealthRules.FormatDetail(missed[j]);
                    }
                }
                Notify(rule, missed[i].Time.ToString("MM-dd HH:mm") + (detail.Length > 0 ? "，" + detail : string.Empty));
            }
        }

        private void Notify(HealthRule rule, string detail)
        {
            lock (sync)
            {
                DateTime last;
                DateTime now = DateTime.Now;
                if (disposed || !settings.NotifyProblems || (lastNotifications.TryGetValue(rule.Id, out last)
                    && now >= last && now - last < NotificationCooldown))
                {
                    return;
                }
                lastNotifications[rule.Id] = now;
            }

            EventHandler<GuardNotificationEventArgs> handler = NotificationRequested;
            if (handler != null)
            {
                handler(this, new GuardNotificationEventArgs(rule.Title,
                    (detail.Length > 0 ? detail + "。" : string.Empty) + "點這裡看說明。"));
            }
        }

        private void RememberSeen()
        {
            try
            {
                lock (sync)
                {
                    state.LastSeen = DateTime.Now;
                    state.Save(statePath);
                }
            }
            catch (Exception ex)
            {
                AppLog.WriteRepeating("Health Guard", "save", "Saving details failed: " + ex.Message);
            }
        }

        private void RaiseStatusChanged()
        {
            EventHandler handler = StatusChanged;
            if (handler != null && !disposed)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }
}