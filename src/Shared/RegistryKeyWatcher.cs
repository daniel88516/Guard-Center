using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace GuardCenter
{
    // Windows signals when a value of the key changes, so waiting costs no CPU time.
    internal sealed class RegistryKeyWatcher : IDisposable
    {
        private const uint NotifyValueChange = 0x00000004;
        // Without this flag Windows ends the request when the thread that made it ends.
        private const uint NotifyThreadAgnostic = 0x10000000;

        private readonly object sync = new object();
        private readonly Action changed;
        private readonly RegistryKey key;
        private readonly AutoResetEvent signal = new AutoResetEvent(false);
        private RegisteredWaitHandle wait;
        private bool active;
        private bool disposed;

        private RegistryKeyWatcher(RegistryKey key, Action changed)
        {
            this.key = key;
            this.changed = changed;
        }

        // False after the key was deleted; a new watcher is needed then.
        public bool IsActive
        {
            get { lock (sync) return active && !disposed; }
        }

        // Returns null when the key does not exist or cannot be watched.
        public static RegistryKeyWatcher TryCreate(RegistryKey root, string path, Action changed)
        {
            RegistryKey key = root.OpenSubKey(path, false);
            if (key == null)
            {
                return null;
            }
            var watcher = new RegistryKeyWatcher(key, changed);
            if (!watcher.Start())
            {
                watcher.Dispose();
                return null;
            }
            return watcher;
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
                active = false;
                if (wait != null)
                {
                    wait.Unregister(null);
                }
                key.Dispose();
                signal.Dispose();
            }
        }

        private bool Start()
        {
            lock (sync)
            {
                active = Request();
                if (active)
                {
                    wait = ThreadPool.RegisterWaitForSingleObject(signal, OnSignal, null, Timeout.Infinite, false);
                }
                return active;
            }
        }

        private bool Request()
        {
            return RegNotifyChangeKeyValue(key.Handle, false, NotifyValueChange | NotifyThreadAgnostic,
                signal.SafeWaitHandle, true) == 0;
        }

        private void OnSignal(object state, bool timedOut)
        {
            lock (sync)
            {
                if (disposed || !active)
                {
                    return;
                }
                // Ask for the next change before the callback reads the value, so none is missed.
                active = Request();
            }
            changed();
        }

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key,
            [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter, SafeWaitHandle signal,
            [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
    }
}