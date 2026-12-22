using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace GuardCenter
{
    internal sealed class GuardNotificationEventArgs : EventArgs
    {
        public GuardNotificationEventArgs(string title, string message)
        {
            Title = title;
            Message = message;
        }

        public string Title { get; private set; }
        public string Message { get; private set; }
    }

    internal sealed class SystemEvent
    {
        public long RecordId;
        public DateTime Time;
        public string Provider = string.Empty;
        public int EventId;
        public List<string> Values = new List<string>();
    }

    internal interface ISystemEventSource : IDisposable
    {
        List<SystemEvent> ReadSince(TimeSpan age);
        void Start(Action<SystemEvent> received);
        void Stop();
    }

    // Windows calls back when a matching event is written, so waiting for events costs no CPU time.
    internal sealed class WindowsSystemEventSource : ISystemEventSource
    {
        private readonly string area;
        private readonly string selector;
        private readonly bool replayExistingEvents;
        private EventLogWatcher watcher;

        // The selector is the condition inside *[System[...]].
        public WindowsSystemEventSource(string area, string selector, bool replayExistingEvents = false)
        {
            this.area = area;
            this.selector = selector;
            this.replayExistingEvents = replayExistingEvents;
        }

        public List<SystemEvent> ReadSince(TimeSpan age)
        {
            string milliseconds = ((long)age.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            var query = new EventLogQuery("System", PathType.LogName, "*[System[" + selector
                + " and TimeCreated[timediff(@SystemTime) <= " + milliseconds + "]]]");
            var result = new List<SystemEvent>();
            using (var reader = new EventLogReader(query))
            {
                for (EventRecord record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
                {
                    using (record)
                    {
                        result.Add(Convert(record));
                    }
                }
            }
            return result;
        }

        public void Start(Action<SystemEvent> received)
        {
            Stop();
            var query = new EventLogQuery("System", PathType.LogName, "*[System[" + selector + "]]");
            watcher = new EventLogWatcher(query, null, replayExistingEvents);
            watcher.EventRecordWritten += delegate(object sender, EventRecordWrittenEventArgs e)
            {
                try
                {
                    if (e.EventRecord == null)
                    {
                        AppLog.WriteRepeating(area, "watcher",
                            "Event subscription reported: " + e.EventException);
                        return;
                    }
                    using (e.EventRecord)
                    {
                        received(Convert(e.EventRecord));
                    }
                }
                catch (Exception ex)
                {
                    AppLog.WriteRepeating(area, "watcher-callback", "Handling an event failed: " + ex);
                }
            };
            watcher.Enabled = true;
        }

        public void Stop()
        {
            if (watcher != null)
            {
                watcher.Dispose();
                watcher = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private static SystemEvent Convert(EventRecord record)
        {
            var result = new SystemEvent
            {
                RecordId = record.RecordId ?? 0,
                Time = record.TimeCreated ?? DateTime.Now,
                Provider = record.ProviderName ?? string.Empty,
                EventId = record.Id
            };
            foreach (EventProperty property in record.Properties)
            {
                result.Values.Add(System.Convert.ToString(property.Value, CultureInfo.InvariantCulture)
                    ?? string.Empty);
            }
            return result;
        }
    }
}