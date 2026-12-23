using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;

namespace FormsSystemStatsWidget.Core
{
    internal sealed class WindowsGpuProvider : IGpuProvider
    {
        private readonly List<VideoControllerInfo> _controllers;

        public WindowsGpuProvider()
        {
            _controllers = EnumerateVideoControllers();
        }

        public string ProviderName => "Windows (WMI)";

        public int GetGpuCount() => _controllers.Count;

        public List<string> GetGpuNames() => _controllers.Select(c => c.Name).ToList();

        public double? GetUtilization(int deviceIndex)
        {
            // Windows doesn't expose GPU utilization via WMI directly.
            // Would need Performance Counters or DirectX API for this.
            return null;
        }

        public uint? GetPowerMilliwatts(int deviceIndex) => null;

        public long? GetTotalMemoryBytes(int deviceIndex)
        {
            if (deviceIndex < 0 || deviceIndex >= _controllers.Count) return null;
            return _controllers[deviceIndex].AdapterRam;
        }

        public long? GetUsedMemoryBytes(int deviceIndex)
        {
            // Windows doesn't expose dedicated VRAM usage via WMI.
            // Would need DirectX API or vendor-specific tools.
            return null;
        }

        public string GetGpuName(int deviceIndex)
        {
            if (deviceIndex < 0 || deviceIndex >= _controllers.Count) return "Unknown GPU";
            return _controllers[deviceIndex].Name;
        }

        private List<VideoControllerInfo> EnumerateVideoControllers()
        {
            var result = new List<VideoControllerInfo>();

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_VideoController");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string name = obj["Name"]?.ToString() ?? "";
                    string manufacturer = obj["Manufacturer"]?.ToString() ?? "";
                    long adapterRam = Convert.ToInt64(obj["AdapterRAM"] ?? 0);

                    // Filter out virtual/remote display adapters (like Citrix, RDP, etc.)
                    // Keep only real GPU hardware
                    if (IsVirtualAdapter(name, manufacturer))
                    {
                        continue;
                    }

                    result.Add(new VideoControllerInfo
                    {
                        Name = name,
                        Manufacturer = manufacturer,
                        AdapterRam = adapterRam
                    });
                }
            }
            catch
            {
                // WMI not available or access denied
            }

            return result;
        }

        private static bool IsVirtualAdapter(string name, string manufacturer)
        {
            // Filter out known virtual/remote display adapters
            string[] virtualPatterns = new[]
            {
                "Microsoft Remote Display Adapter",
                "Microsoft Basic Display Adapter",
                "VMware",
                "VirtualBox",
                "Citrix",
                "Hyper-V",
                "Remote Desktop"
            };

            return virtualPatterns.Any(pattern => 
                name.Contains(pattern, StringComparison.OrdinalIgnoreCase) ||
                manufacturer.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        }

        private class VideoControllerInfo
        {
            public string Name { get; set; } = "";
            public string Manufacturer { get; set; } = "";
            public long AdapterRam { get; set; }
        }
    }
}