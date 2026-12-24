using GuardCenter;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GuardCenter.Tests
{
    internal static partial class Program
    {
        private const int DwmCompositionChangedMessage = 0x031E;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        private static void RunStabilityAndGpuGuardTests()
        {
            Run("log rotates at the size limit and keeps one previous file", LogRotatesAndKeepsOnePreviousFile);
            Run("log collapses repeating messages and reports how many were skipped",
                LogCollapsesRepeatingMessages);
            Run("log keeps every entry written by several processes", LogStaysShareable);
            Run("crash guard survives the compositor restart failure from a window message",
                CrashGuardSurvivesCompositionFailure);
            Run("crash guard leaves every other exception unhandled", CrashGuardIgnoresOtherExceptions);
            Run("crash guard stops restarting after repeated crashes", CrashGuardLimitsRestarts);
            Run("crash guard reads the crashed process id from the command line",
                CrashGuardParsesCrashedProcessId);
            Run("GPU Guard groups driver event bursts into incidents", GpuGuardGroupsDriverEvents);
            Run("GPU Guard formats driver event text", GpuGuardFormatsDriverEventText);
            Run("GPU Guard reads adapter and process counter names", GpuGuardParsesCounterInstances);
            Run("GPU Guard warns once for sustained memory use", GpuGuardWarnsOnceForSustainedUse);
            Run("GPU Guard records the running apps and notifies once per incident",
                GpuGuardRecordsContextAndNotifiesOnce);
            Run("GPU Guard ignores history and disabled state when notifying",
                GpuGuardDoesNotNotifyForHistory);
            Run("GPU Guard settings persist", GpuGuardSettingsPersist);
            Run("launcher keeps the current version only", LauncherRemovesOldVersions);
        }

        private static void AppActionWaitsForExit()
        {
            string folder = CreateTestFolder();
            // A copy under its own path, so no other running program can match.
            string program = Path.Combine(folder, "guard-center-test-ping.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), program);
            try
            {
                using (Process process = Process.Start(new ProcessStartInfo(program, "-n 60 127.0.0.1")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                {
                    AppActionResult result = new AppActionService().Execute(
                        new AppCatalogItem { Name = "Test", TargetPath = program }, AppActionType.Terminate);
                    bool exited = process.HasExited;
                    if (!exited) process.Kill();
                    AssertTrue(result.Success, "the app is terminated: " + result.Message);
                    AssertTrue(exited, "the app has closed when the action returns");
                }
            }
            finally
            {
                for (int i = 0; ; i++)
                {
                    try { Directory.Delete(folder, true); break; }
                    catch (Exception ex) when (i < 20 && (ex is IOException || ex is UnauthorizedAccessException)) { Thread.Sleep(100); }
                }
            }
        }

        private static void RegistryWatcherReportsChanges()
        {
            string path = @"Software\GuardCenterTest-" + Guid.NewGuid().ToString("N");
            Microsoft.Win32.RegistryKey user = Microsoft.Win32.Registry.CurrentUser;
            try
            {
                AssertTrue(RegistryKeyWatcher.TryCreate(user, path, delegate { }) == null,
                    "a missing key cannot be watched");
                int changes = 0;
                using (Microsoft.Win32.RegistryKey key = user.CreateSubKey(path, true))
                using (RegistryKeyWatcher watcher = RegistryKeyWatcher.TryCreate(user, path,
                    delegate { Interlocked.Increment(ref changes); }))
                {
                    AssertTrue(watcher != null && watcher.IsActive, "an existing key is watched");
                    for (int i = 1; i <= 3; i++)
                    {
                        key.SetValue("Value", i.ToString());
                        int expected = i;
                        AssertTrue(SpinWait.SpinUntil(delegate { return Volatile.Read(ref changes) >= expected; }, 3000),
                            "change " + i + " is reported");
                    }
                    user.DeleteSubKeyTree(path, false);
                    AssertTrue(SpinWait.SpinUntil(delegate { return !watcher.IsActive; }, 3000),
                        "a deleted key ends the watcher");
                }
            }
            finally
            {
                user.DeleteSubKeyTree(path, false);
            }
        }

        private static void CharacterWidthLockUsesNotifications()
        {
            string folder = CreateTestFolder();
            try
            {
                string config = Path.Combine(folder, "AsusIMEConfig.ini");
                File.WriteAllText(config, "[Setting]\r\nIsInFullWidthMode=0\r\n");
                var microsoft = new FakeMicrosoftImeCharacterWidthApi(new RegistryTextValueState(true, "0x00000001"));
                using (var asus = new WindowsAsusImeCharacterWidthApi(config))
                using (var module = new KeyboardGuardModule(new KeyboardGuardSettings(), new FakeStickyKeysSettingsApi(0),
                    new FakeInputMethodHotKeyApi(InputMethodHotKeyState.Disabled, InputMethodHotKeyState.Disabled),
                    microsoft, asus))
                {
                    AssertTrue(module.DisableShiftSpaceWidthToggle(), "the lock starts");
                    AssertTrue(SpinWait.SpinUntil(delegate { return microsoft.Watching; }, 3000), "the setting is watched");
                    // Much shorter than the safety check, so only a notification can be this fast.
                    for (int i = 0; i < 3; i++)
                    {
                        AssertTrue(SpinWait.SpinUntil(delegate
                        {
                            // The guard may still have the file open.
                            try { File.WriteAllText(config, "[Setting]\r\nIsInFullWidthMode=1\r\n"); return true; }
                            catch (IOException) { return false; }
                        }, 3000), "the ASUS setting is changed");
                        AssertTrue(SpinWait.SpinUntil(delegate
                        {
                            try { return File.ReadAllText(config).Contains("IsInFullWidthMode=0"); }
                            catch (IOException) { return false; }
                        }, 3000), "the ASUS setting is put back");
                    }
                    microsoft.ChangeFromOutside(new RegistryTextValueState(true, "0x00000001"));
                    AssertEqual("0x00000000", microsoft.State.Value, "the Microsoft setting is put back");

                    microsoft.RemainingWriteFailures = 2;
                    microsoft.ChangeFromOutside(new RegistryTextValueState(true, "0x00000001"));
                    AssertTrue(SpinWait.SpinUntil(delegate { return microsoft.State.Value == "0x00000000"; }, 3000),
                        "a failed write is repeated soon");

                    AssertTrue(module.RestoreShiftSpaceWidthToggle(), "the lock ends");
                    AssertFalse(microsoft.Watching, "nothing is watched after the lock ends");
                }
                AssertEqual(100, KeyboardGuardModule.GetCharacterWidthCheckDelay(1), "the first retry is quick");
                AssertEqual(6400, KeyboardGuardModule.GetCharacterWidthCheckDelay(7), "retries slow down");
                AssertEqual(KeyboardGuardModule.CharacterWidthSafetyCheckMs,
                    KeyboardGuardModule.GetCharacterWidthCheckDelay(1000), "a lasting failure is checked slowly");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void RunResidentCostTests()
        {
            Run("App Guard waits until a terminated app has closed", AppActionWaitsForExit);
            Run("registry watcher reports changes and a deleted key", RegistryWatcherReportsChanges);
            Run("character width lock reacts to changes without polling", CharacterWidthLockUsesNotifications);            Run("Audio Guard ignores microphone endpoints", AudioGuardIgnoresCaptureEndpoints);
            Run("Audio Guard safety check replaces the old poll interval", AudioGuardSafetyCheckPersists);
            Run("Link Guard scans only while a rule is enabled", LinkGuardPausesWithoutEnabledRules);
            Run("Link Guard finds running apps without opening known processes", LinkGuardScanFindsRunningApp);
            Run("DDC requests are retried only after transmission errors", DdcBusRetriesTransientErrors);
            Run("DDC requests to one monitor never overlap", DdcBusSerializesOneMonitor);
            Run("display change bursts cause one refresh", DisplayChangeBurstRefreshesOnce);
            Run("automatic brightness restore skips values that already match",
                AutomaticRestoreSkipsMatchingValues);
            Run("settings survive an interrupted save", SettingsSaveIsAtomic);
            Run("settings can be saved from several threads", SettingsSaveIsSerialized);
            Run("memory trim runs once per request and can be canceled", MemoryTrimRunsOnce);
            Run("a stuck client does not block the app action pipe", AppActionPipeSurvivesStuckClient);
        }

        private static void MemoryTrimRunsOnce()
        {
            int runs = 0;
            using (var trimmer = new MemoryTrimmer(delegate { Interlocked.Increment(ref runs); }))
            {
                trimmer.Schedule(TimeSpan.FromMilliseconds(80));
                trimmer.Cancel();
                Thread.Sleep(250);
                AssertEqual(0, runs, "a canceled trim does not run");
                trimmer.Schedule(TimeSpan.FromMilliseconds(500));
                trimmer.Schedule(TimeSpan.FromMilliseconds(80));
                AssertTrue(SpinWait.SpinUntil(delegate { return runs > 0; }, 5000), "the trim runs");
                Thread.Sleep(700);
                AssertEqual(1, runs, "a new request replaces the pending one and does not repeat");
            }
        }

        private static void AppActionPipeSurvivesStuckClient()
        {
            string pipeName = "GuardCenter.Test." + Guid.NewGuid().ToString("N");
            int requests = 0;
            using (var server = new AppActionIpcServer(delegate { Interlocked.Increment(ref requests); },
                pipeName, TimeSpan.FromMilliseconds(200)))
            {
                server.Start();
                using (var stuck = new System.IO.Pipes.NamedPipeClientStream(".", pipeName,
                    System.IO.Pipes.PipeDirection.InOut))
                {
                    stuck.Connect(5000);
                    string error;
                    bool sent = AppActionIpcClient.TrySend(new AppActionRequest
                    {
                        Action = AppActionType.Manage,
                        TargetPath = @"C:\GuardCenterTest\a.exe"
                    }, pipeName, 5000, out error);
                    AssertTrue(sent, "the next request is served: " + error);
                    AssertEqual(1, requests, "the request reaches Guard Center");
                }
            }
        }

        private static void AudioGuardIgnoresCaptureEndpoints()
        {
            AssertTrue(AudioZeroEventPolicy.IsCaptureEndpointId(
                "{0.0.1.00000000}.{11111111-2222-3333-4444-555555555555}"), "a microphone id is recognized");
            AssertFalse(AudioZeroEventPolicy.IsCaptureEndpointId(
                "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}"), "a speaker id is not a microphone");
            AssertFalse(AudioZeroEventPolicy.IsCaptureEndpointId(null), "a missing id is not a microphone");
        }

        private static void AudioGuardSafetyCheckPersists()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                File.WriteAllText(path, "Audio.PollIntervalMs=100" + Environment.NewLine);
                var store = new SettingsStore(path);
                AppSettings settings = store.Load();
                AssertEqual(10, settings.Audio.SafetyCheckSeconds, "an old poll interval is not carried over");
                settings.Audio.SafetyCheckSeconds = 45;
                store.Save(settings);
                AssertEqual(45, store.Load().Audio.SafetyCheckSeconds, "the safety check interval persists");
                AssertFalse(File.ReadAllText(path).Contains("PollIntervalMs"), "the old key is removed on save");
                File.WriteAllText(path, "Audio.SafetyCheckSeconds=0" + Environment.NewLine);
                AssertEqual(AudioZeroSettings.MinimumSafetyCheckSeconds,
                    store.Load().Audio.SafetyCheckSeconds, "a too small value is limited");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void LinkGuardPausesWithoutEnabledRules()
        {
            var first = new AppCatalogItem { Name = "A", TargetPath = @"C:\GuardCenterTest\a.exe" };
            var second = new AppCatalogItem { Name = "B", TargetPath = @"C:\GuardCenterTest\b.exe" };
            using (var module = new LinkGuardModule(new LinkGuardSettings()))
            {
                module.Start();
                AssertTrue(SpinWait.SpinUntil(delegate { return !module.IsMonitoring; }, 5000),
                    "monitoring pauses when there is no rule");

                AssertTrue(module.AddRule(first, second).Success, "the rule is added");
                AssertTrue(module.IsMonitoring, "a new rule resumes monitoring");
                Thread.Sleep(1500);
                AssertTrue(module.IsMonitoring, "monitoring continues while a rule is enabled");

                string id = module.GetRules()[0].Id;
                module.UpdateRule(id, LinkGuardMode.OneWay, false, false, true, true, 0);
                AssertTrue(SpinWait.SpinUntil(delegate { return !module.IsMonitoring; }, 5000),
                    "monitoring pauses when every rule is disabled");
                AssertEqual("Paused.", module.GetRules()[0].RuntimeStatus, "the paused rule reports its state");

                module.UpdateRule(id, LinkGuardMode.OneWay, true, false, true, true, 0);
                AssertTrue(module.IsMonitoring, "enabling a rule resumes monitoring");
                module.RemoveRule(id);
                AssertTrue(SpinWait.SpinUntil(delegate { return !module.IsMonitoring; }, 5000),
                    "monitoring pauses after the last rule is removed");
            }
        }

        private static void LinkGuardScanFindsRunningApp()
        {
            string ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Environment.ProcessPath.ToUpperInvariant(), ping
            };
            var scanner = new RunningProcessScanner();
            Dictionary<uint, string> found = scanner.Scan(paths);
            AssertTrue(found.ContainsKey((uint)Environment.ProcessId), "the test process is found by its path");
            int firstOpened = scanner.LastOpenedCount;
            scanner.Scan(paths);
            AssertTrue(scanner.LastOpenedCount * 4 < firstOpened, "known processes are not opened again: "
                + firstOpened + " then " + scanner.LastOpenedCount);

            using (Process process = Process.Start(new ProcessStartInfo
            {
                FileName = ping,
                Arguments = "-n 60 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                try
                {
                    AssertTrue(SpinWait.SpinUntil(delegate
                    {
                        return scanner.Scan(paths).ContainsKey((uint)process.Id);
                    }, 5000), "a process that starts later is found");
                }
                finally
                {
                    process.Kill();
                    process.WaitForExit();
                }
                AssertFalse(scanner.Scan(paths).ContainsKey((uint)process.Id), "an ended process is dropped");
            }
        }

        private static void DdcBusRetriesTransientErrors()
        {
            const int transmitError = unchecked((int)0xC0262582);
            const int notSupported = unchecked((int)0xC0262584);
            var waits = new List<int>();
            int calls = 0;
            AssertEqual(0, DdcBus.Run("retry-test", delegate { return ++calls < 3 ? transmitError : 0; },
                waits.Add), "a request succeeds after two transmission errors");
            AssertEqual(3, calls, "the request is sent three times");
            AssertEqual(2, waits.Count, "the bus rests between attempts");

            calls = 0;
            AssertEqual(transmitError, DdcBus.Run("retry-test", delegate { calls++; return transmitError; },
                waits.Add), "a lasting error is reported");
            AssertEqual(DdcBus.MaximumAttempts, calls, "retries are limited");

            calls = 0;
            AssertEqual(notSupported, DdcBus.Run("retry-test", delegate { calls++; return notSupported; },
                waits.Add), "an unsupported feature is reported");
            AssertEqual(1, calls, "an unsupported feature is not retried");
        }

        private static void DdcBusSerializesOneMonitor()
        {
            int active = 0;
            int overlaps = 0;
            var threads = new List<Thread>();
            for (int i = 0; i < 4; i++)
            {
                var thread = new Thread(delegate()
                {
                    for (int call = 0; call < 10; call++)
                    {
                        DdcBus.Run("serial-test", delegate
                        {
                            if (Interlocked.Increment(ref active) != 1)
                            {
                                Interlocked.Increment(ref overlaps);
                            }
                            Thread.Sleep(1);
                            Interlocked.Decrement(ref active);
                            return 0;
                        });
                    }
                });
                thread.Start();
                threads.Add(thread);
            }
            foreach (Thread thread in threads)
            {
                thread.Join();
            }
            AssertEqual(0, overlaps, "no two requests run at the same time");
        }

        private sealed class CountingDisplayProvider : IDisplayGuardProvider
        {
            public readonly CountingBrightnessEndpoint Endpoint = new CountingBrightnessEndpoint();
            public int Enumerations;

            public List<DisplayGuardDevice> EnumerateMonitors(bool writeDiagnosticLog = true)
            {
                Interlocked.Increment(ref Enumerations);
                return new List<DisplayGuardDevice>
                {
                    new DisplayGuardDevice
                    {
                        RuntimeId = "Test:1",
                        StableId = "test-monitor",
                        StableIdReliable = true,
                        DisplayName = "Test monitor",
                        ControlKind = "Test",
                        SupportsBrightness = true,
                        BrightnessMinimum = 0,
                        BrightnessMaximum = 100,
                        BrightnessCurrent = Endpoint.Current,
                        BrightnessEndpoint = Endpoint
                    }
                };
            }
        }

        private sealed class CountingBrightnessEndpoint : IDisplayGuardControlEndpoint
        {
            public int Current = 30;
            public int Writes;

            public string Kind { get { return "Test"; } }

            public bool TryReadBrightness(out int minimum, out int current, out int maximum, out string error)
            {
                minimum = 0;
                current = Current;
                maximum = 100;
                error = string.Empty;
                return true;
            }

            public bool TrySetBrightness(int value, out string error)
            {
                Interlocked.Increment(ref Writes);
                Current = value;
                error = string.Empty;
                return true;
            }

            public bool TryReadContrast(out int minimum, out int current, out int maximum, out string error)
            {
                minimum = current = maximum = 0;
                error = "Unsupported";
                return false;
            }

            public bool TrySetContrast(int value, out string error)
            {
                error = "Unsupported";
                return false;
            }

            public void Dispose()
            {
            }
        }

        private static void DisplayChangeBurstRefreshesOnce()
        {
            var provider = new CountingDisplayProvider();
            using (var module = new DisplayGuardModule(new DisplayGuardSettings(), delegate { }, provider))
            {
                for (int i = 0; i < 6; i++)
                {
                    module.QueueDisplayChangeRefresh();
                    Thread.Sleep(50);
                }
                AssertEqual(0, provider.Enumerations, "nothing is read while the display is still changing");
                AssertTrue(SpinWait.SpinUntil(delegate { return provider.Enumerations > 0; }, 5000),
                    "the display is read after it settles");
                Thread.Sleep(DisplayGuardModule.DisplayChangeSettleMilliseconds + 300);
                AssertEqual(1, provider.Enumerations, "one burst causes one refresh");
            }
        }

        private static void AutomaticRestoreSkipsMatchingValues()
        {
            var provider = new CountingDisplayProvider();
            var settings = new DisplayGuardSettings { SelectedMode = DisplayGuardModes.Live };
            using (var module = new DisplayGuardModule(settings, delegate { }, provider))
            {
                module.Start();
                AssertTrue(SpinWait.SpinUntil(delegate { return module.GetMonitors().Count == 1; }, 5000),
                    "the monitor is detected");
                module.QueueBrightness("Test:1", 40);
                AssertTrue(SpinWait.SpinUntil(delegate { return provider.Endpoint.Writes == 1; }, 5000),
                    "the user's brightness is written");

                module.QueueDisplayChangeRefresh();
                AssertTrue(SpinWait.SpinUntil(delegate { return provider.Enumerations == 2; }, 5000),
                    "a display change refreshes the monitor");
                Thread.Sleep(300);
                AssertEqual(1, provider.Endpoint.Writes, "a matching brightness is not written again");

                provider.Endpoint.Current = 75;
                module.QueueDisplayChangeRefresh();
                AssertTrue(SpinWait.SpinUntil(delegate { return provider.Endpoint.Writes == 2; }, 5000),
                    "a changed brightness is restored");
                AssertEqual(40, provider.Endpoint.Current, "the saved brightness is restored");
            }
        }

        private static void SettingsSaveIsAtomic()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                var store = new SettingsStore(path);
                var settings = new AppSettings();
                settings.Audio.SafetyCheckSeconds = 33;
                store.Save(settings);
                AssertEqual(1, Directory.GetFiles(folder).Length, "no temporary file remains");

                settings.Audio.SafetyCheckSeconds = 44;
                bool failed = false;
                using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    try
                    {
                        store.Save(settings);
                    }
                    catch (IOException)
                    {
                        failed = true;
                    }
                }
                AssertTrue(failed, "the blocked save reports its failure");
                AssertEqual(33, store.Load().Audio.SafetyCheckSeconds, "the previous settings stay readable");
                store.Save(settings);
                AssertEqual(44, store.Load().Audio.SafetyCheckSeconds, "the next save succeeds");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void SettingsSaveIsSerialized()
        {
            string folder = CreateTestFolder();
            try
            {
                var store = new SettingsStore(Path.Combine(folder, "settings.ini"));
                var settings = new AppSettings();
                int failures = 0;
                var threads = new List<Thread>();
                for (int i = 0; i < 4; i++)
                {
                    var thread = new Thread(delegate()
                    {
                        for (int save = 0; save < 15; save++)
                        {
                            try
                            {
                                store.Save(settings);
                            }
                            catch
                            {
                                Interlocked.Increment(ref failures);
                            }
                        }
                    });
                    thread.Start();
                    threads.Add(thread);
                }
                foreach (Thread thread in threads)
                {
                    thread.Join();
                }
                AssertEqual(0, failures, "no concurrent save fails");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static string CreateTestFolder()
        {
            string folder = Path.Combine(Path.GetTempPath(), "GuardCenter-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        private static int CountOccurrences(string text, string value)
        {
            int count = 0;
            for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
                index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            {
                count++;
            }
            return count;
        }

        private static void LogRotatesAndKeepsOnePreviousFile()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "Guard Center.log");
                var writer = new LogFileWriter(path, 1000, TimeSpan.FromMinutes(10));
                var now = new DateTime(2026, 12, 22, 10, 0, 0);
                for (int i = 0; i < 100; i++)
                {
                    writer.Write("Test", "entry " + i.ToString("000"), now);
                }

                AssertTrue(File.Exists(writer.PreviousPath), "the full log becomes the previous log");
                AssertTrue(new FileInfo(path).Length < 1100, "the current log stays near the limit");
                AssertTrue(new FileInfo(writer.PreviousPath).Length < 1100, "the previous log stays near the limit");
                AssertEqual(2, Directory.GetFiles(folder).Length, "only one previous log is kept");
                AssertTrue(File.ReadAllText(path).Contains("entry 099"), "the newest entry is in the current log");

                writer.Clear();
                AssertEqual(0L, new FileInfo(path).Length - Encoding.UTF8.GetPreamble().Length,
                    "clearing empties the current log");
                AssertFalse(File.Exists(writer.PreviousPath), "clearing removes the previous log");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void LogCollapsesRepeatingMessages()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "Guard Center.log");
                var writer = new LogFileWriter(path, 1000000, TimeSpan.FromMinutes(10));
                var now = new DateTime(2026, 12, 22, 10, 0, 0);
                for (int i = 0; i < 50; i++)
                {
                    writer.WriteRepeating("Display", "wmi", "not supported", now.AddSeconds(i));
                }
                writer.WriteRepeating("Display", "other", "different", now);
                writer.WriteRepeating("Display", "wmi", "not supported", now.AddMinutes(11));

                string text = File.ReadAllText(path);
                AssertEqual(2, CountOccurrences(text, "not supported"), "repeats inside the window are skipped");
                AssertEqual(1, CountOccurrences(text, "different"), "another key is not affected");
                AssertTrue(text.Contains("(repeated 49 more times since 2026-12-22 10:00:00)"),
                    "the skipped count is reported");

                writer.WriteRepeating("Display", "wmi", "after clock change", now.AddDays(-1));
                AssertTrue(File.ReadAllText(path).Contains("after clock change"),
                    "a clock that moved backwards does not silence the message");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void LogStaysShareable()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "Guard Center.log");
                var writer = new LogFileWriter(path, 1000000, TimeSpan.FromMinutes(10));
                using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    writer.Write("Test", "written while open", DateTime.Now);
                }
                AssertTrue(File.ReadAllText(path).Contains("written while open"),
                    "an open handle in another writer does not lose entries");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void RunOnDispatcherThread(Action<Dispatcher> action)
        {
            Exception failure = null;
            var thread = new Thread(delegate()
            {
                try
                {
                    action(Dispatcher.CurrentDispatcher);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            AssertTrue(thread.Join(TimeSpan.FromSeconds(20)), "the dispatcher test finishes");
            if (failure != null)
            {
                throw new InvalidOperationException(failure.Message, failure);
            }
        }

        // The recorded crash came through the window procedure, so the exception is raised there.
        private static void SendFailingCompositionMessage(Exception exception)
        {
            var parameters = new HwndSourceParameters("GuardCenter.Tests.Composition")
            {
                Width = 1,
                Height = 1,
                WindowStyle = 0
            };
            using (var source = new HwndSource(parameters))
            {
                source.AddHook(delegate(IntPtr window, int message, IntPtr wParam, IntPtr lParam,
                    ref bool handled)
                {
                    if (message == DwmCompositionChangedMessage)
                    {
                        throw exception;
                    }
                    return IntPtr.Zero;
                });
                SendMessage(source.Handle, DwmCompositionChangedMessage, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private static void CrashGuardSurvivesCompositionFailure()
        {
            RunOnDispatcherThread(delegate(Dispatcher dispatcher)
            {
                int recovered = 0;
                CrashGuard.AttachDispatcher(dispatcher, delegate { recovered++; });
                SendFailingCompositionMessage(new COMException("composition", CrashGuard.CompositionDisabled));
                AssertEqual(1, recovered, "the failure is handled and the frame refresh is requested");

                bool stillRunning = false;
                dispatcher.Invoke(new Action(delegate { stillRunning = true; }));
                AssertTrue(stillRunning, "the dispatcher keeps processing work");
            });
        }

        private static void CrashGuardIgnoresOtherExceptions()
        {
            AssertTrue(CrashGuard.IsCompositionFailure(new InvalidOperationException("outer",
                new COMException("composition", CrashGuard.CompositionDisabled))),
                "a wrapped composition failure is recognized");
            AssertFalse(CrashGuard.IsCompositionFailure(new COMException("other", unchecked((int)0x80004005))),
                "another COM failure is not hidden");
            AssertFalse(CrashGuard.IsCompositionFailure(new InvalidOperationException()),
                "an ordinary failure is not hidden");

            RunOnDispatcherThread(delegate(Dispatcher dispatcher)
            {
                int recovered = 0;
                bool offered = false;
                CrashGuard.AttachDispatcher(dispatcher, delegate { recovered++; });
                dispatcher.UnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
                {
                    offered = !e.Handled;
                    e.Handled = true;
                };
                SendFailingCompositionMessage(new InvalidOperationException("a real defect"));
                AssertTrue(offered, "crash guard leaves an unrelated failure unhandled");
                AssertEqual(0, recovered, "no frame refresh is requested for an unrelated failure");
            });
        }

        private static void CrashGuardLimitsRestarts()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "crash-restarts.txt");
                var now = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
                var history = CrashGuard.ReadRestartHistory(path);
                AssertEqual(0, history.Count, "a missing history is empty");
                for (int i = 0; i < CrashGuard.MaximumRestarts; i++)
                {
                    AssertTrue(CrashGuard.IsRestartAllowed(history, now), "restart " + (i + 1) + " is allowed");
                    history.Add(now);
                    CrashGuard.WriteRestartHistory(path, history, now);
                    history = CrashGuard.ReadRestartHistory(path);
                    now = now.AddSeconds(20);
                }
                AssertFalse(CrashGuard.IsRestartAllowed(history, now), "a crash loop stops");
                now = now.Add(CrashGuard.RestartWindow);
                AssertTrue(CrashGuard.IsRestartAllowed(history, now), "restarts resume after the window");
                CrashGuard.WriteRestartHistory(path, history, now);
                AssertEqual(0, CrashGuard.ReadRestartHistory(path).Count, "expired entries are removed");
                File.WriteAllText(path, "not a date");
                AssertEqual(0, CrashGuard.ReadRestartHistory(path).Count, "damaged entries are ignored");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void CrashGuardParsesCrashedProcessId()
        {
            int processId;
            AssertTrue(CrashGuard.TryGetCrashedProcessId(
                new[] { "--minimized", CrashGuard.RestartSwitch, "1234" }, out processId), "the switch is found");
            AssertEqual(1234, processId, "the process id is read");
            AssertFalse(CrashGuard.TryGetCrashedProcessId(new[] { "--minimized" }, out processId),
                "a normal start is not a crash restart");
            AssertFalse(CrashGuard.TryGetCrashedProcessId(new[] { CrashGuard.RestartSwitch, "x" }, out processId),
                "an invalid process id is rejected");
            AssertFalse(CrashGuard.TryGetCrashedProcessId(new[] { CrashGuard.RestartSwitch }, out processId),
                "a missing process id is rejected");
        }

        private static GpuDriverEvent CreateDriverEvent(long id, DateTime time, string message)
        {
            return new GpuDriverEvent
            {
                RecordId = id,
                Time = time,
                Provider = WindowsGpuEventSource.NvidiaProvider,
                EventId = 153,
                Message = message
            };
        }

        private static void GpuGuardGroupsDriverEvents()
        {
            // The sequence recorded on 2026-11-17, followed by an unrelated error the next day.
            var start = new DateTime(2026, 11, 17, 23, 37, 47);
            var events = new List<GpuDriverEvent>
            {
                CreateDriverEvent(5, start.AddDays(1), "Error occurred on GPUID: 100"),
                CreateDriverEvent(1, start, "Error occurred on GPUID: 100"),
                CreateDriverEvent(2, start.AddSeconds(6), "GpuRcReset TDR occurred on GPUID:100"),
                CreateDriverEvent(3, start.AddSeconds(6), "GpuRcReset TDR occurred on GPUID:100"),
                CreateDriverEvent(4, start.AddSeconds(11), "Restarting TDR occurred on GPUID:100")
            };
            var contexts = new List<GpuIncidentContext>
            {
                new GpuIncidentContext { Time = start, ForegroundApp = "Game" },
                new GpuIncidentContext { Time = start.AddDays(-3), ForegroundApp = "Unrelated" }
            };

            List<GpuIncident> incidents = GpuIncidentBuilder.Build(events, contexts);
            AssertEqual(2, incidents.Count, "the burst becomes one incident");
            AssertFalse(incidents[0].IsReset, "the newest incident comes first and is only an error");
            AssertNull(incidents[0].Context, "an incident without saved details has none");
            AssertTrue(incidents[1].IsReset, "a TDR event marks the incident as a reset");
            AssertEqual(4, incidents[1].EventCount, "every event is counted");
            AssertEqual(3, incidents[1].Messages.Count, "repeated messages are listed once");
            AssertEqual("Game", incidents[1].Context.ForegroundApp, "details join their incident by time");
            AssertTrue(MainWindow.FormatGpuGuardReport(incidents).Contains("前景程式  Game"),
                "the report includes the recorded app");
        }

        private static void GpuGuardFormatsDriverEventText()
        {
            AssertEqual("Error occurred on GPUID: 100", WindowsGpuEventSource.FormatMessage(
                WindowsGpuEventSource.NvidiaProvider,
                new[] { @"\Device\Video3", "Error occurred on GPUID: 100", "", "System.Byte[]" }),
                "device paths and binary data are removed");
            var display = new GpuDriverEvent
            {
                Provider = WindowsGpuEventSource.DisplayProvider,
                EventId = 4101,
                Message = WindowsGpuEventSource.FormatMessage(WindowsGpuEventSource.DisplayProvider,
                    new[] { "nvlddmkm" })
            };
            AssertEqual("Display driver nvlddmkm stopped responding and has recovered", display.Message,
                "the Windows recovery event names the driver");
            AssertTrue(display.IsReset, "the Windows recovery event is a reset");
        }

        private static void GpuGuardParsesCounterInstances()
        {
            int processId;
            string luid;
            AssertTrue(WindowsGpuTelemetry.TryParseInstance("pid_4120_luid_0x00000000_0x0000d3f5_phys_0",
                out processId, out luid), "a process instance is recognized");
            AssertEqual(4120, processId, "the process id is read");
            AssertEqual("0X00000000_0X0000D3F5", luid, "the adapter id is normalized");
            AssertTrue(WindowsGpuTelemetry.TryParseInstance("luid_0x00000000_0x0000D3F5_phys_0",
                out processId, out luid), "an adapter instance is recognized");
            AssertEqual(0, processId, "an adapter instance has no process id");
            AssertFalse(WindowsGpuTelemetry.TryParseInstance("_Total", out processId, out luid),
                "another instance is rejected");
        }

        private static void GpuGuardWarnsOnceForSustainedUse()
        {
            var warning = new SustainedUsageWarning();
            var now = new DateTime(2026, 12, 22, 10, 0, 0);
            AssertFalse(warning.Update(97, 95, now), "one high sample is not enough");
            AssertFalse(warning.Update(80, 95, now.AddSeconds(15)), "a drop resets the count");
            AssertFalse(warning.Update(97, 95, now.AddSeconds(30)), "the count starts again");
            AssertTrue(warning.Update(97, 95, now.AddSeconds(45)), "sustained use warns");
            AssertFalse(warning.Update(99, 95, now.AddHours(1)), "it does not repeat while use stays high");
            AssertFalse(warning.Update(93, 95, now.AddHours(2)), "a small drop does not rearm");
            AssertFalse(warning.Update(96, 95, now.AddHours(2).AddSeconds(15)), "still quiet");
            AssertFalse(warning.Update(96, 95, now.AddHours(2).AddSeconds(30)), "still quiet");
            AssertFalse(warning.Update(70, 95, now.AddHours(3)), "a real drop rearms");
            AssertFalse(warning.Update(96, 95, now.AddHours(3).AddSeconds(15)), "first high sample");
            AssertTrue(warning.Update(96, 95, now.AddHours(3).AddSeconds(30)), "the next episode warns");
        }

        private sealed class FakeGpuEventSource : IGpuEventSource
        {
            public List<GpuDriverEvent> History = new List<GpuDriverEvent>();
            public Action<GpuDriverEvent> Received;

            public List<GpuDriverEvent> ReadSince(TimeSpan age)
            {
                return new List<GpuDriverEvent>(History);
            }

            public void Start(Action<GpuDriverEvent> received)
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

        private sealed class FakeGpuTelemetry : IGpuTelemetry
        {
            public string ForegroundApp = "Game";

            public GpuSnapshot Capture(bool includeSensors)
            {
                return new GpuSnapshot
                {
                    AdapterName = "Test GPU",
                    VramTotalBytes = 16L << 30,
                    VramUsedBytes = 12L << 30,
                    TemperatureCelsius = 70,
                    Commit = ReadCommit(),
                    TopProcesses = new List<GpuProcessUsage>
                    {
                        new GpuProcessUsage { Name = "Game", ProcessId = 1, Bytes = 9L << 30 }
                    }
                };
            }

            public MemoryCommit ReadCommit()
            {
                return new MemoryCommit { UsedBytes = 50, LimitBytes = 100 };
            }

            public string GetForegroundApp()
            {
                return ForegroundApp;
            }

            public List<GpuProcessUsage> GetTopCommitProcesses(int count)
            {
                return new List<GpuProcessUsage>();
            }
        }

        private static void GpuGuardRecordsContextAndNotifiesOnce()
        {
            string folder = CreateTestFolder();
            try
            {
                string path = Path.Combine(folder, "gpu-incidents.json");
                var source = new FakeGpuEventSource();
                var telemetry = new FakeGpuTelemetry { ForegroundApp = "Browser" };
                var titles = new List<string>();
                using (var module = new GpuGuardModule(new GpuGuardSettings(), source, telemetry, path, 150))
                {
                    module.NotificationRequested += delegate(object sender, GuardNotificationEventArgs e)
                    {
                        lock (titles) titles.Add(e.Title + "|" + e.Message);
                    };
                    module.Start();
                    module.Sample();
                    telemetry.ForegroundApp = "Game";

                    DateTime now = DateTime.Now;
                    source.Received(CreateDriverEvent(1, now, "Error occurred on GPUID: 100"));
                    source.Received(CreateDriverEvent(1, now, "Error occurred on GPUID: 100"));
                    source.Received(CreateDriverEvent(2, now.AddMilliseconds(10), "Error occurred on GPUID: 100"));
                    AssertTrue(SpinWait.SpinUntil(delegate
                    {
                        lock (titles) return titles.Count == 1 && module.GetIncidents()[0].Context != null;
                    }, 5000), "an error incident is recorded and notified");
                    AssertEqual(2, module.GetIncidents()[0].EventCount, "the same record is counted once");

                    source.Received(CreateDriverEvent(3, now.AddMilliseconds(20), "Error occurred on GPUID: 100"));
                    Thread.Sleep(400);
                    lock (titles) AssertEqual(1, titles.Count, "more errors in the incident stay quiet");

                    source.Received(CreateDriverEvent(4, now.AddMilliseconds(30), "Reset TDR occurred on GPUID:100"));
                    AssertTrue(SpinWait.SpinUntil(delegate { lock (titles) return titles.Count == 2; }, 5000),
                        "an error that becomes a reset is notified again");
                    lock (titles) AssertTrue(titles[1].StartsWith("顯示卡驅動剛才重置", StringComparison.Ordinal),
                        "the second notification reports the reset");

                    GpuIncident incident = module.GetIncidents()[0];
                    AssertEqual("Game", incident.Context.ForegroundApp, "the foreground app is recorded");
                    AssertTrue(incident.Context.RecentApps.Contains("Browser"), "earlier apps are recorded");
                }

                List<GpuIncidentContext> saved = GpuIncidentContextStore.Load(path);
                AssertEqual(1, saved.Count, "one detail record is saved per incident");
                AssertEqual("Game", saved[0].TopProcesses[0].Name, "video memory users survive a restart");
                AssertEqual(50L, saved[0].Commit.UsedBytes, "commit use survives a restart");
                File.WriteAllText(path, "{damaged");
                AssertEqual(0, GpuIncidentContextStore.Load(path).Count, "a damaged file does not stop the module");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void GpuGuardDoesNotNotifyForHistory()
        {
            string folder = CreateTestFolder();
            try
            {
                var source = new FakeGpuEventSource();
                source.History.Add(CreateDriverEvent(1, DateTime.Now.AddDays(-2), "Reset TDR occurred on GPUID:100"));
                var settings = new GpuGuardSettings();
                int notifications = 0;
                using (var module = new GpuGuardModule(settings, source, new FakeGpuTelemetry(),
                    Path.Combine(folder, "gpu-incidents.json"), 50))
                {
                    module.NotificationRequested += delegate { Interlocked.Increment(ref notifications); };
                    module.Start();
                    AssertEqual(1, module.GetIncidents().Count, "history is listed");
                    source.Received(CreateDriverEvent(2, DateTime.Now.AddHours(-3), "Error occurred on GPUID: 100"));
                    Thread.Sleep(250);
                    AssertEqual(0, notifications, "old events do not notify");
                    AssertTrue(module.StatusText.Contains("驅動重置 1 次"), "the status counts resets");

                    settings.Enabled = false;
                    module.ApplySettings();
                    AssertNull(source.Received, "turning the module off stops the subscription");
                }
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void GpuGuardSettingsPersist()
        {
            string folder = CreateTestFolder();
            try
            {
                var store = new SettingsStore(Path.Combine(folder, "settings.ini"));
                var settings = new AppSettings();
                AssertTrue(settings.GpuGuard.Enabled, "GPU Guard is on by default");
                settings.GpuGuard.Enabled = false;
                settings.GpuGuard.NotifyDriverEvents = false;
                settings.GpuGuard.WarnHighCommit = false;
                settings.GpuGuard.CommitWarningPercent = 88;
                settings.GpuGuard.WarnHighVram = true;
                settings.GpuGuard.VramWarningPercent = 77;
                store.Save(settings);
                GpuGuardSettings loaded = store.Load().GpuGuard;
                AssertFalse(loaded.Enabled, "the enabled state persists");
                AssertFalse(loaded.NotifyDriverEvents, "the notification choice persists");
                AssertFalse(loaded.WarnHighCommit, "the commit warning choice persists");
                AssertEqual(88, loaded.CommitWarningPercent, "the commit threshold persists");
                AssertTrue(loaded.WarnHighVram, "the video memory warning choice persists");
                AssertEqual(77, loaded.VramWarningPercent, "the video memory threshold persists");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void LauncherRemovesOldVersions()
        {
            string root = CreateTestFolder();
            try
            {
                string[] names = new string[6];
                for (int i = 0; i < names.Length; i++)
                {
                    names[i] = new string((char)(65 + i), 24);
                    string folder = Path.Combine(root, names[i]);
                    Directory.CreateDirectory(Path.Combine(folder, "Assets"));
                    File.WriteAllText(Path.Combine(folder, "Guard Center.exe"), "exe");
                    File.WriteAllText(Path.Combine(folder, "Assets", "file"), "data");
                }
                string state = Path.Combine(root, "State", "Shared");
                Directory.CreateDirectory(state);
                File.WriteAllText(Path.Combine(state, "settings.ini"), "settings");
                string unknown = Path.Combine(root, new string((char)48, 24));
                Directory.CreateDirectory(unknown);
                Directory.CreateDirectory(Path.Combine(root, new string((char)49, 24) + ".removing"));

                using (File.OpenRead(Path.Combine(root, names[1], "Guard Center.exe")))
                {
                    PackageCleanup.RemoveOldVersions(root, Path.Combine(root, names[5]));
                }

                AssertTrue(Directory.Exists(Path.Combine(root, names[5])), "the current version stays");
                AssertFalse(Directory.Exists(Path.Combine(root, names[4])), "the previous version is removed");
                AssertTrue(File.Exists(Path.Combine(root, names[1], "Assets", "file")),
                    "a version in use stays whole");
                AssertFalse(Directory.Exists(Path.Combine(root, names[0])), "the oldest version is removed");
                AssertFalse(Directory.Exists(Path.Combine(root, names[2])), "an older version is removed");
                AssertFalse(Directory.Exists(Path.Combine(root, names[3])), "an older version is removed");
                AssertTrue(File.Exists(Path.Combine(state, "settings.ini")), "settings stay");
                AssertTrue(Directory.Exists(unknown), "a folder without the program is not touched");
                AssertEqual(0, Directory.GetDirectories(root, "*.removing").Length, "no partial removal is left");
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        // A real process installs crash guard and dies from an unhandled exception. Each replacement
        // crashes too, so the restart limit is exercised with real processes as well.
        private static int RunCrashGuardRestartLiveTest()
        {
            string folder = CreateTestFolder();
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath, "crash-guard-crash-child")
                {
                    UseShellExecute = false
                };
                start.Environment["GUARD_CENTER_PORTABLE_DATA_ROOT"] = folder;
                using (Process child = Process.Start(start))
                {
                    child.WaitForExit(30000);
                    AssertTrue(child.HasExited && child.ExitCode != 0, "the child process crashes");
                }

                string marker = Path.Combine(folder, "Shared", "starts.txt");
                string log = Path.Combine(folder, "Shared", "Guard Center.log");
                Run("live crash restarts the process and a crash loop stops", delegate
                {
                    SpinWait.SpinUntil(delegate
                    {
                        try { return File.ReadAllText(log).Contains("Not restarting"); }
                        catch (IOException) { return false; }
                    }, 60000);
                    Thread.Sleep(1500);
                    string[] starts = File.ReadAllLines(marker);
                    foreach (string line in starts) Console.WriteLine("START " + line);
                    AssertEqual(1 + CrashGuard.MaximumRestarts, starts.Length,
                        "the original process and every allowed replacement started");
                    for (int i = 1; i < starts.Length; i++)
                    {
                        AssertTrue(starts[i].Contains("replacement=True previousExited=True"),
                            "a replacement waits until the crashed process is gone");
                    }
                    AssertTrue(File.ReadAllText(log).Contains("probe crash"), "the log keeps the crash details");
                });
            }
            finally
            {
                Directory.Delete(folder, true);
            }
            return failures == 0 ? 0 : 1;
        }

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);

        private static int RunCrashGuardCrashChild(string[] args)
        {
            SetErrorMode(0x0002); // SEM_NOGPFAULTERRORBOX: no crash dialog on the desktop.
            bool replacement = CrashGuard.WaitForCrashedInstance(args);
            int previousId;
            bool exited = true;
            if (CrashGuard.TryGetCrashedProcessId(args, out previousId))
            {
                try
                {
                    using (Process previous = Process.GetProcessById(previousId)) exited = previous.HasExited;
                }
                catch (ArgumentException)
                {
                }
            }
            AppPaths.EnsureRoot();
            File.AppendAllText(Path.Combine(AppPaths.SharedRoot, "starts.txt"), "pid=" + Environment.ProcessId
                + " replacement=" + replacement + " previousExited=" + exited + Environment.NewLine);
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            CrashGuard.Install(dispatcher);
            dispatcher.BeginInvoke(new Action(delegate { throw new InvalidOperationException("probe crash"); }));
            Dispatcher.Run();
            return 0;
        }

        // Draws the real page into an image without starting the modules that change the system.
        private static int RunGuardPageSnapshot(string path, int moduleIndex)
        {
            return WithMainWindow(delegate(MainWindow window, GpuGuardModule gpu, HealthGuardModule health)
            {
                if (moduleIndex == 11) window.ShowHealthGuard();
                else if (moduleIndex == 10) window.ShowGpuGuard();
                else typeof(MainWindow).GetMethod("RenderSettingsPage", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(window, null);
                var root = (System.Windows.FrameworkElement)window.Content;
                ((System.Windows.Controls.Panel)root).Background = window.Background;
                var until = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < until)
                {
                    root.Measure(new System.Windows.Size(1280, 1900));
                    root.Arrange(new System.Windows.Rect(0, 0, 1280, 1900));
                    root.UpdateLayout();
                    window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
                    Thread.Sleep(50);
                }
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 1900, 96, 96,
                    System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using (FileStream output = File.Create(path)) encoder.Save(output);
                Console.WriteLine("STATUS " + (moduleIndex == 11 ? health.StatusText : gpu.StatusText));
            });
        }

        // Uses the real window without showing it. The UAC part only reads the current status.
        private static int RunMainWindowPageTest()
        {
            Run("the version shows the build date and the short commit", delegate
            {
                AssertEqual("2026.12.22 (75957a9)", MainWindow.FormatVersion("2026.12.22+75957a93b2fe38f25a41"), "Git build");
                AssertEqual("2026.12.22", MainWindow.FormatVersion("2026.12.22"), "build outside Git");
            });
            return WithMainWindow(delegate(MainWindow window, GpuGuardModule gpu, HealthGuardModule health)
            {
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                FieldInfo selected = typeof(MainWindow).GetField("selectedModuleIndex", hidden);
                var title = (System.Windows.Controls.TextBlock)window.FindName("PageTitleText");
                var status = (System.Windows.Controls.TextBlock)window.FindName("StatusTextBlock");
                var page = (System.Windows.Controls.ScrollViewer)window.FindName("ContentScrollViewer");
                FieldInfo field = typeof(MainWindow).GetField("textCardBox", hidden);
                InnerScrollMouseWheelBehavior.Initialize();
                Run("driver events are selectable text that copies as shown and lets the page scroll", delegate
                {
                    var time = new DateTime(2026, 12, 15, 16, 50, 28);
                    List<GpuIncident> incidents = GpuIncidentBuilder.Build(new[]
                    {
                        CreateDriverEvent(1, time, "Error occurred on GPUID: 100"),
                        CreateDriverEvent(2, time.AddDays(1), "GpuRcReset TDR occurred on GPUID:100"),
                        CreateDriverEvent(3, time.AddDays(1).AddSeconds(3), "Reset TDR occurred on GPUID:100")
                    }, null);
                    var box = window.CreateSelectableText(MainWindow.FormatGpuGuardLines(incidents));
                    var panel = new System.Windows.Controls.StackPanel();
                    panel.Children.Add(box);
                    panel.Measure(new System.Windows.Size(600, 2000));
                    panel.Arrange(new System.Windows.Rect(0, 0, 600, 2000));
                    box.SelectAll();
                    AssertEqual(MainWindow.FormatGpuGuardReport(incidents), box.Selection.Text.TrimEnd(), "selected text");
                    bool reachedPage = false;
                    panel.MouseWheel += delegate { reachedPage = true; };
                    RaiseWheel(box, -120);
                    AssertTrue(reachedPage, "the wheel scrolls the page");
                });
                Run("a long driver event list scrolls inside its card and keeps the wheel at both ends", delegate
                {
                    MethodInfo addEvent = typeof(GpuGuardModule).GetMethod("OnDriverEvent", hidden);
                    DateTime oldest = DateTime.Now.AddDays(-50);
                    for (int i = 0; i < 60; i++)
                    {
                        addEvent.Invoke(gpu, new object[] { CreateDriverEvent(long.MaxValue - i,
                            oldest.AddHours(i), "Error occurred on GPUID: 100") });
                    }
                    window.ShowGpuGuard();
                    LayOutWindow(window, 900);
                    var box = (System.Windows.Controls.RichTextBox)field.GetValue(window);
                    double tall = box.ActualHeight;
                    AssertTrue(tall > 200 && tall <= page.ViewportHeight * 0.7 + 1, "the list height is limited: " + tall);
                    AssertTrue(box.ExtentHeight > box.ViewportHeight, "the list can scroll");

                    LayOutWindow(window, 600);
                    AssertTrue(box.ActualHeight < tall, "a smaller window makes the list smaller");

                    bool reachedPage = false;
                    ((System.Windows.UIElement)box.Parent).MouseWheel += delegate { reachedPage = true; };
                    RaiseWheel(box, -120);
                    LayOutWindow(window, 600);
                    AssertTrue(box.VerticalOffset > 0 && !reachedPage, "the wheel scrolls the list first");

                    double offset = box.VerticalOffset;
                    window.RefreshGpuGuardUi();
                    LayOutWindow(window, 600);
                    var refreshed = (System.Windows.Controls.RichTextBox)field.GetValue(window);
                    AssertTrue(!ReferenceEquals(box, refreshed), "the refresh draws the list again");
                    AssertTrue(Math.Abs(refreshed.VerticalOffset - offset) < 1, "a refresh keeps the position in the list: "
                        + offset + " -> " + refreshed.VerticalOffset);

                    AssertWheelStaysInside(window, refreshed);
                });
                Run("a long Health Guard list has the same height limit and keeps the wheel", delegate
                {
                    MethodInfo addEvent = typeof(HealthGuardModule).GetMethod("AddEventNoLock", hidden);
                    long id = long.MaxValue;
                    foreach (HealthRule rule in HealthRules.All)
                    {
                        foreach (KeyValuePair<string, int[]> source in rule.Events)
                        {
                            for (int i = 0; i < 5; i++)
                            {
                                addEvent.Invoke(health, new object[] { CreateSystemEvent(id--,
                                    DateTime.Now.AddDays(-1).AddMinutes(i), source.Key, source.Value[0]) });
                            }
                        }
                    }
                    window.ShowHealthGuard();
                    LayOutWindow(window, 600);
                    var box = (System.Windows.Controls.RichTextBox)field.GetValue(window);
                    AssertTrue(box.ActualHeight > 200 && box.ActualHeight <= page.ViewportHeight * 0.7 + 1,
                        "the list height is limited: " + box.ActualHeight);
                    AssertTrue(box.ExtentHeight > box.ViewportHeight, "the list can scroll");
                    AssertWheelStaysInside(window, box);
                });
                Run("a list box keeps the wheel at both ends, and a short one lets the page scroll", delegate
                {
                    AssertTrue(!ListBoxPassesWheel(40, true, 120), "start of a long list");
                    AssertTrue(!ListBoxPassesWheel(40, false, -120), "end of a long list");
                    AssertTrue(ListBoxPassesWheel(1, true, -120), "short list");
                });
                Run("a finished VSR action leaves the page that is open now alone", delegate
                {
                    selected.SetValue(window, 9);
                    var finish = new TaskCompletionSource<VsrGuardActionResult>();
                    var action = (Task)typeof(MainWindow).GetMethod("RunVsrGuardActionAsync", hidden).Invoke(window,
                        new object[] { new Func<Task<VsrGuardActionResult>>(delegate { return finish.Task; }) });
                    AssertEqual("VSR Guard", title.Text, "the running action shows its page");
                    window.ShowHealthGuard();
                    finish.SetResult(new VsrGuardActionResult { Success = true, Message = "done" });
                    PumpUntil(action, 5000);
                    AssertEqual("Health Guard", title.Text, "page after the action finished");
                });
                Run("a UAC status that arrives late leaves the status line of another page alone", delegate
                {
                    selected.SetValue(window, 7);
                    typeof(MainWindow).GetField("uacGuardModule", hidden).SetValue(window, new UacGuardModule());
                    typeof(MainWindow).GetMethod("BeginUacGuardRefresh", hidden).Invoke(window, null);
                    window.ShowHealthGuard();
                    string expected = status.Text;
                    FieldInfo result = typeof(MainWindow).GetField("uacGuardStatus", hidden);
                    var watch = Stopwatch.StartNew();
                    while (result.GetValue(window) == null && watch.ElapsedMilliseconds < 30000) PumpDispatcher(100);
                    AssertTrue(result.GetValue(window) != null, "the status was read");
                    PumpDispatcher(100);
                    AssertEqual(expected, status.Text, "status line");
                });
            });
        }

        private static void LayOutWindow(MainWindow window, double height)
        {
            var root = (System.Windows.FrameworkElement)window.Content;
            root.Measure(new System.Windows.Size(1280, height));
            root.Arrange(new System.Windows.Rect(0, 0, 1280, height));
            root.UpdateLayout();
            PumpDispatcher(50);
            root.UpdateLayout();
        }

        // The Display Guard page has such a list inside the scrolling page.
        private static bool ListBoxPassesWheel(int items, bool atStart, int delta)
        {
            var list = new System.Windows.Controls.ListBox { Height = 100 };
            for (int i = 0; i < items; i++) list.Items.Add("item " + i);
            var panel = new System.Windows.Controls.StackPanel();
            panel.Children.Add(list);
            panel.Measure(new System.Windows.Size(600, 2000));
            panel.Arrange(new System.Windows.Rect(0, 0, 600, 2000));
            System.Windows.DependencyObject viewer = list;
            while (!(viewer is System.Windows.Controls.ScrollViewer))
                viewer = System.Windows.Media.VisualTreeHelper.GetChild(viewer, 0);
            if (!atStart) ((System.Windows.Controls.ScrollViewer)viewer).ScrollToEnd();
            panel.UpdateLayout();
            bool reachedPage = false;
            panel.MouseWheel += delegate { reachedPage = true; };
            RaiseWheel((System.Windows.Controls.Control)viewer, delta);
            return reachedPage;
        }

        private static void AssertWheelStaysInside(MainWindow window, System.Windows.Controls.RichTextBox box)
        {
            bool reachedPage = false;
            ((System.Windows.UIElement)box.Parent).MouseWheel += delegate { reachedPage = true; };
            box.ScrollToEnd();
            LayOutWindow(window, 600);
            RaiseWheel(box, -120);
            AssertTrue(!reachedPage, "the page does not move at the end of the list");
            box.ScrollToHome();
            LayOutWindow(window, 600);
            RaiseWheel(box, 120);
            AssertTrue(!reachedPage, "the page does not move at the start of the list");
        }

        private static void RaiseWheel(System.Windows.Controls.Control box, int delta)
        {
            var content = (System.Windows.UIElement)System.Windows.Media.VisualTreeHelper.GetChild(box, 0);
            content.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, delta)
            {
                RoutedEvent = System.Windows.UIElement.MouseWheelEvent
            });
        }

        private static void PumpUntil(Task task, int timeoutMilliseconds)
        {
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted && watch.ElapsedMilliseconds < timeoutMilliseconds) PumpDispatcher(20);
            AssertTrue(task.IsCompleted, "the operation ended in time");
            task.GetAwaiter().GetResult();
        }

        private static void PumpDispatcher(int milliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
            timer.Tick += delegate
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        private static int WithMainWindow(Action<MainWindow, GpuGuardModule, HealthGuardModule> use)
        {
            // The real App class would run the normal startup: it activates a running Guard Center or,
            // without one, starts every module. A plain application only needs the same theme.
            var app = new System.Windows.Application
            {
                ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
            };
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary
            {
                Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark
            });
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            // Without a running message loop, await would not return to the window thread.
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var settings = new AppSettings();
            var controller = (GuardCenterController)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(GuardCenterController));
            typeof(GuardCenterController).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(controller, settings);
            string folder = CreateTestFolder();
            using (var audio = new AudioZeroModule(settings.Audio))
            using (var gameHelper = new GameHelperModule(settings.GameHelper))
            using (var display = new DisplayGuardModule(settings.DisplayGuard, delegate { }))
            using (var power = new PowerGuardModule(settings.PowerGuard))
            using (var gpu = new GpuGuardModule(settings.GpuGuard, new WindowsGpuEventSource(),
                new WindowsGpuTelemetry(), Path.Combine(folder, "gpu-incidents.json"), 8000))
            using (var health = new HealthGuardModule(settings.HealthGuard,
                new WindowsSystemEventSource("Health Guard", HealthRules.CreateSelector()),
                new WindowsPortUsageReader(), Path.Combine(folder, "health-guard.json")))
            {
                health.Start();
                // Sample details show how a newly recorded incident looks beside the real history.
                GpuSnapshot sample = gpu.CaptureSnapshot();
                GpuIncidentContextStore.Save(Path.Combine(folder, "gpu-incidents.json"),
                    new List<GpuIncidentContext>
                    {
                        new GpuIncidentContext
                        {
                            Time = new WindowsGpuEventSource().ReadSince(GpuGuardModule.HistoryAge)[0].Time,
                            ForegroundApp = "SampleApp", RecentApps = new List<string> { "chrome" },
                            VramUsedBytes = sample.VramUsedBytes, VramTotalBytes = sample.VramTotalBytes,
                            TemperatureCelsius = sample.TemperatureCelsius, PowerWatts = sample.PowerWatts,
                            Commit = sample.Commit, TopProcesses = sample.TopProcesses
                        }
                    });
                gpu.Start();
                var window = new MainWindow(controller, settings, audio, new AudioMixerModule(settings.AudioMixer),
                    new DeviceGuardModule(), new KeyboardGuardModule(settings.Keyboard), gameHelper,
                    new AppGuardModule(), new LinkGuardModule(settings.LinkGuard), display,
                    new VsrGuardModule(), gpu, health, power);
                use(window, gpu, health);
            }
            Directory.Delete(folder, true);
            app.Shutdown();
            return failures == 0 ? 0 : 1;
        }

        // Reads the real event log and GPU; run it by name on a computer with an NVIDIA GPU.
        private static int RunGpuGuardLiveTest()
        {
            Run("live driver event subscription and history agree", delegate
            {
                List<GpuDriverEvent> history;
                var replayed = new List<GpuDriverEvent>();
                using (var source = new WindowsGpuEventSource(true))
                {
                    history = source.ReadSince(GpuGuardModule.HistoryAge);
                    source.Start(delegate(GpuDriverEvent item) { lock (replayed) replayed.Add(item); });
                    SpinWait.SpinUntil(delegate { lock (replayed) return replayed.Count >= history.Count; }, 10000);
                }
                foreach (GpuIncident incident in GpuIncidentBuilder.Build(history, null))
                {
                    Console.WriteLine("INCIDENT " + incident.Start.ToString("yyyy-MM-dd HH:mm:ss") + " reset="
                        + incident.IsReset + " events=" + incident.EventCount + " " + string.Join(" / ", incident.Messages));
                }
                Console.WriteLine("HISTORY=" + history.Count + " REPLAYED=" + replayed.Count);
                AssertTrue(replayed.Count >= history.Count, "the subscription delivers the logged events");
            });
            Run("live GPU status is complete", delegate
            {
                var telemetry = new WindowsGpuTelemetry();
                GpuSnapshot snapshot = null;
                for (int i = 0; i < 3; i++)
                {
                    var watch = Stopwatch.StartNew();
                    snapshot = telemetry.Capture(true);
                    long full = watch.ElapsedMilliseconds;
                    watch.Restart();
                    telemetry.GetForegroundApp();
                    telemetry.ReadCommit();
                    Console.WriteLine("CAPTURE_MS=" + full + " BACKGROUND_SAMPLE_MS="
                        + watch.Elapsed.TotalMilliseconds.ToString("0.00"));
                }
                Console.WriteLine("GPU=" + snapshot.AdapterName + " DRIVER=" + snapshot.DriverVersion + " VRAM="
                    + snapshot.VramUsedBytes + "/" + snapshot.VramTotalBytes + " TEMP=" + snapshot.TemperatureCelsius
                    + " POWER=" + snapshot.PowerWatts + " UTIL=" + snapshot.UtilizationPercent);
                Console.WriteLine("COMMIT=" + snapshot.Commit.UsedBytes + "/" + snapshot.Commit.LimitBytes
                    + " FOREGROUND=" + snapshot.ForegroundApp);
                Console.WriteLine("TOP_VRAM=" + GpuGuardModule.FormatProcesses(snapshot.TopProcesses));
                Console.WriteLine("TOP_COMMIT=" + GpuGuardModule.FormatProcesses(telemetry.GetTopCommitProcesses(3)));
                AssertTrue(snapshot.AdapterFound && snapshot.VramTotalBytes > 0, "the adapter is found");
                AssertTrue(snapshot.VramUsedBytes > 0, "used video memory is read");
                AssertTrue(snapshot.TemperatureCelsius > 0, "the temperature is read");
                AssertTrue(snapshot.TopProcesses.Count > 0, "processes using video memory are read");
                AssertTrue(snapshot.TopProcesses[0].Bytes <= snapshot.VramUsedBytes,
                    "one process cannot use more video memory than the whole adapter");
                AssertTrue(snapshot.Commit.UsedBytes > 0, "commit use is read");
            });
            return failures == 0 ? 0 : 1;
        }
    }
}
