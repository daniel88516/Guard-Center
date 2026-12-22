using System;
using System.Runtime;
using System.Threading;

namespace GuardCenter
{
    // The startup scans and an opened window leave tens of megabytes of free heap that .NET keeps
    // for later use. Guard Center is idle most of the time, so it returns that memory to Windows
    // once after each of these phases. There is no periodic collection.
    internal sealed class MemoryTrimmer : IDisposable
    {
        internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan WindowHiddenDelay = TimeSpan.FromSeconds(20);
        private readonly Timer timer;
        private readonly Action trim;

        public MemoryTrimmer()
            : this(Trim)
        {
        }

        internal MemoryTrimmer(Action trim)
        {
            this.trim = trim;
            timer = new Timer(Timer_Tick, null, Timeout.Infinite, Timeout.Infinite);
        }

        // A new request replaces the pending one.
        public void Schedule(TimeSpan delay)
        {
            Change(delay);
        }

        public void Cancel()
        {
            Change(Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            timer.Dispose();
        }

        private void Change(TimeSpan delay)
        {
            try
            {
                timer.Change(delay, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Timer_Tick(object state)
        {
            try
            {
                trim();
            }
            catch (Exception ex)
            {
                AppLog.WriteRepeating("Guard Center", "memory-trim", "Memory trim failed: " + ex.Message);
            }
        }

        private static void Trim()
        {
            // Released COM objects and icons are freed by finalizers, so the second pass removes them.
            GC.Collect(2, GCCollectionMode.Forced, true, false);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        }
    }
}