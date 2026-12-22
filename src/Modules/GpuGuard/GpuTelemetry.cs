using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace GuardCenter
{
    internal sealed class GpuProcessUsage
    {
        public string Name { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public long Bytes { get; set; }
    }

    internal sealed class MemoryCommit
    {
        public long UsedBytes { get; set; }
        public long LimitBytes { get; set; }

        public double Percent
        {
            get { return LimitBytes <= 0 ? 0 : UsedBytes * 100.0 / LimitBytes; }
        }
    }

    internal sealed class GpuSnapshot
    {
        public string AdapterName = string.Empty;
        public string DriverVersion = string.Empty;
        public long VramTotalBytes;
        // Null means that Windows did not report a value.
        public long? VramUsedBytes;
        public int? TemperatureCelsius;
        public double? PowerWatts;
        public int? UtilizationPercent;
        public MemoryCommit Commit = new MemoryCommit();
        public string ForegroundApp = string.Empty;
        public List<GpuProcessUsage> TopProcesses = new List<GpuProcessUsage>();

        public bool AdapterFound
        {
            get { return AdapterName.Length > 0; }
        }

        public double? VramPercent
        {
            get
            {
                return VramTotalBytes <= 0 || !VramUsedBytes.HasValue
                    ? (double?)null
                    : VramUsedBytes.Value * 100.0 / VramTotalBytes;
            }
        }
    }

    internal interface IGpuTelemetry
    {
        // Sensors go through NVML, which can keep a notebook GPU awake, so the periodic
        // background check leaves them out.
        GpuSnapshot Capture(bool includeSensors);
        MemoryCommit ReadCommit();
        string GetForegroundApp();
        List<GpuProcessUsage> GetTopCommitProcesses(int count);
    }

    internal sealed class WindowsGpuTelemetry : IGpuTelemetry
    {
        private const int TopProcessCount = 5;

        public GpuSnapshot Capture(bool includeSensors)
        {
            var snapshot = new GpuSnapshot
            {
                Commit = ReadCommit(),
                ForegroundApp = GetForegroundApp()
            };

            DxgiAdapter adapter = DxgiAdapterReader.FindPreferred();
            if (adapter == null)
            {
                return snapshot;
            }

            snapshot.AdapterName = adapter.Name;
            snapshot.VramTotalBytes = adapter.DedicatedBytes;
            ReadVideoMemory(adapter, snapshot);
            if (includeSensors && adapter.IsNvidia)
            {
                NvmlReader.Read(snapshot);
            }
            return snapshot;
        }

        public MemoryCommit ReadCommit()
        {
            var info = new PerformanceInformation();
            info.Size = (uint)Marshal.SizeOf<PerformanceInformation>();
            if (!GetPerformanceInfo(ref info, info.Size))
            {
                return new MemoryCommit();
            }

            long page = (long)info.PageSize;
            return new MemoryCommit
            {
                UsedBytes = (long)info.CommitTotal * page,
                LimitBytes = (long)info.CommitLimit * page
            };
        }

        public string GetForegroundApp()
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero)
            {
                return string.Empty;
            }

            uint processId;
            GetWindowThreadProcessId(window, out processId);
            return processId == 0 ? string.Empty : GetProcessName((int)processId);
        }

        public List<GpuProcessUsage> GetTopCommitProcesses(int count)
        {
            var result = new List<GpuProcessUsage>();
            foreach (Process process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        result.Add(new GpuProcessUsage
                        {
                            Name = process.ProcessName,
                            ProcessId = process.Id,
                            Bytes = process.PrivateMemorySize64
                        });
                    }
                    catch (Exception)
                    {
                        // The process exited or cannot be queried.
                    }
                }
            }
            return TakeLargest(result, count);
        }

        internal static bool TryParseInstance(string instance, out int processId, out string luid)
        {
            // pid_1234_luid_0x00000000_0x0000D3F5_phys_0 (process) or luid_..._phys_0 (adapter)
            processId = 0;
            luid = string.Empty;
            if (string.IsNullOrEmpty(instance))
            {
                return false;
            }

            string[] parts = instance.Split('_');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "pid" && i + 1 < parts.Length)
                {
                    int.TryParse(parts[i + 1], NumberStyles.None, CultureInfo.InvariantCulture,
                        out processId);
                }
                else if (parts[i] == "luid" && i + 2 < parts.Length)
                {
                    luid = (parts[i + 1] + "_" + parts[i + 2]).ToUpperInvariant();
                }
            }
            return luid.Length > 0;
        }

        private static List<GpuProcessUsage> TakeLargest(List<GpuProcessUsage> source, int count)
        {
            source.Sort(delegate(GpuProcessUsage left, GpuProcessUsage right)
            {
                return right.Bytes.CompareTo(left.Bytes);
            });
            return source.Count <= count ? source : source.GetRange(0, count);
        }

        private static void ReadVideoMemory(DxgiAdapter adapter, GpuSnapshot snapshot)
        {
            List<PdhValue> adapterValues;
            List<PdhValue> processValues;
            // The per-process Dedicated Usage counter is known to be wrong (Microsoft KB 4490156),
            // for example 14.7 GB for dwm while the whole adapter used 1.1 GB.
            if (!PdhReader.TryRead(@"\GPU Adapter Memory(*)\Dedicated Usage",
                @"\GPU Process Memory(*)\Local Usage", out adapterValues, out processValues))
            {
                return;
            }

            int processId;
            string luid;
            for (int i = 0; i < adapterValues.Count; i++)
            {
                if (TryParseInstance(adapterValues[i].Instance, out processId, out luid)
                    && luid == adapter.Luid)
                {
                    snapshot.VramUsedBytes = (snapshot.VramUsedBytes ?? 0) + adapterValues[i].Value;
                }
            }

            var usage = new Dictionary<int, long>();
            for (int i = 0; i < processValues.Count; i++)
            {
                if (TryParseInstance(processValues[i].Instance, out processId, out luid)
                    && luid == adapter.Luid && processId > 0 && processValues[i].Value > 0)
                {
                    long current;
                    usage.TryGetValue(processId, out current);
                    usage[processId] = current + processValues[i].Value;
                }
            }

            var processes = new List<GpuProcessUsage>();
            foreach (KeyValuePair<int, long> item in usage)
            {
                processes.Add(new GpuProcessUsage { ProcessId = item.Key, Bytes = item.Value });
            }
            snapshot.TopProcesses = TakeLargest(processes, TopProcessCount);
            for (int i = 0; i < snapshot.TopProcesses.Count; i++)
            {
                string name = GetProcessName(snapshot.TopProcesses[i].ProcessId);
                snapshot.TopProcesses[i].Name = name.Length > 0
                    ? name : "PID " + snapshot.TopProcesses[i].ProcessId;
            }
        }

        private static string GetProcessName(int processId)
        {
            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    return process.ProcessName;
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PerformanceInformation
        {
            public uint Size;
            public UIntPtr CommitTotal;
            public UIntPtr CommitLimit;
            public UIntPtr CommitPeak;
            public UIntPtr PhysicalTotal;
            public UIntPtr PhysicalAvailable;
            public UIntPtr SystemCache;
            public UIntPtr KernelTotal;
            public UIntPtr KernelPaged;
            public UIntPtr KernelNonpaged;
            public UIntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(ref PerformanceInformation information, uint size);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    }

    internal sealed class DxgiAdapter
    {
        public string Name = string.Empty;
        public string Luid = string.Empty;
        public long DedicatedBytes;
        public bool IsNvidia;
    }

    internal static class DxgiAdapterReader
    {
        private const uint NvidiaVendorId = 0x10DE;
        private const uint SoftwareAdapterFlag = 2;

        public static DxgiAdapter FindPreferred()
        {
            Guid iid = typeof(IDXGIFactory1).GUID;
            object instance;
            if (CreateDXGIFactory1(ref iid, out instance) < 0 || instance == null)
            {
                return null;
            }

            DxgiAdapter best = null;
            var factory = (IDXGIFactory1)instance;
            try
            {
                for (uint index = 0; ; index++)
                {
                    IDXGIAdapter1 adapter;
                    if (factory.EnumAdapters1(index, out adapter) < 0 || adapter == null)
                    {
                        break;
                    }

                    try
                    {
                        AdapterDescription description;
                        if (adapter.GetDesc1(out description) < 0
                            || (description.Flags & SoftwareAdapterFlag) != 0)
                        {
                            continue;
                        }

                        var candidate = new DxgiAdapter
                        {
                            Name = (description.Description ?? string.Empty).Trim(),
                            Luid = string.Format(CultureInfo.InvariantCulture, "0X{0:X8}_0X{1:X8}",
                                description.LuidHigh, description.LuidLow),
                            DedicatedBytes = (long)description.DedicatedVideoMemory,
                            IsNvidia = description.VendorId == NvidiaVendorId
                        };
                        if (best == null || (candidate.IsNvidia && !best.IsNvidia)
                            || (candidate.IsNvidia == best.IsNvidia
                                && candidate.DedicatedBytes > best.DedicatedBytes))
                        {
                            best = candidate;
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
            return best;
        }

        [DllImport("dxgi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int CreateDXGIFactory1(ref Guid iid,
            [MarshalAs(UnmanagedType.IUnknown)] out object factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDescription
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        // Only the last method of each interface is called; the others keep the vtable order.
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"),
            InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumAdapters();
            void MakeWindowAssociation();
            void GetWindowAssociation();
            void CreateSwapChain();
            void CreateSoftwareAdapter();
            [PreserveSig]
            int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"),
            InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumOutputs();
            void GetDesc();
            void CheckInterfaceSupport();
            [PreserveSig]
            int GetDesc1(out AdapterDescription description);
        }
    }

    internal struct PdhValue
    {
        public string Instance;
        public long Value;
    }

    internal static class PdhReader
    {
        private const uint FormatLarge = 0x00000400;
        private const uint MoreData = 0x800007D2;

        public static bool TryRead(string firstPath, string secondPath,
            out List<PdhValue> first, out List<PdhValue> second)
        {
            first = new List<PdhValue>();
            second = new List<PdhValue>();
            IntPtr query;
            if (PdhOpenQuery(IntPtr.Zero, IntPtr.Zero, out query) != 0)
            {
                return false;
            }

            try
            {
                IntPtr firstCounter;
                IntPtr secondCounter;
                if (PdhAddEnglishCounter(query, firstPath, IntPtr.Zero, out firstCounter) != 0
                    || PdhAddEnglishCounter(query, secondPath, IntPtr.Zero, out secondCounter) != 0
                    || PdhCollectQueryData(query) != 0)
                {
                    return false;
                }

                first = ReadValues(firstCounter);
                second = ReadValues(secondCounter);
                return true;
            }
            finally
            {
                PdhCloseQuery(query);
            }
        }

        private static List<PdhValue> ReadValues(IntPtr counter)
        {
            var result = new List<PdhValue>();
            uint size = 0;
            uint count = 0;
            if (PdhGetFormattedCounterArray(counter, FormatLarge, ref size, ref count, IntPtr.Zero) != MoreData
                || size == 0)
            {
                return result;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, FormatLarge, ref size, ref count, buffer) != 0)
                {
                    return result;
                }

                int itemSize = Marshal.SizeOf<CounterItem>();
                for (int i = 0; i < count; i++)
                {
                    CounterItem item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, i * itemSize));
                    // PDH_CSTATUS_VALID_DATA and PDH_CSTATUS_NEW_DATA
                    if (item.Status == 0 || item.Status == 1)
                    {
                        result.Add(new PdhValue
                        {
                            Instance = Marshal.PtrToStringUni(item.Name),
                            Value = item.Value
                        });
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CounterItem
        {
            public IntPtr Name;
            public uint Status;
            public long Value;
        }

        [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW")]
        private static extern uint PdhOpenQuery(IntPtr dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData,
            out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
        private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format,
            ref uint bufferSize, ref uint itemCount, IntPtr buffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);
    }

    internal static class NvmlReader
    {
        private static readonly object Sync = new object();

        // NVML is started and stopped for every reading, because a device handle can become
        // invalid after a GPU reset.
        public static void Read(GpuSnapshot snapshot)
        {
            lock (Sync)
            {
                try
                {
                    if (nvmlInit_v2() != 0)
                    {
                        return;
                    }

                    try
                    {
                        var version = new StringBuilder(80);
                        if (nvmlSystemGetDriverVersion(version, (uint)version.Capacity) == 0)
                        {
                            snapshot.DriverVersion = version.ToString();
                        }

                        IntPtr device;
                        if (nvmlDeviceGetHandleByIndex_v2(0, out device) != 0)
                        {
                            return;
                        }

                        uint value;
                        if (nvmlDeviceGetTemperature(device, 0, out value) == 0)
                        {
                            snapshot.TemperatureCelsius = (int)value;
                        }
                        if (nvmlDeviceGetPowerUsage(device, out value) == 0)
                        {
                            snapshot.PowerWatts = value / 1000.0;
                        }
                        Utilization utilization;
                        if (nvmlDeviceGetUtilizationRates(device, out utilization) == 0)
                        {
                            snapshot.UtilizationPercent = (int)utilization.Gpu;
                        }
                    }
                    finally
                    {
                        nvmlShutdown();
                    }
                }
                catch (DllNotFoundException)
                {
                }
                catch (EntryPointNotFoundException)
                {
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Utilization
        {
            public uint Gpu;
            public uint Memory;
        }

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlInit_v2();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlShutdown();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlSystemGetDriverVersion(StringBuilder version, uint length);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint celsius);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
    }
}
