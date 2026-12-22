using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GuardCenter
{
    // Finds running executables by path. Listing process ids costs about 0.05 ms, while opening
    // every process costs several milliseconds, so known ids are not opened again.
    internal sealed class RunningProcessScanner
    {
        internal const int FullRefreshSeconds = 30;
        private readonly object syncRoot = new object();
        private readonly Dictionary<uint, string> knownPaths = new Dictionary<uint, string>();
        private readonly HashSet<uint> aliveIds = new HashSet<uint>();
        private uint[] processIds = new uint[1024];
        private long fullRefreshAt;

        internal int LastOpenedCount { get; private set; }

        public Dictionary<uint, string> Scan(HashSet<string> executablePaths)
        {
            var result = new Dictionary<uint, string>();
            executablePaths.Remove(string.Empty);
            if (executablePaths.Count == 0)
            {
                return result;
            }

            lock (syncRoot)
            {
                // Windows can give the id of an ended process to a new one between two scans.
                long now = Environment.TickCount64;
                if (now >= fullRefreshAt)
                {
                    knownPaths.Clear();
                    fullRefreshAt = now + FullRefreshSeconds * 1000L;
                }

                LastOpenedCount = 0;
                aliveIds.Clear();
                int count = ReadProcessIds();
                for (int i = 0; i < count; i++)
                {
                    uint processId = processIds[i];
                    if (processId == 0)
                    {
                        continue;
                    }
                    aliveIds.Add(processId);

                    string path;
                    bool known = knownPaths.TryGetValue(processId, out path);
                    if (known && !executablePaths.Contains(path))
                    {
                        continue;
                    }

                    // A match is read again, so an ended app is never reported as running.
                    if (!TryReadPath(processId, out path))
                    {
                        knownPaths.Remove(processId);
                        continue;
                    }
                    knownPaths[processId] = path;
                    if (executablePaths.Contains(path))
                    {
                        result[processId] = path;
                    }
                }

                if (knownPaths.Count > aliveIds.Count)
                {
                    RemoveEndedProcesses();
                }
                return result;
            }
        }

        // A process that Windows does not let Guard Center open gets an empty path, which never
        // matches a rule. Other failures are temporary, so they are tried again at the next scan.
        private bool TryReadPath(uint processId, out string path)
        {
            LastOpenedCount++;
            int error;
            if (GameInputLanguageNative.TryGetProcessPath(processId, out path, out error))
            {
                path = AppIdentityService.NormalizeExecutablePath(path) ?? string.Empty;
                return true;
            }
            path = string.Empty;
            return error == GameInputLanguageNative.ErrorAccessDenied;
        }

        private void RemoveEndedProcesses()
        {
            var ended = new List<uint>();
            foreach (uint processId in knownPaths.Keys)
            {
                if (!aliveIds.Contains(processId))
                {
                    ended.Add(processId);
                }
            }
            for (int i = 0; i < ended.Count; i++)
            {
                knownPaths.Remove(ended[i]);
            }
        }

        private int ReadProcessIds()
        {
            while (true)
            {
                int bytes;
                if (!EnumProcesses(processIds, processIds.Length * sizeof(uint), out bytes))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                int count = bytes / sizeof(uint);
                if (count < processIds.Length)
                {
                    return count;
                }
                // A full buffer means that the list may be incomplete.
                processIds = new uint[processIds.Length * 2];
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "K32EnumProcesses", SetLastError = true)]
        private static extern bool EnumProcesses([Out] uint[] processIds, int size, out int needed);
    }
}