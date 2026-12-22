using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace GuardCenter.Tests
{
    internal static partial class Program
    {
        private static void RunHealthGuardTests()
        {
            Run("Health Guard rules match each event once", HealthRulesAreConsistent);
            Run("Health Guard explains the details of an event", HealthDetailsAreReadable);
            Run("Health Guard groups problems by severity", HealthProblemsAreGrouped);
            Run("Health Guard notifies once per problem type", HealthGuardNotifiesOnce);
            Run("Health Guard reports only new crashes after a restart", HealthGuardReportsMissedCrash);
            Run("Health Guard reports ports only when many are in use", HealthGuardChecksPortUse);
            Run("Health Guard reports a computer that cannot stay asleep", HealthGuardReportsShortSleeps);
            Run("Health Guard settings persist", HealthGuardSettingsPersist);
            Run("Codex lookup repeats only when its processes change", CodexLookupRunsOnlyAfterChanges);
            Run("a failed authorization is retried less and less often", AuthorizationRetryBacksOff);
        }

        private static SystemEvent CreateSystemEvent(long id, DateTime time, string provider, int eventId,
            params string[] values)
        {
            return new SystemEvent
            {
                RecordId = id,
                Time = time,
                Provider = provider,
                EventId = eventId,
                Values = new List<string>(values)
            };
        }

        private sealed class FakeSystemEventSource : ISystemEventSource
        {
            public List<SystemEvent> History = new List<SystemEvent>();
            public Action<SystemEvent> Received;

            public List<SystemEvent> ReadSince(TimeSpan age)
            {
                return new List<SystemEvent>(History);
            }

            public void Start(Action<SystemEvent> received)
            {
                Received = received;
            }

            public void Stop()
            {
                Received = null;
            }

            public void Dispose()
            {
                Stop();
            }
        }

        private sealed class FakePortUsageReader : IPortUsageReader
        {
            public int Used = 300;

            public PortUsage Capture()
            {
                return new PortUsage
                {
                    TcpUsed = Used,
                    TcpLimit = 16384,
                    UdpUsed = 20,
                    UdpLimit = 16384,
                    Top = new List<ProcessPortUsage> { new ProcessPortUsage { Name = "leaky", Ports = Used } }
                };
            }
        }

        private static void WithHealthGuard(FakeSystemEventSource source, FakePortUsageReader ports,
            HealthGuardSettings settings, string path, Action<HealthGuardModule, List<string>> test)
        {
            var notifications = new List<string>();
            using (var module = new HealthGuardModule(settings, source, ports, path))
            {
                module.NotificationRequested += delegate(object sender, GuardNotificationEventArgs e)
                {
                    notifications.Add(e.Title + "|" + e.Message);
                };
                module.Start();
                test(module, notifications);
            }
        }

        private static void HealthRulesAreConsistent()
        {
            var ids = new HashSet<string>();
            var events = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (HealthRule rule in HealthRules.All)
            {
                AssertTrue(ids.Add(rule.Id), "rule id " + rule.Id + " is unique");
                foreach (KeyValuePair<string, int[]> pair in rule.Events)
                {
                    foreach (int id in pair.Value)
                    {
                        AssertTrue(events.Add(pair.Key + " " + id), pair.Key + " " + id + " belongs to one rule");
                        AssertTrue(ReferenceEquals(rule, HealthRules.Find(pair.Key, id)), "the rule is found");
                    }
                }
            }
            AssertTrue(HealthRules.Find("disk", 157) == null, "removing a disk is not a problem");
            AssertTrue(HealthRules.Find("volsnap", 33) == null, "normal restore point cleanup is not a problem");
            // Windows rejects a query with too many conditions, so the real one is run here.
            using (var source = new WindowsSystemEventSource("Health Guard", HealthRules.CreateSelector()))
            {
                source.ReadSince(TimeSpan.FromMinutes(1));
                source.Start(delegate { });
            }
        }

        private static void HealthDetailsAreReadable()
        {
            DateTime now = DateTime.Now;
            AssertEqual("藍畫面代碼 0x00000034", HealthRules.FormatDetail(CreateSystemEvent(1, now,
                "Microsoft-Windows-WER-SystemErrorReporting", 1001,
                "0x00000034 (0x1, 0x2, 0x3, 0x4)", @"C:\WINDOWS\Minidump\a.dmp", "id")), "bugcheck code");
            AssertEqual("磁碟 1", HealthRules.FormatDetail(CreateSystemEvent(1, now, "disk", 153,
                @"\Device\Harddisk1\DR2", "0x72820", "1", @"\Device\000000e0")), "disk number");
            AssertEqual("磁碟區 C:", HealthRules.FormatDetail(CreateSystemEvent(1, now, "volsnap", 36,
                @"\Device\HarddiskVolumeShadowCopy16", "C:", "00000000", "164")), "volume letter");
            AssertEqual("PCI 匯流排 120、裝置 0、功能 0", HealthRules.FormatDetail(CreateSystemEvent(1, now,
                "Microsoft-Windows-HAL", 15, "30720", "27098616832", "6", "0")), "PCI location");
            AssertEqual("UDP", HealthRules.FormatDetail(CreateSystemEvent(1, now, "Tcpip", 4266, "")), "protocol");
            var memory = new string[40];
            for (int i = 0; i < memory.Length; i++) memory[i] = "value" + i;
            memory[20] = "a.exe";
            memory[27] = "b.exe";
            memory[34] = "c.exe";
            AssertEqual("用量最高：a.exe、b.exe、c.exe", HealthRules.FormatDetail(CreateSystemEvent(1, now,
                "Microsoft-Windows-Resource-Exhaustion-Detector", 2004, memory)), "memory users");
            AssertEqual(string.Empty, HealthRules.FormatDetail(CreateSystemEvent(1, now,
                "Microsoft-Windows-Resource-Exhaustion-Detector", 2004)), "an event without values is accepted");
        }

        private static void HealthProblemsAreGrouped()
        {
            string folder = CreateTestFolder();
            try
            {
                DateTime now = DateTime.Now;
                var source = new FakeSystemEventSource();
                source.History.Add(CreateSystemEvent(1, now.AddDays(-3), "volsnap", 36, "x", "C:"));
                source.History.Add(CreateSystemEvent(2, now.AddDays(-5), "disk", 153, @"\Device\Harddisk1\DR2"));
                source.History.Add(CreateSystemEvent(3, now.AddDays(-2), "stornvme", 129));
                source.History.Add(CreateSystemEvent(4, now.AddDays(-9), "Microsoft-Windows-Kernel-Power", 41));
                source.History.Add(CreateSystemEvent(5, now.AddDays(-1), "Microsoft-Windows-Kernel-Power", 172));
                source.History.Add(CreateSystemEvent(6, now.AddDays(-90), "disk", 7));
                source.History.Add(CreateSystemEvent(4, now.AddDays(-9), "Microsoft-Windows-Kernel-Power", 41));
                WithHealthGuard(source, new FakePortUsageReader(), new HealthGuardSettings(),
                    Path.Combine(folder, "health-guard.json"), delegate(HealthGuardModule module, List<string> sent)
                {
                    List<HealthProblem> problems = module.GetProblems();
                    AssertEqual("unexpected-restart,disk-io,restore-points", string.Join(",",
                        problems.ConvertAll(delegate(HealthProblem item) { return item.Rule.Id; })),
                        "serious problems come first; unrelated and old events are left out");
                    AssertEqual(1, problems[0].Occurrences.Count, "the same record is counted once");
                    AssertEqual(2, problems[1].Occurrences.Count, "related events share one problem");
                    AssertTrue(problems[1].Occurrences[0].Time > problems[1].Occurrences[1].Time, "newest first");
                    AssertEqual(0, sent.Count, "the first start does not report old problems");
                    AssertTrue(module.StatusText.Contains("3 種問題"), "the status shows the count");
                });
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void HealthGuardNotifiesOnce()
        {
            string folder = CreateTestFolder();
            try
            {
                var source = new FakeSystemEventSource();
                var settings = new HealthGuardSettings();
                WithHealthGuard(source, new FakePortUsageReader(), settings,
                    Path.Combine(folder, "health-guard.json"), delegate(HealthGuardModule module, List<string> sent)
                {
                    DateTime now = DateTime.Now;
                    source.Received(CreateSystemEvent(1, now, "disk", 153, @"\Device\Harddisk1\DR2"));
                    source.Received(CreateSystemEvent(2, now, "disk", 153, @"\Device\Harddisk1\DR2"));
                    AssertEqual(1, sent.Count, "a repeated problem is reported once");
                    AssertTrue(sent[0].Contains("磁碟 1"), "the notification names the disk");
                    source.Received(CreateSystemEvent(3, now, "Microsoft-Windows-WHEA-Logger", 17));
                    AssertEqual(2, sent.Count, "another problem type is reported");
                    source.Received(CreateSystemEvent(4, now, "volsnap", 36, "x", "C:"));
                    AssertEqual(2, sent.Count, "an information entry stays quiet");
                    settings.NotifyProblems = false;
                    source.Received(CreateSystemEvent(5, now, "disk", 7));
                    AssertEqual(2, sent.Count, "notifications can be turned off");
                    AssertEqual(4, module.GetProblems().Count, "every problem is still listed");

                    settings.Enabled = false;
                    module.ApplySettings();
                    AssertTrue(source.Received == null, "turning the guard off ends the subscription");
                });
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void HealthGuardReportsMissedCrash()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "health-guard.json");
                DateTime now = DateTime.Now;
                new HealthState { LastSeen = now.AddHours(-2) }.Save(path);
                var source = new FakeSystemEventSource();
                source.History.Add(CreateSystemEvent(1, now.AddDays(-2), "disk", 7));
                source.History.Add(CreateSystemEvent(2, now.AddMinutes(-5), "Microsoft-Windows-Kernel-Power", 41, "52"));
                source.History.Add(CreateSystemEvent(3, now.AddMinutes(-4),
                    "Microsoft-Windows-WER-SystemErrorReporting", 1001, "0x00000124 (0x0)"));
                source.History.Add(CreateSystemEvent(4, now.AddMinutes(-3), "disk", 153));
                WithHealthGuard(source, new FakePortUsageReader(), new HealthGuardSettings(), path,
                    delegate(HealthGuardModule module, List<string> sent)
                {
                    AssertEqual(1, sent.Count, "only the new crash is reported");
                    AssertTrue(sent[0].StartsWith("電腦沒有正常關機", StringComparison.Ordinal)
                        && sent[0].Contains("0x00000124"), "the report has the blue screen code");
                    HealthProblem crash = module.GetProblems().Find(delegate(HealthProblem item)
                    {
                        return item.Rule.Id == HealthRules.UnexpectedRestart;
                    });
                    AssertEqual(1, crash.Occurrences.Count, "one blue screen counts once");
                    AssertTrue(crash.Occurrences[0].Detail.Contains("0x00000124"), "and keeps its code");
                });
                WithHealthGuard(source, new FakePortUsageReader(), new HealthGuardSettings(), path,
                    delegate(HealthGuardModule module, List<string> sent)
                {
                    AssertEqual(0, sent.Count, "the next start does not repeat it");
                });
                File.WriteAllText(path, "{damaged");
                AssertEqual(0, HealthState.Load(path).Notes.Count, "a damaged file does not stop the module");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void HealthGuardChecksPortUse()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "health-guard.json");
                var source = new FakeSystemEventSource();
                var ports = new FakePortUsageReader();
                DateTime now = DateTime.Now;
                WithHealthGuard(source, ports, new HealthGuardSettings(), path,
                    delegate(HealthGuardModule module, List<string> sent)
                {
                    source.Received(CreateSystemEvent(1, now, "Tcpip", 4231, ""));
                    AssertEqual(0, sent.Count, "a report with mostly free ports stays quiet");
                    AssertTrue(module.GetProblems()[0].Occurrences[0].Detail.Contains("leaky 300"),
                        "the programs that use ports are recorded");
                    ports.Used = 16000;
                    source.Received(CreateSystemEvent(2, now.AddSeconds(1), "Tcpip", 4231, ""));
                    AssertEqual(1, sent.Count, "real exhaustion is reported");
                    AssertTrue(sent[0].Contains("leaky 16000"), "the notification names the program");
                });
                AssertEqual(2, HealthState.Load(path).Notes.Count, "the readings survive a restart");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static SystemEvent CreateWakeEvent(long id, DateTime wake, int seconds, string type, string source, string timer)
        {
            var values = new string[21];
            for (int i = 0; i < values.Length; i++) values[i] = "0";
            values[0] = wake.AddSeconds(-seconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            values[1] = wake.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values[12] = type;
            values[14] = source;
            values[18] = timer;
            return CreateSystemEvent(id, wake, "Microsoft-Windows-Power-Troubleshooter", 1, values);
        }

        private static void HealthGuardReportsShortSleeps()
        {
            string folder = CreateTestFolder();
            try
            {
                var source = new FakeSystemEventSource();
                DateTime now = DateTime.Now;
                source.History.Add(CreateWakeEvent(1, now.AddDays(-2), 14, "5", "Router", ""));
                source.History.Add(CreateWakeEvent(2, now.AddDays(-2), 28800, "5", "Router", ""));
                WithHealthGuard(source, new FakePortUsageReader(), new HealthGuardSettings(),
                    Path.Combine(folder, "health-guard.json"), delegate(HealthGuardModule module, List<string> sent)
                {
                    source.Received(CreateWakeEvent(3, now.AddMinutes(-9), 3600, "5", "Router", ""));
                    source.Received(CreateWakeEvent(4, now.AddMinutes(-8), 20, "1", "", ""));
                    source.Received(CreateSystemEvent(5, now, "Microsoft-Windows-Power-Troubleshooter", 1));
                    source.Received(CreateWakeEvent(6, now.AddMinutes(-7), 15, "5", "Router", ""));
                    source.Received(CreateWakeEvent(7, now.AddMinutes(-5), 119, "0", "", "Updater"));
                    AssertEqual(0, sent.Count, "a normal sleep, the power button and single cases stay quiet");
                    source.Received(CreateWakeEvent(8, now.AddMinutes(-1), 16, "0", "", ""));
                    AssertEqual(1, sent.Count, "the third short sleep within a day is reported");

                    List<HealthProblem> problems = module.GetProblems();
                    AssertEqual(1, problems.Count, "one kind of problem");
                    AssertEqual(HealthRules.ShortSleep, problems[0].Rule.Id, "the sleep rule");
                    AssertEqual("睡了 16 秒，喚醒來源：不明|睡了 119 秒，喚醒來源：Updater|睡了 15 秒，喚醒來源：Router|睡了 14 秒，喚醒來源：Router",
                        string.Join("|", problems[0].Occurrences.ConvertAll(delegate(HealthOccurrence item) { return item.Detail; })),
                        "only short sleeps are listed, with their source");
                });
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void CodexLookupRunsOnlyAfterChanges()
        {
            var processes = new List<int>();
            int lookups = 0;
            int server = 20;
            bool fail = false;
            var lookup = new CodexAppServerLookup(delegate { return new List<int>(processes); }, delegate
            {
                lookups++;
                if (fail) throw new TimeoutException("probe");
                return System.Threading.Tasks.Task.FromResult(server);
            });
            AssertEqual(0, lookup.GetAsync().GetAwaiter().GetResult(), "no process means no server");
            AssertEqual(0, lookups, "nothing is started while Codex is closed");

            processes.AddRange(new[] { 10, 20 });
            for (int i = 0; i < 5; i++) AssertEqual(20, lookup.GetAsync().GetAwaiter().GetResult(), "the server is found");
            AssertEqual(1, lookups, "the same processes are looked up once");

            processes[1] = 30;
            server = 30;
            AssertEqual(30, lookup.GetAsync().GetAwaiter().GetResult(), "a restarted server is found");
            AssertEqual(2, lookups, "a change starts another lookup");

            processes.Add(40);
            fail = true;
            try
            {
                lookup.GetAsync().GetAwaiter().GetResult();
                throw new InvalidOperationException("the failed lookup must be reported");
            }
            catch (TimeoutException)
            {
            }
            fail = false;
            AssertEqual(30, lookup.GetAsync().GetAwaiter().GetResult(), "a failed lookup is repeated");
            AssertEqual(4, lookups, "a failed lookup is not remembered");
            CodexAppServerLookup.ReadCandidateProcessIds();
        }

        private static void AuthorizationRetryBacksOff()
        {
            var retry = new RetryBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5));
            DateTime now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            AssertTrue(retry.ShouldTry(now), "the first attempt runs at once");
            retry.Failed(now);
            AssertFalse(retry.ShouldTry(now.AddSeconds(9)), "a failure waits");
            AssertTrue(retry.ShouldTry(now.AddSeconds(10)), "ten seconds later it runs again");
            for (int i = 0; i < 20; i++) retry.Failed(now);
            AssertFalse(retry.ShouldTry(now.AddMinutes(4)), "the wait grows");
            AssertTrue(retry.ShouldTry(now.AddMinutes(5)), "but never beyond five minutes");
            AssertTrue(retry.ShouldTry(now.AddHours(-1)), "a clock set back does not block it");
            retry.Reset();
            AssertTrue(retry.ShouldTry(now), "a success starts over");
        }

        private static void HealthGuardSettingsPersist()
        {
            string folder = CreateTestFolder();
            try
            {
                var store = new SettingsStore(Path.Combine(folder, "settings.ini"));
                AppSettings settings = store.Load();
                AssertTrue(settings.HealthGuard.Enabled && settings.HealthGuard.NotifyProblems, "on by default");
                settings.HealthGuard.Enabled = false;
                settings.HealthGuard.NotifyProblems = false;
                store.Save(settings);
                settings = store.Load();
                AssertFalse(settings.HealthGuard.Enabled || settings.HealthGuard.NotifyProblems, "both persist");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }
    }
}