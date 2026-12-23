using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FormsSystemStatsWidget.Core
{
    /// <summary>
    /// GPU Provider that uses Windows Performance Counters (same source as Task Manager).
    /// This works without ROCm SDK or vendor-specific tools.
    /// </summary>
    internal sealed class WindowsPerfCounterGpuProvider : IGpuProvider
    {
        private readonly List<GpuCounterInfo> _gpuCounters = [];
        private bool _initialized = false;
        private readonly object _initLock = new();

        public WindowsPerfCounterGpuProvider()
        {
            InitializeCounters();
        }

        public string ProviderName => "Windows Performance Counters";

        private void InitializeCounters()
        {
            lock (_initLock)
            {
                if (_initialized) return;

                try
                {
                    // GPU Performance Counters categories (German + English)
                    string[] categoryNames = new[]
                    {
                        "GPU Adapter",           // English
                        "GPU Adapter Memory",    // English
                        "GPU Prozessator",       // German
                        "GPU AdapterSpeicher"    // German
                    };

                    foreach (var categoryName in categoryNames)
                    {
                        try
                        {
                            var category = new PerformanceCounterCategory(categoryName);
                            if (category.CategoryType == PerformanceCounterCategoryType.MultiInstance)
                            {
                                foreach (var instanceName in category.GetInstanceNames())
                                {
                                    _gpuCounters.Add(new GpuCounterInfo
                                    {
                                        CategoryName = categoryName,
                                        InstanceName = instanceName
                                    });
                                }
                            }
                            // PerformanceCounterCategory doesn't implement IDisposable in .NET
                        }
                        catch
                        {
                            // Category not available, continue
                        }
                    }

                    _initialized = true;
                }
                catch
                {
                    // Performance counters not available
                }
            }
        }

        public int GetGpuCount()
        {
            InitializeCounters();
            return _gpuCounters.Count(c => c.CategoryName.Contains("GPU Adapter") || 
                                          c.CategoryName.Contains("GPU Prozessator"));
        }

        public List<string> GetGpuNames()
        {
            InitializeCounters();
            return _gpuCounters
                .Where(c => c.CategoryName.Contains("GPU Adapter") || 
                           c.CategoryName.Contains("GPU Prozessator"))
                .Select(c => $"GPU: {c.InstanceName}")
                .ToList();
        }

        public double? GetUtilization(int deviceIndex)
        {
            InitializeCounters();
            
            try
            {
                // Look for GPU utilization counter
                var counter = _gpuCounters.FirstOrDefault(c => 
                    c.CategoryName.Contains("GPU Adapter") && 
                    c.InstanceName.Contains(deviceIndex.ToString()));

                if (counter != null)
                {
                    using var pc = new PerformanceCounter(counter.CategoryName, "GPU Utilization%", counter.InstanceName);
                    return (double)pc.NextValue() / 100.0;
                }
            }
            catch
            {
                // Counter not available
            }

            return null;
        }

        public uint? GetPowerMilliwatts(int deviceIndex)
        {
            InitializeCounters();
            
            try
            {
                // Look for GPU power counter
                var counter = _gpuCounters.FirstOrDefault(c => 
                    c.CategoryName.Contains("GPU Adapter") && 
                    c.InstanceName.Contains(deviceIndex.ToString()));

                if (counter != null)
                {
                    using var pc = new PerformanceCounter(counter.CategoryName, "GPU Power Usage", counter.InstanceName);
                    return (uint)pc.NextValue();
                }
            }
            catch
            {
                // Counter not available
            }

            return null;
        }

        public long? GetTotalMemoryBytes(int deviceIndex)
        {
            InitializeCounters();
            
            try
            {
                // Look for GPU memory counter
                var counter = _gpuCounters.FirstOrDefault(c => 
                    c.CategoryName.Contains("GPU Adapter Memory") && 
                    c.InstanceName.Contains(deviceIndex.ToString()));

                if (counter != null)
                {
                    using var pc = new PerformanceCounter(counter.CategoryName, "Dedicated Usage", counter.InstanceName);
                    // Convert MB to bytes
                    return (long)(pc.NextValue() * 1024 * 1024);
                }
            }
            catch
            {
                // Counter not available
            }

            return null;
        }

        public long? GetUsedMemoryBytes(int deviceIndex)
        {
            InitializeCounters();
            
            try
            {
                // Look for GPU memory used counter
                var counter = _gpuCounters.FirstOrDefault(c => 
                    c.CategoryName.Contains("GPU Adapter Memory") && 
                    c.InstanceName.Contains(deviceIndex.ToString()));

                if (counter != null)
                {
                    using var pc = new PerformanceCounter(counter.CategoryName, "Dedicated Usage", counter.InstanceName);
                    // Convert MB to bytes
                    return (long)(pc.NextValue() * 1024 * 1024);
                }
            }
            catch
            {
                // Counter not available
            }

            return null;
        }

        public string GetGpuName(int deviceIndex)
        {
            InitializeCounters();
            
            var counter = _gpuCounters.FirstOrDefault(c => 
                c.CategoryName.Contains("GPU Adapter") && 
                c.InstanceName.Contains(deviceIndex.ToString()));

            return counter?.InstanceName ?? $"GPU #{deviceIndex}";
        }

        private class GpuCounterInfo
        {
            public string CategoryName { get; set; } = "";
            public string InstanceName { get; set; } = "";
        }
    }
}