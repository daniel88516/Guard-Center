using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace GuardCenter
{
    internal enum AudioZeroDeviceEvent
    {
        DeviceStateChanged,
        DeviceAdded,
        DeviceRemoved,
        DefaultRenderChanged,
        PropertyChanged
    }

    internal enum AudioZeroEventAction
    {
        Ignore,
        CheckTopology,
        ZeroImmediately
    }

    internal static class AudioZeroEventPolicy
    {
        public static AudioZeroEventAction Resolve(AudioZeroDeviceEvent deviceEvent,
            bool reactToPropertyChanges, uint newDeviceState = DeviceStateMask.Active)
        {
            if (deviceEvent == AudioZeroDeviceEvent.PropertyChanged)
            {
                return reactToPropertyChanges
                    ? AudioZeroEventAction.CheckTopology
                    : AudioZeroEventAction.Ignore;
            }

            if (deviceEvent == AudioZeroDeviceEvent.DeviceStateChanged
                && (newDeviceState & DeviceStateMask.Active) == 0)
            {
                return AudioZeroEventAction.CheckTopology;
            }

            return AudioZeroEventAction.ZeroImmediately;
        }

        // Windows reports microphones through the same callback as speakers.
        public static bool IsCaptureEndpointId(string deviceId)
        {
            return deviceId != null && deviceId.StartsWith("{0.0.1.", StringComparison.Ordinal);
        }
    }

    internal sealed class AudioZeroModule : IDisposable
    {
        private const string LogArea = "Audio Guard";
        private const string SafetyCheckSource = "safety-check";
        private readonly object zeroLock = new object();
        private readonly object registrationLock = new object();
        // Windows reports every endpoint change through the callback. This slow check only
        // covers a callback that stopped arriving, so it must stay rare: one read costs about
        // 2 ms of CPU time.
        private readonly System.Windows.Forms.Timer safetyTimer;
        private readonly NotificationClient notificationClient;
        private Guid eventContext = new Guid("6B612612-0E8A-45F7-B55F-AFB39F9328DD");
        private IMMDeviceEnumerator notificationEnumerator;
        private AudioZeroSettings settings;
        private bool disposed;
        private bool running;
        private int pendingZero;
        private int zeroRequestVersion;
        private int checkingTopology;
        private int topologyCheckRequested;
        private bool topologyReadFailed;
        private volatile string lastTopologySignature;
        private string lastStatus = "Audio Zero Guard idle.";

        public event EventHandler StatusChanged;

        public AudioZeroModule(AudioZeroSettings settings)
        {
            this.settings = settings.Clone();
            notificationClient = new NotificationClient(this);

            safetyTimer = new System.Windows.Forms.Timer();
            safetyTimer.Interval = GetSafetyCheckMilliseconds(this.settings.SafetyCheckSeconds);
            safetyTimer.Tick += delegate { QueueTopologyCheck(SafetyCheckSource, false); };
        }

        public string StatusText
        {
            get { return lastStatus; }
        }

        public void Start()
        {
            if (disposed || running)
            {
                return;
            }

            running = true;
            lastStatus = "Audio Zero Guard starting.";
            Log("Starting Audio Zero Guard.");

            try
            {
                RegisterForAudioEvents();
                safetyTimer.Interval = GetSafetyCheckMilliseconds(settings.SafetyCheckSeconds);
                safetyTimer.Start();
                QueueTopologyCheck("initial", true);
                if (settings.ZeroOnEnable)
                {
                    ScheduleZero("guard-enabled");
                }
                SetStatus("Audio Zero Guard running.");
            }
            catch (Exception ex)
            {
                SetStatus("Audio Zero Guard failed to start: " + ex.Message);
                Log("Start failed: " + ex.Message);
            }
        }

        public void Stop()
        {
            if (!running)
            {
                return;
            }

            running = false;
            safetyTimer.Stop();
            UnregisterForAudioEvents();
            lastTopologySignature = null;
            SetStatus("Audio Zero Guard disabled.");
            Log("Stopped Audio Zero Guard.");
        }

        public void ApplySettings(AudioZeroSettings newSettings)
        {
            settings = newSettings.Clone();
            safetyTimer.Interval = GetSafetyCheckMilliseconds(settings.SafetyCheckSeconds);

            if (settings.Enabled)
            {
                Start();
            }
            else
            {
                Stop();
            }
        }

        public void ZeroNow(string reason)
        {
            ScheduleZero(reason);
        }

        public void OnAudioDeviceChanged(AudioZeroDeviceEvent deviceEvent, string deviceId, string reason,
            uint newDeviceState = DeviceStateMask.Active)
        {
            if (!running || AudioZeroEventPolicy.IsCaptureEndpointId(deviceId))
            {
                return;
            }

            AudioZeroEventAction action = AudioZeroEventPolicy.Resolve(deviceEvent,
                settings.ReactToPropertyChanges, newDeviceState);
            if (action == AudioZeroEventAction.Ignore)
            {
                return;
            }

            if (action == AudioZeroEventAction.CheckTopology)
            {
                // Drivers can raise thousands of property changes per day.
                AppLog.WriteRepeating(LogArea,
                    deviceEvent == AudioZeroDeviceEvent.PropertyChanged ? "property-changed" : reason,
                    "CoreAudio event: " + reason);
                QueueTopologyCheck(reason, false);
                return;
            }

            Log("CoreAudio event: " + reason);
            ScheduleZero(reason);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Stop();
            safetyTimer.Dispose();
        }

        private void RegisterForAudioEvents()
        {
            lock (registrationLock)
            {
                UnregisterForAudioEvents();
                if (!running)
                {
                    return;
                }
                notificationEnumerator = CreateEnumerator();
                CheckHR(notificationEnumerator.RegisterEndpointNotificationCallback(notificationClient),
                    "RegisterEndpointNotificationCallback");
                Log("Registered CoreAudio endpoint notification callback.");
            }
        }

        private void UnregisterForAudioEvents()
        {
            lock (registrationLock)
            {
                if (notificationEnumerator == null)
                {
                    return;
                }

                try
                {
                    CheckHR(notificationEnumerator.UnregisterEndpointNotificationCallback(notificationClient),
                        "UnregisterEndpointNotificationCallback");
                }
                catch (Exception ex)
                {
                    Log("Unregister failed: " + ex.Message);
                }
                finally
                {
                    SafeRelease(notificationEnumerator);
                    notificationEnumerator = null;
                }
            }
        }

        private void RestoreAudioEvents(string reason)
        {
            try
            {
                Log("Registering the CoreAudio callback again: " + reason);
                RegisterForAudioEvents();
            }
            catch (Exception ex)
            {
                topologyReadFailed = true;
                AppLog.WriteRepeating(LogArea, "register-again:" + ex.Message,
                    "Registering the CoreAudio callback again failed: " + ex.Message);
            }
        }

        private void QueueTopologyCheck(string source, bool verbose)
        {
            if (disposed || !running)
            {
                return;
            }

            // A change that arrives during a check may be newer than what that check read.
            Interlocked.Exchange(ref topologyCheckRequested, 1);
            if (Interlocked.CompareExchange(ref checkingTopology, 1, 0) != 0)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(delegate { RunTopologyChecks(source, verbose); });
        }

        private void RunTopologyChecks(string source, bool verbose)
        {
            do
            {
                try
                {
                    while (Interlocked.Exchange(ref topologyCheckRequested, 0) != 0 && running)
                    {
                        CheckTopologyChangeWorker(source, verbose);
                        verbose = false;
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref checkingTopology, 0);
                }
            }
            while (running && Volatile.Read(ref topologyCheckRequested) != 0
                && Interlocked.CompareExchange(ref checkingTopology, 1, 0) == 0);
        }

        private void CheckTopologyChangeWorker(string source, bool verbose)
        {
            try
            {
                if (verbose)
                {
                    Log("Topology read begin: " + source);
                }

                string current = ReadTopologySignature(verbose);

                if (verbose)
                {
                    Log("Topology read end: " + source + " => " + current);
                }

                bool audioServiceReturned = topologyReadFailed;
                topologyReadFailed = false;
                string previous = lastTopologySignature;
                bool changed = previous != null
                    && !string.Equals(current, previous, StringComparison.Ordinal);
                lastTopologySignature = current;
                if (changed)
                {
                    Log("Topology changed (" + source + "). Old=[" + previous + "] New=[" + current + "]");
                    ScheduleZero("topology-changed");
                }

                if (audioServiceReturned)
                {
                    RestoreAudioEvents("the audio service was unavailable.");
                }
                else if (changed && string.Equals(source, SafetyCheckSource, StringComparison.Ordinal))
                {
                    RestoreAudioEvents("a change arrived without a notification.");
                }
            }
            catch (Exception ex)
            {
                topologyReadFailed = true;
                AppLog.WriteRepeating(LogArea, "topology-read:" + ex.Message,
                    "Topology read failed: " + ex.Message);
            }
        }

        private void ScheduleZero(string reason)
        {
            if (disposed || !settings.Enabled)
            {
                return;
            }

            Interlocked.Increment(ref zeroRequestVersion);
            if (Interlocked.CompareExchange(ref pendingZero, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(delegate { RunZeroSequence(reason); });
            }
            else
            {
                Log("Zero already pending; coalesced reason: " + reason);
            }
        }

        private void RunZeroSequence(string reason)
        {
            int coveredVersion = 0;
            do
            {
                try
                {
                    coveredVersion = ZeroCurrentTopology(reason);
                    int[] delays = ParseRetryDelays(settings.RetryDelaysCsv);
                    for (int i = 0; i < delays.Length; i++)
                    {
                        Thread.Sleep(delays[i]);
                        coveredVersion = ZeroCurrentTopology(reason + " retry-" + delays[i] + "ms");
                    }

                    // A device that appeared during the last pass was not part of it.
                    while (!disposed && settings.Enabled
                        && coveredVersion != Volatile.Read(ref zeroRequestVersion))
                    {
                        coveredVersion = ZeroCurrentTopology(reason + " late-change");
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref pendingZero, 0);
                }
            }
            while (!disposed && settings.Enabled
                && coveredVersion != Volatile.Read(ref zeroRequestVersion)
                && Interlocked.CompareExchange(ref pendingZero, 1, 0) == 0);
        }

        private int ZeroCurrentTopology(string reason)
        {
            int version = Volatile.Read(ref zeroRequestVersion);
            string covered = null;
            try
            {
                covered = ReadTopologySignature(false);
            }
            catch (Exception ex)
            {
                topologyReadFailed = true;
                AppLog.WriteRepeating(LogArea, "topology-read:" + ex.Message,
                    "Topology read failed: " + ex.Message);
            }

            ZeroAllPlaybackDevices(reason);
            if (covered != null && running)
            {
                // The safety check must not protect these devices a second time after the user
                // has turned the volume up again.
                lastTopologySignature = covered;
            }
            return version;
        }

        private void ZeroAllPlaybackDevices(string reason)
        {
            lock (zeroLock)
            {
                int affected = 0;
                int failed = 0;

                IMMDeviceEnumerator enumerator = null;
                IMMDeviceCollection collection = null;

                try
                {
                    enumerator = CreateEnumerator();
                    CheckHR(enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceStateMask.All, out collection),
                        "EnumAudioEndpoints");

                    uint count;
                    CheckHR(collection.GetCount(out count), "IMMDeviceCollection.GetCount");

                    for (uint i = 0; i < count; i++)
                    {
                        IMMDevice device = null;
                        IAudioEndpointVolume volume = null;
                        object activated = null;

                        try
                        {
                            CheckHR(collection.Item(i, out device), "IMMDeviceCollection.Item");

                            uint state;
                            CheckHR(device.GetState(out state), "IMMDevice.GetState");
                            if ((state & DeviceStateMask.Active) == 0)
                            {
                                continue;
                            }

                            Guid iid = typeof(IAudioEndpointVolume).GUID;
                            CheckHR(device.Activate(ref iid, ClsCtx.All, IntPtr.Zero, out activated),
                                "IMMDevice.Activate(IAudioEndpointVolume)");
                            volume = (IAudioEndpointVolume)activated;

                            if (settings.SetMute)
                            {
                                CheckHR(volume.SetMute(true, ref eventContext), "IAudioEndpointVolume.SetMute");
                            }

                            if (settings.SetVolumeZero)
                            {
                                CheckHR(volume.SetMasterVolumeLevelScalar(0.0f, ref eventContext),
                                    "IAudioEndpointVolume.SetMasterVolumeLevelScalar");
                            }

                            affected++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            Log("Zero device failed: " + ex.Message);
                        }
                        finally
                        {
                            if (volume != null)
                            {
                                SafeRelease(volume);
                            }
                            else
                            {
                                SafeRelease(activated);
                            }
                            SafeRelease(device);
                        }
                    }

                    string outcome = reason + " | zeroed " + affected + " devices, " + failed + " failed";
                    SetStatus(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " | " + outcome);
                    Log(outcome);
                }
                catch (Exception ex)
                {
                    string outcome = reason + " | failed: " + ex.Message;
                    SetStatus(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " | " + outcome);
                    Log(outcome);
                }
                finally
                {
                    SafeRelease(collection);
                    SafeRelease(enumerator);
                }
            }
        }

        private string ReadTopologySignature(bool verbose)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;

            try
            {
                if (verbose)
                {
                    Log("Topology: create enumerator");
                }

                enumerator = CreateEnumerator();

                var parts = new List<string>();

                if (verbose) Log("Topology: get default console");
                parts.Add("default-console=" + GetDefaultId(enumerator, ERole.eConsole));

                if (verbose) Log("Topology: get default multimedia");
                parts.Add("default-multimedia=" + GetDefaultId(enumerator, ERole.eMultimedia));

                if (verbose) Log("Topology: get default communications");
                parts.Add("default-communications=" + GetDefaultId(enumerator, ERole.eCommunications));

                if (verbose) Log("Topology: enum active render endpoints");
                CheckHR(enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceStateMask.Active, out collection),
                    "EnumAudioEndpoints(active)");

                uint count;
                CheckHR(collection.GetCount(out count), "IMMDeviceCollection.GetCount(active)");

                if (verbose)
                {
                    Log("Topology: active count=" + count);
                }

                var activeIds = new List<string>();
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice device = null;
                    try
                    {
                        CheckHR(collection.Item(i, out device), "IMMDeviceCollection.Item(active)");

                        string id;
                        CheckHR(device.GetId(out id), "IMMDevice.GetId");
                        activeIds.Add(id ?? "(null)");
                    }
                    finally
                    {
                        SafeRelease(device);
                    }
                }

                activeIds.Sort(StringComparer.Ordinal);
                parts.Add("active=" + string.Join(",", activeIds.ToArray()));

                return string.Join(" | ", parts.ToArray());
            }
            finally
            {
                SafeRelease(collection);
                SafeRelease(enumerator);
            }
        }

        private static string GetDefaultId(IMMDeviceEnumerator enumerator, ERole role)
        {
            IMMDevice device = null;
            try
            {
                int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, role, out device);
                if (hr < 0 || device == null)
                {
                    return "(none:" + hr.ToString("X8") + ")";
                }

                string id;
                hr = device.GetId(out id);
                if (hr < 0)
                {
                    return "(id-error:" + hr.ToString("X8") + ")";
                }

                return id ?? "(null)";
            }
            finally
            {
                SafeRelease(device);
            }
        }

        private void SetStatus(string status)
        {
            lastStatus = status;
            EventHandler handler = StatusChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private static void Log(string message)
        {
            AppLog.Write(LogArea, message);
        }

        private static int[] ParseRetryDelays(string csv)
        {
            var delays = new List<int>();
            string[] pieces = (csv ?? string.Empty).Split(',');
            for (int i = 0; i < pieces.Length; i++)
            {
                int value;
                if (int.TryParse(pieces[i].Trim(), out value) && value >= 0 && value <= 10000)
                {
                    delays.Add(value);
                }
            }

            if (delays.Count == 0)
            {
                delays.Add(100);
                delays.Add(400);
                delays.Add(1000);
            }

            return delays.ToArray();
        }

        private static int GetSafetyCheckMilliseconds(int seconds)
        {
            return Math.Max(AudioZeroSettings.MinimumSafetyCheckSeconds,
                Math.Min(AudioZeroSettings.MaximumSafetyCheckSeconds, seconds)) * 1000;
        }

        private static void CheckHR(int hr, string operation)
        {
            if (hr < 0)
            {
                throw new InvalidOperationException(operation + " failed with HRESULT 0x" + hr.ToString("X8"),
                    Marshal.GetExceptionForHR(hr));
            }
        }

        private static void SafeRelease(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                Marshal.ReleaseComObject(comObject);
            }
        }

        private static IMMDeviceEnumerator CreateEnumerator()
        {
            var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            return (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType);
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class NotificationClient : IMMNotificationClient
    {
        private readonly AudioZeroModule module;

        public NotificationClient(AudioZeroModule module)
        {
            this.module = module;
        }

        public int OnDeviceStateChanged(string deviceId, uint newState)
        {
            module.OnAudioDeviceChanged(AudioZeroDeviceEvent.DeviceStateChanged, deviceId,
                "device-state-changed device=" + FormatDeviceId(deviceId)
                + " state=0x" + newState.ToString("X8"), newState);
            return HResult.SOk;
        }

        public int OnDeviceAdded(string deviceId)
        {
            module.OnAudioDeviceChanged(AudioZeroDeviceEvent.DeviceAdded, deviceId,
                "device-added device=" + FormatDeviceId(deviceId));
            return HResult.SOk;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            module.OnAudioDeviceChanged(AudioZeroDeviceEvent.DeviceRemoved, deviceId,
                "device-removed device=" + FormatDeviceId(deviceId));
            return HResult.SOk;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string defaultDeviceId)
        {
            if (flow == EDataFlow.eRender)
            {
                module.OnAudioDeviceChanged(AudioZeroDeviceEvent.DefaultRenderChanged, defaultDeviceId,
                    "default-render-changed role=" + role
                    + " device=" + FormatDeviceId(defaultDeviceId));
            }

            return HResult.SOk;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key)
        {
            module.OnAudioDeviceChanged(AudioZeroDeviceEvent.PropertyChanged, deviceId,
                "device-property-changed device=" + FormatDeviceId(deviceId)
                + " key={" + key.fmtid.ToString("D") + "}," + key.pid);
            return HResult.SOk;
        }

        private static string FormatDeviceId(string deviceId)
        {
            return string.IsNullOrEmpty(deviceId) ? "(none)" : deviceId;
        }
    }
}

