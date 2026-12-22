using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;

namespace GuardCenter
{
    internal sealed class ProcessPortUsage
    {
        public string Name = string.Empty;
        public int Ports;
    }

    internal sealed class PortUsage
    {
        public int TcpUsed;
        public int TcpLimit;
        public int UdpUsed;
        public int UdpLimit;
        public List<ProcessPortUsage> Top = new List<ProcessPortUsage>();

        public double Percent
        {
            get
            {
                return Math.Max(TcpLimit <= 0 ? 0 : TcpUsed * 100.0 / TcpLimit,
                    UdpLimit <= 0 ? 0 : UdpUsed * 100.0 / UdpLimit);
            }
        }

        public override string ToString()
        {
            var names = new List<string>();
            for (int i = 0; i < Top.Count; i++)
            {
                names.Add(Top[i].Name + " " + Top[i].Ports);
            }
            return "TCP " + TcpUsed + " / " + TcpLimit + "，UDP " + UdpUsed + " / " + UdpLimit
                + (names.Count == 0 ? string.Empty : "；最多：" + string.Join("、", names));
        }
    }

    internal interface IPortUsageReader
    {
        PortUsage Capture();
    }

    // Read only when Windows reports a port problem or the page is open; it takes about 0.3 seconds.
    // This source also lists ports that are bound without a connection, which netstat leaves out.
    internal sealed class WindowsPortUsageReader : IPortUsageReader
    {
        private const string Scope = @"root\StandardCimv2";
        private const int TopCount = 3;

        public PortUsage Capture()
        {
            var result = new PortUsage();
            var portsByProcess = new Dictionary<uint, HashSet<int>>();
            int start;
            ReadRange("MSFT_NetTCPSetting", out start, out result.TcpLimit);
            result.TcpUsed = Count("MSFT_NetTCPConnection", start, result.TcpLimit, 0, portsByProcess);
            ReadRange("MSFT_NetUDPSetting", out start, out result.UdpLimit);
            result.UdpUsed = Count("MSFT_NetUDPEndpoint", start, result.UdpLimit, 65536, portsByProcess);

            var ordered = new List<KeyValuePair<uint, HashSet<int>>>(portsByProcess);
            ordered.Sort(delegate(KeyValuePair<uint, HashSet<int>> left, KeyValuePair<uint, HashSet<int>> right)
            {
                return right.Value.Count.CompareTo(left.Value.Count);
            });
            for (int i = 0; i < ordered.Count && i < TopCount; i++)
            {
                result.Top.Add(new ProcessPortUsage
                {
                    Name = GetProcessName(ordered[i].Key),
                    Ports = ordered[i].Value.Count
                });
            }
            return result;
        }

        private static void ReadRange(string className, out int start, out int count)
        {
            // Windows' default range.
            start = 49152;
            count = 16384;
            using (var searcher = new ManagementObjectSearcher(Scope,
                "SELECT DynamicPortRangeStartPort, DynamicPortRangeNumberOfPorts FROM " + className))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject item in items)
                {
                    using (item)
                    {
                        int foundStart = Convert.ToInt32(item["DynamicPortRangeStartPort"] ?? 0);
                        int foundCount = Convert.ToInt32(item["DynamicPortRangeNumberOfPorts"] ?? 0);
                        if (foundStart > 0 && foundCount > 0)
                        {
                            start = foundStart;
                            count = foundCount;
                        }
                    }
                }
            }
        }

        private static int Count(string className, int start, int count, int offset,
            Dictionary<uint, HashSet<int>> portsByProcess)
        {
            var used = new HashSet<int>();
            using (var searcher = new ManagementObjectSearcher(Scope,
                "SELECT LocalPort, OwningProcess FROM " + className))
            using (ManagementObjectCollection items = searcher.Get())
            {
                foreach (ManagementObject item in items)
                {
                    using (item)
                    {
                        int port = Convert.ToInt32(item["LocalPort"]);
                        if (port < start || port >= start + count)
                        {
                            continue;
                        }
                        used.Add(port);
                        uint processId = Convert.ToUInt32(item["OwningProcess"]);
                        HashSet<int> ports;
                        if (!portsByProcess.TryGetValue(processId, out ports))
                        {
                            ports = new HashSet<int>();
                            portsByProcess[processId] = ports;
                        }
                        // The same number can be used once by TCP and once by UDP.
                        ports.Add(port + offset);
                    }
                }
            }
            return used.Count;
        }

        private static string GetProcessName(uint processId)
        {
            if (processId == 0)
            {
                return "已關閉的連線";
            }
            try
            {
                using (Process process = Process.GetProcessById((int)processId))
                {
                    return process.ProcessName;
                }
            }
            catch (Exception)
            {
                return "PID " + processId;
            }
        }
    }
}