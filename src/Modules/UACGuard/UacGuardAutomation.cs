using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace GuardCenter
{
    // The automatic check runs every few seconds. The full lookup starts PowerShell and WMI, so it
    // only runs again when a Codex or ChatGPT process has started or ended.
    internal sealed class CodexAppServerLookup
    {
        private readonly Func<List<int>> readCandidates;
        private readonly Func<Task<int>> lookup;
        private List<int> lastCandidates;
        private int lastResult;

        public CodexAppServerLookup(Func<List<int>> readCandidates, Func<Task<int>> lookup)
        {
            this.readCandidates = readCandidates;
            this.lookup = lookup;
        }

        public async Task<int> GetAsync()
        {
            List<int> candidates = readCandidates();
            if (candidates.Count == 0)
            {
                lastCandidates = null;
                return 0;
            }
            if (lastCandidates != null && HaveSameItems(lastCandidates, candidates))
            {
                return lastResult;
            }

            lastCandidates = null;
            lastResult = await lookup();
            lastCandidates = candidates;
            return lastResult;
        }

        // The app server is codex.exe, started by ChatGPT.exe. Without codex.exe there is no server.
        public static List<int> ReadCandidateProcessIds()
        {
            var result = new List<int>();
            bool serverFound = false;
            Process[] processes = Process.GetProcesses();
            for (int i = 0; i < processes.Length; i++)
            {
                using (processes[i])
                {
                    string name;
                    try
                    {
                        name = processes[i].ProcessName;
                    }
                    catch (InvalidOperationException)
                    {
                        // The process has ended.
                        continue;
                    }
                    bool server = string.Equals(name, "codex", StringComparison.OrdinalIgnoreCase);
                    if (server || string.Equals(name, "ChatGPT", StringComparison.OrdinalIgnoreCase))
                    {
                        serverFound |= server;
                        result.Add(processes[i].Id);
                    }
                }
            }
            if (!serverFound)
            {
                result.Clear();
            }
            result.Sort();
            return result;
        }

        private static bool HaveSameItems(List<int> left, List<int> right)
        {
            if (left.Count != right.Count)
            {
                return false;
            }
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i] != right[i]) return false;
            }
            return true;
        }
    }

    // A failed authorization ends the previous session and starts several programs, so a lasting
    // problem must not repeat it every few seconds.
    internal sealed class RetryBackoff
    {
        private readonly TimeSpan first;
        private readonly TimeSpan maximum;
        private readonly object sync = new object();
        private TimeSpan delay;
        private DateTime failedAt;

        public RetryBackoff(TimeSpan first, TimeSpan maximum)
        {
            this.first = first;
            this.maximum = maximum;
        }

        public bool ShouldTry(DateTime now)
        {
            lock (sync)
            {
                // A clock that was set back must not block the next attempt.
                return delay == TimeSpan.Zero || now < failedAt || now - failedAt >= delay;
            }
        }

        public void Failed(DateTime now)
        {
            lock (sync)
            {
                delay = delay == TimeSpan.Zero ? first : delay + delay;
                if (delay > maximum) delay = maximum;
                failedAt = now;
            }
        }

        public void Reset()
        {
            lock (sync) delay = TimeSpan.Zero;
        }
    }
}