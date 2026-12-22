using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GuardCenter
{
    internal sealed class GpuGuardSettings
    {
        public bool Enabled = true;
        public bool NotifyDriverEvents = true;
        public bool WarnHighCommit = true;
        // Windows grows a system-managed page file at 90 percent, so 95 means it cannot keep up.
        public int CommitWarningPercent = 95;
        // Games and training runs often fill video memory on purpose.
        public bool WarnHighVram;
        public int VramWarningPercent = 95;
    }

    internal sealed class GpuGuardNotificationEventArgs : EventArgs
    {
        public GpuGuardNotificationEventArgs(string title, string message)
        {
            Title = title;
            Message = message;
        }

        public string Title { get; private set; }
        public string Message { get; private set; }
    }

    // Warns after two consecutive high samples, then stays quiet until usage has dropped and the
    // cooldown has passed.
    internal sealed class SustainedUsageWarning
    {
        internal const int RearmMarginPercent = 5;
        internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

        private int consecutive;
        private bool armed = true;
        private DateTime lastWarning = DateTime.MinValue;

        public bool Update(double percent, int threshold, DateTime now)
        {
            if (percent < threshold)
            {
                consecutive = 0;
                if (percent < threshold - RearmMarginPercent)
                {
                    armed = true;
                }
                return false;
            }

            consecutive++;
            if (consecutive < 2 || !armed || now - lastWarning < Cooldown)
            {
                return false;
            }

            armed = false;
            lastWarning = now;
            return true;
        }
    }

    internal sealed class GpuGuardModule : IDisposable
    {
        internal static readonly TimeSpan HistoryAge = TimeSpan.FromDays(60);
        private static readonly TimeSpan LiveEventAge = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan RecentAppAge = TimeSpan.FromMinutes(2);
        private const int SampleIntervalMilliseconds = 15000;
        private const int MaximumEvents = 5000;

        private readonly object sync = new object();
        private readonly GpuGuardSettings settings;
        private readonly IGpuEventSource eventSource;
        private readonly IGpuTelemetry telemetry;
        private readonly string contextPath;
        private readonly int notificationDelayMilliseconds;
        private readonly List<GpuDriverEvent> events = new List<GpuDriverEvent>();
        private readonly HashSet<long> recordIds = new HashSet<long>();
        private readonly List<KeyValuePair<DateTime, string>> recentApps =
            new List<KeyValuePair<DateTime, string>>();
        private readonly SustainedUsageWarning commitWarning = new SustainedUsageWarning();
        private readonly SustainedUsageWarning vramWarning = new SustainedUsageWarning();
        private readonly Timer sampleTimer;
        private readonly Timer notificationTimer;
        private List<GpuIncidentContext> contexts = new List<GpuIncidentContext>();
        private List<GpuIncident> incidents;
        private DateTime lastLiveEvent = DateTime.MinValue;
        private DateTime notifiedIncident = DateTime.MinValue;
        private bool notifiedReset;
        private bool notificationPending;
        private bool running;
        private bool disposed;
        private int sampling;
        private string startError = string.Empty;

        public event EventHandler StatusChanged;
        public event EventHandler<GpuGuardNotificationEventArgs> NotificationRequested;

        public GpuGuardModule(GpuGuardSettings settings)
            : this(settings, new WindowsGpuEventSource(), new WindowsGpuTelemetry(),
                Path.Combine(AppPaths.SharedRoot, "gpu-incidents.json"), 8000)
        {
        }

        internal GpuGuardModule(GpuGuardSettings settings, IGpuEventSource eventSource,
            IGpuTelemetry telemetry, string contextPath, int notificationDelayMilliseconds)
        {
            this.settings = settings;
            this.eventSource = eventSource;
            this.telemetry = telemetry;
            this.contextPath = contextPath;
            this.notificationDelayMilliseconds = notificationDelayMilliseconds;
            sampleTimer = new Timer(delegate { Sample(); }, null, Timeout.Infinite, Timeout.Infinite);
            notificationTimer = new Timer(delegate { NotifyLatestIncident(); }, null,
                Timeout.Infinite, Timeout.Infinite);
        }

        public string StatusText
        {
            get
            {
                if (!settings.Enabled)
                {
                    return "GPU Guard 已關閉。";
                }
                if (startError.Length > 0)
                {
                    return "GPU Guard 無法讀取系統事件：" + startError;
                }

                int resets = 0;
                int errors = 0;
                foreach (GpuIncident incident in GetIncidents())
                {
                    if (incident.IsReset) resets++;
                    else errors++;
                }
                return "GPU Guard 監看中，近 " + (int)HistoryAge.TotalDays + " 天驅動重置 " + resets
                    + " 次、其他驅動錯誤 " + errors + " 次。";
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
                contexts = GpuIncidentContextStore.Load(contextPath);
                incidents = null;
            }

            try
            {
                // Subscribe first: record IDs remove the overlap with the history below.
                eventSource.Start(OnDriverEvent);
                List<GpuDriverEvent> history = eventSource.ReadSince(HistoryAge);
                lock (sync)
                {
                    for (int i = 0; i < history.Count; i++)
                    {
                        AddEventNoLock(history[i]);
                    }
                }
                startError = string.Empty;
            }
            catch (Exception ex)
            {
                startError = ex.Message;
                AppLog.Write("GPU Guard", "Reading driver events failed: " + ex);
            }

            lock (sync)
            {
                if (running && !disposed)
                {
                    sampleTimer.Change(0, SampleIntervalMilliseconds);
                }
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
                sampleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                notificationTimer.Change(Timeout.Infinite, Timeout.Infinite);
                notificationPending = false;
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

        public GpuSnapshot CaptureSnapshot()
        {
            return telemetry.Capture(true);
        }

        // Newest first.
        public List<GpuIncident> GetIncidents()
        {
            lock (sync)
            {
                if (incidents == null)
                {
                    incidents = GpuIncidentBuilder.Build(events, contexts);
                }
                return new List<GpuIncident>(incidents);
            }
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
            sampleTimer.Dispose();
            notificationTimer.Dispose();
            eventSource.Dispose();
        }

        private bool AddEventNoLock(GpuDriverEvent item)
        {
            if (!recordIds.Add(item.RecordId))
            {
                return false;
            }

            events.Add(item);
            if (events.Count > MaximumEvents)
            {
                events.RemoveRange(0, MaximumEvents / 5);
            }
            incidents = null;
            return true;
        }

        private void OnDriverEvent(GpuDriverEvent item)
        {
            bool firstOfIncident;
            lock (sync)
            {
                if (disposed || !running || !AddEventNoLock(item))
                {
                    return;
                }
                if (DateTime.Now - item.Time > LiveEventAge)
                {
                    return;
                }

                firstOfIncident = item.Time - lastLiveEvent > GpuIncidentBuilder.GroupingGap;
                if (item.Time > lastLiveEvent)
                {
                    lastLiveEvent = item.Time;
                }
                if (!notificationPending)
                {
                    notificationPending = true;
                    notificationTimer.Change(notificationDelayMilliseconds, Timeout.Infinite);
                }
            }

            AppLog.WriteRepeating("GPU Guard", "event:" + item.EventId + ":" + item.Message,
                "Driver event " + item.EventId + ": " + item.Message);
            if (firstOfIncident)
            {
                Task.Run(delegate { CaptureContext(item.Time); });
            }
        }

        private void CaptureContext(DateTime incidentStart)
        {
            try
            {
                // Taken before the slower readings: a game often closes right after a reset.
                string foreground = telemetry.GetForegroundApp();
                GpuSnapshot snapshot = telemetry.Capture(true);
                lock (sync)
                {
                    contexts.Add(new GpuIncidentContext
                    {
                        Time = incidentStart,
                        ForegroundApp = foreground,
                        RecentApps = GetRecentAppsNoLock(incidentStart, foreground),
                        VramUsedBytes = snapshot.VramUsedBytes,
                        VramTotalBytes = snapshot.VramTotalBytes,
                        TemperatureCelsius = snapshot.TemperatureCelsius,
                        PowerWatts = snapshot.PowerWatts,
                        Commit = snapshot.Commit,
                        TopProcesses = snapshot.TopProcesses
                    });
                    incidents = null;
                    GpuIncidentContextStore.Save(contextPath, contexts);
                }
                RaiseStatusChanged();
            }
            catch (Exception ex)
            {
                AppLog.Write("GPU Guard", "Recording the incident details failed: " + ex);
            }
        }

        private List<string> GetRecentAppsNoLock(DateTime time, string foreground)
        {
            var result = new List<string>();
            for (int i = recentApps.Count - 1; i >= 0; i--)
            {
                string name = recentApps[i].Value;
                if (time - recentApps[i].Key <= RecentAppAge && !result.Contains(name)
                    && !string.Equals(name, foreground, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(name);
                }
            }
            return result;
        }

        private void NotifyLatestIncident()
        {
            GpuIncident incident;
            lock (sync)
            {
                notificationPending = false;
                if (disposed || !running)
                {
                    return;
                }
                incidents = GpuIncidentBuilder.Build(events, contexts);
                incident = incidents.Count == 0 ? null : incidents[0];
                // Notify once per incident, and again only if an error grows into a reset.
                if (incident == null || (incident.Start == notifiedIncident
                    && (notifiedReset || !incident.IsReset)))
                {
                    return;
                }
                notifiedIncident = incident.Start;
                notifiedReset = incident.IsReset;
            }

            RaiseStatusChanged();
            if (settings.NotifyDriverEvents)
            {
                string app = incident.Context == null ? string.Empty : incident.Context.ForegroundApp;
                RaiseNotification(incident.IsReset ? "顯示卡驅動剛才重置" : "顯示卡驅動回報錯誤",
                    incident.Start.ToString("HH:mm:ss") + " 起共 " + incident.EventCount + " 筆事件。"
                    + (app.Length > 0 ? "當時前景程式：" + app + "。" : string.Empty) + "點這裡看詳情。");
            }
        }

        internal void Sample()
        {
            if (Interlocked.Exchange(ref sampling, 1) != 0)
            {
                return;
            }

            try
            {
                if (disposed || !settings.Enabled)
                {
                    return;
                }

                DateTime now = DateTime.Now;
                string app = telemetry.GetForegroundApp();
                lock (sync)
                {
                    recentApps.RemoveAll(delegate(KeyValuePair<DateTime, string> item)
                    {
                        return now - item.Key > RecentAppAge;
                    });
                    if (app.Length > 0)
                    {
                        recentApps.Add(new KeyValuePair<DateTime, string>(now, app));
                    }
                }

                if (settings.WarnHighCommit)
                {
                    MemoryCommit commit = telemetry.ReadCommit();
                    if (commitWarning.Update(commit.Percent, settings.CommitWarningPercent, now))
                    {
                        RaiseNotification("虛擬記憶體快用完了", "已使用 " + FormatBytes(commit.UsedBytes) + " / "
                            + FormatBytes(commit.LimitBytes) + "（" + commit.Percent.ToString("0") + "%）。用量最高："
                            + FormatProcesses(telemetry.GetTopCommitProcesses(3)) + "。");
                    }
                }

                if (settings.WarnHighVram)
                {
                    GpuSnapshot snapshot = telemetry.Capture(false);
                    if (snapshot.VramPercent.HasValue && vramWarning.Update(snapshot.VramPercent.Value,
                        settings.VramWarningPercent, now))
                    {
                        RaiseNotification("顯示卡記憶體快滿了", "已使用 " + FormatBytes(snapshot.VramUsedBytes.Value)
                            + " / " + FormatBytes(snapshot.VramTotalBytes) + "。用量最高："
                            + FormatProcesses(snapshot.TopProcesses) + "。");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.WriteRepeating("GPU Guard", "sample:" + ex.Message, "Periodic check failed: " + ex);
            }
            finally
            {
                Interlocked.Exchange(ref sampling, 0);
            }
        }

        internal static string FormatBytes(long bytes)
        {
            const double Gigabyte = 1024.0 * 1024 * 1024;
            return bytes >= Gigabyte / 10
                ? (bytes / Gigabyte).ToString("0.0") + " GB"
                : (bytes / (1024.0 * 1024)).ToString("0") + " MB";
        }

        internal static string FormatProcesses(IList<GpuProcessUsage> processes)
        {
            var parts = new List<string>();
            for (int i = 0; i < processes.Count; i++)
            {
                parts.Add(processes[i].Name + " " + FormatBytes(processes[i].Bytes));
            }
            return parts.Count == 0 ? "無資料" : string.Join("、", parts);
        }

        private void RaiseNotification(string title, string message)
        {
            AppLog.Write("GPU Guard", title + " " + message);
            EventHandler<GpuGuardNotificationEventArgs> handler = NotificationRequested;
            if (handler != null)
            {
                handler(this, new GpuGuardNotificationEventArgs(title, message));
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
