using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

namespace GuardCenter
{
    // Keeps the tray application alive when the desktop compositor restarts, and brings it back
    // after any other unhandled managed exception. Native faults (access violation, stack
    // overflow, FailFast) never reach these handlers.
    internal static class CrashGuard
    {
        internal const string RestartSwitch = "--restarted-after-crash";
        // DWM_E_COMPOSITIONDISABLED. WPF's WindowChrome extends the glass frame while handling
        // WM_DWMCOMPOSITIONCHANGED, which fails this way when a GPU reset restarts the compositor.
        internal const int CompositionDisabled = unchecked((int)0x80263001);
        internal const int MaximumRestarts = 3;
        internal static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);

        private const int PreviousInstanceTimeoutMilliseconds = 30000;
        private const int MaximumChromeAttempts = 6;
        private static int installed;
        private static int restartStarted;
        private static int chromeRefreshPending;

        private static string RestartHistoryPath
        {
            get { return Path.Combine(AppPaths.SharedRoot, "crash-restarts.txt"); }
        }

        public static void Install(Dispatcher dispatcher)
        {
            if (Interlocked.Exchange(ref installed, 1) != 0)
            {
                return;
            }

            AttachDispatcher(dispatcher, delegate { ScheduleWindowChromeRefresh(dispatcher, 1); });
            System.Windows.Forms.Application.ThreadException += delegate(object sender,
                ThreadExceptionEventArgs e)
            {
                AppLog.Write("Crash Guard", "Windows Forms callback failed; Guard Center keeps running: "
                    + e.Exception);
            };
            TaskScheduler.UnobservedTaskException += delegate(object sender,
                UnobservedTaskExceptionEventArgs e)
            {
                AppLog.WriteRepeating("Crash Guard", "task:" + e.Exception.GetBaseException().Message,
                    "Background task failed: " + e.Exception);
                e.SetObserved();
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender,
                UnhandledExceptionEventArgs e)
            {
                AppLog.Write("Crash Guard", "Unhandled exception, Guard Center is closing: "
                    + e.ExceptionObject);
                if (e.IsTerminating)
                {
                    TryRestart();
                }
            };
        }

        internal static void AttachDispatcher(Dispatcher dispatcher, Action compositionRecovered)
        {
            dispatcher.UnhandledException += delegate(object sender,
                DispatcherUnhandledExceptionEventArgs e)
            {
                if (!IsCompositionFailure(e.Exception))
                {
                    return;
                }

                e.Handled = true;
                AppLog.WriteRepeating("Crash Guard", "composition",
                    "Desktop composition restarted; ignored the window frame failure: " + e.Exception);
                compositionRecovered();
            };
        }

