using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GuardCenter
{
    internal sealed class GpuDriverEvent
    {
        public long RecordId;
        public DateTime Time;
        public string Provider = string.Empty;
        public int EventId;
        public string Message = string.Empty;

        public bool IsReset
        {
            get
            {
                return string.Equals(Provider, WindowsGpuEventSource.DisplayProvider,
                        StringComparison.OrdinalIgnoreCase)
                    || Message.IndexOf("TDR occurred", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
    }

    // What was running when an incident started. Windows keeps the driver events themselves.
    internal sealed class GpuIncidentContext
    {
        public DateTime Time { get; set; }
        public string ForegroundApp { get; set; } = string.Empty;
        public List<string> RecentApps { get; set; } = new List<string>();
        public long? VramUsedBytes { get; set; }
        public long VramTotalBytes { get; set; }
        public int? TemperatureCelsius { get; set; }
        public double? PowerWatts { get; set; }
        public MemoryCommit Commit { get; set; } = new MemoryCommit();
        public List<GpuProcessUsage> TopProcesses { get; set; } = new List<GpuProcessUsage>();
    }

    internal sealed class GpuIncident
    {
        public DateTime Start;
        public DateTime End;
        public int EventCount;
        public bool IsReset;
        public List<string> Messages = new List<string>();
        public GpuIncidentContext Context;
    }

    internal static class GpuIncidentBuilder
    {
        // One GPU fault writes a burst of events over several seconds.
        internal static readonly TimeSpan GroupingGap = TimeSpan.FromSeconds(60);
        private const int MaximumMessages = 6;

        public static List<GpuIncident> Build(IEnumerable<GpuDriverEvent> events,
            IList<GpuIncidentContext> contexts)
        {
            var ordered = new List<GpuDriverEvent>(events);
            ordered.Sort(delegate(GpuDriverEvent left, GpuDriverEvent right)
            {
                int byTime = left.Time.CompareTo(right.Time);
                return byTime != 0 ? byTime : left.RecordId.CompareTo(right.RecordId);
            });

            var result = new List<GpuIncident>();
            GpuIncident current = null;
            for (int i = 0; i < ordered.Count; i++)
            {
                GpuDriverEvent item = ordered[i];
                if (current == null || item.Time - current.End > GroupingGap)
                {
                    current = new GpuIncident { Start = item.Time };
                    result.Add(current);
                }

                current.End = item.Time;
                current.EventCount++;
                current.IsReset |= item.IsReset;
                if (item.Message.Length > 0 && current.Messages.Count < MaximumMessages
                    && !current.Messages.Contains(item.Message))
                {
                    current.Messages.Add(item.Message);
                }
            }

            for (int i = 0; contexts != null && i < contexts.Count; i++)
            {
                for (int j = 0; j < result.Count; j++)
                {
                    if (contexts[i].Time >= result[j].Start && contexts[i].Time <= result[j].End
                        && result[j].Context == null)
                    {
                        result[j].Context = contexts[i];
                        break;
                    }
                }
            }

            result.Reverse();
            return result;
        }
    }

    internal static class GpuIncidentContextStore
    {
        internal const int MaximumEntries = 200;

        public static List<GpuIncidentContext> Load(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    List<GpuIncidentContext> loaded = JsonSerializer.Deserialize<List<GpuIncidentContext>>(
                        File.ReadAllText(path));
                    if (loaded != null)
                    {
                        loaded.RemoveAll(delegate(GpuIncidentContext item) { return item == null; });
                        return loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("GPU Guard", "Reading saved incident details failed: " + ex.Message);
            }
            return new List<GpuIncidentContext>();
        }

        public static void Save(string path, IList<GpuIncidentContext> contexts)
        {
            var kept = new List<GpuIncidentContext>(contexts);
            if (kept.Count > MaximumEntries)
            {
                kept.RemoveRange(0, kept.Count - MaximumEntries);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(kept,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
    }

    internal interface IGpuEventSource : IDisposable
    {
        List<GpuDriverEvent> ReadSince(TimeSpan age);
        void Start(Action<GpuDriverEvent> received);
        void Stop();
    }

    internal sealed class WindowsGpuEventSource : IGpuEventSource
    {
        internal const string NvidiaProvider = "nvlddmkm";
        internal const string DisplayProvider = "Display";
        private const string Selector = "((Provider[@Name='" + NvidiaProvider
            + "'] and (Level=1 or Level=2 or Level=3)) or (Provider[@Name='" + DisplayProvider
            + "'] and EventID=4101))";

        private readonly WindowsSystemEventSource source;

        public WindowsGpuEventSource()
            : this(false)
        {
        }

        internal WindowsGpuEventSource(bool replayExistingEvents)
        {
            source = new WindowsSystemEventSource("GPU Guard", Selector, replayExistingEvents);
        }

        public List<GpuDriverEvent> ReadSince(TimeSpan age)
        {
            return source.ReadSince(age).ConvertAll(new Converter<SystemEvent, GpuDriverEvent>(Convert));
        }

        public void Start(Action<GpuDriverEvent> received)
        {
            source.Start(delegate(SystemEvent item) { received(Convert(item)); });
        }

        public void Stop()
        {
            source.Stop();
        }

        public void Dispose()
        {
            source.Dispose();
        }

        private static GpuDriverEvent Convert(SystemEvent item)
        {
            return new GpuDriverEvent
            {
                RecordId = item.RecordId,
                Time = item.Time,
                Provider = item.Provider,
                EventId = item.EventId,
                Message = FormatMessage(item.Provider, item.Values)
            };
        }
        internal static string FormatMessage(string provider, IList<string> values)
        {
            var parts = new List<string>();
            for (int i = 0; i < values.Count; i++)
            {
                string value = (values[i] ?? string.Empty).Trim();
                if (value.Length > 0 && !value.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)
                    && !value.StartsWith("System.Byte[]", StringComparison.Ordinal))
                {
                    parts.Add(value);
                }
            }

            string text = string.Join(" | ", parts);
            return string.Equals(provider, DisplayProvider, StringComparison.OrdinalIgnoreCase)
                ? "Display driver " + text + " stopped responding and has recovered"
                : text;
        }
    }
}