        internal static bool IsCompositionFailure(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is COMException && current.HResult == CompositionDisabled)
                {
                    return true;
                }
            }
            return false;
        }

        // The failed call leaves the custom frame half applied, so apply it again once the
        // compositor is back.
        private static void ScheduleWindowChromeRefresh(Dispatcher dispatcher, int attempt)
        {
            if (attempt == 1 && Interlocked.Exchange(ref chromeRefreshPending, 1) != 0)
            {
                return;
            }

            var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2 * attempt)
            };
            timer.Tick += delegate
            {
                timer.Stop();
                if (RefreshWindowChrome() || attempt >= MaximumChromeAttempts)
                {
                    Interlocked.Exchange(ref chromeRefreshPending, 0);
                    return;
                }
                ScheduleWindowChromeRefresh(dispatcher, attempt + 1);
            };
            timer.Start();
        }

        private static bool RefreshWindowChrome()
        {
            if (Application.Current == null)
            {
                return true;
            }

            bool succeeded = true;
            foreach (Window window in Application.Current.Windows)
            {
                try
                {
                    WindowChrome chrome = WindowChrome.GetWindowChrome(window);
                    if (chrome != null)
                    {
                        WindowChrome.SetWindowChrome(window, (WindowChrome)chrome.Clone());
                    }
                }
                catch (Exception ex)
                {
                    succeeded = false;
                    AppLog.WriteRepeating("Crash Guard", "chrome-refresh",
                        "Reapplying the window frame failed: " + ex.Message);
                }
            }
            return succeeded;
        }

        private static void TryRestart()
        {
            if (Interlocked.Exchange(ref restartStarted, 1) != 0)
            {
                return;
            }

            try
            {
                DateTime now = DateTime.UtcNow;
                List<DateTime> history = ReadRestartHistory(RestartHistoryPath);
                if (!IsRestartAllowed(history, now))
                {
                    AppLog.Write("Crash Guard", "Not restarting: " + MaximumRestarts
                        + " restarts already happened within " + RestartWindow.TotalMinutes + " minutes.");
                    return;
                }

                history.Add(now);
                WriteRestartHistory(RestartHistoryPath, history, now);

                // The running image is started directly, not the portable launcher: the inherited
                // environment keeps the same settings and the exact version that was running.
                var start = new ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppPaths.Root
                };
                start.ArgumentList.Add("--minimized");
                start.ArgumentList.Add(RestartSwitch);
                start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                using (Process process = Process.Start(start))
                {
                    AppLog.Write("Crash Guard", "Started a replacement process"
                        + (process == null ? "." : " (PID " + process.Id + ")."));
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("Crash Guard", "Automatic restart failed: " + ex);
            }
        }

        internal static bool IsRestartAllowed(IList<DateTime> historyUtc, DateTime nowUtc)
        {
            int recent = 0;
            for (int i = 0; i < historyUtc.Count; i++)
            {
                if (historyUtc[i] <= nowUtc && nowUtc - historyUtc[i] < RestartWindow)
                {
                    recent++;
                }
            }
            return recent < MaximumRestarts;
        }

        internal static List<DateTime> ReadRestartHistory(string path)
        {
            var result = new List<DateTime>();
            if (!File.Exists(path))
            {
                return result;
            }

            foreach (string line in File.ReadAllLines(path))
            {
                DateTime value;
                if (DateTime.TryParseExact(line.Trim(), "o", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out value))
                {
                    result.Add(value.ToUniversalTime());
                }
            }
            return result;
        }

        internal static void WriteRestartHistory(string path, IList<DateTime> historyUtc, DateTime nowUtc)
        {
            var lines = new List<string>();
            for (int i = 0; i < historyUtc.Count; i++)
            {
                if (nowUtc - historyUtc[i] < RestartWindow)
                {
                    lines.Add(historyUtc[i].ToString("o", CultureInfo.InvariantCulture));
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllLines(path, lines);
        }

        internal static bool TryGetCrashedProcessId(string[] args, out int processId)
        {
            processId = 0;
            for (int i = 0; args != null && i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], RestartSwitch, StringComparison.OrdinalIgnoreCase))
                {
                    return int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture,
                        out processId) && processId > 0;
                }
            }
            return false;
        }

        // The crashed process keeps the single-instance mutex until Windows Error Reporting
        // finishes with it, so the replacement waits before claiming the mutex.
        public static bool WaitForCrashedInstance(string[] args)
        {
            int processId;
            if (!TryGetCrashedProcessId(args, out processId))
            {
                return false;
            }

            try
            {
                using (Process previous = Process.GetProcessById(processId))
                {
                    if (!previous.WaitForExit(PreviousInstanceTimeoutMilliseconds))
                    {
                        AppLog.Write("Crash Guard", "The crashed process " + processId
                            + " is still closing after " + PreviousInstanceTimeoutMilliseconds / 1000 + " seconds.");
                    }
                }
            }
            catch (ArgumentException)
            {
                // It has already exited.
            }
            catch (Exception ex)
            {
                AppLog.Write("Crash Guard", "Waiting for the crashed process failed: " + ex.Message);
            }
            return true;
        }
    }
}
