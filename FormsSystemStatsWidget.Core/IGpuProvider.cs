using System;
using System.Collections.Generic;

namespace FormsSystemStatsWidget.Core
{
    public interface IGpuProvider
    {
        string ProviderName { get; }
        int GetGpuCount();
        List<string> GetGpuNames();
        double? GetUtilization(int deviceIndex);
        uint? GetPowerMilliwatts(int deviceIndex);
        long? GetTotalMemoryBytes(int deviceIndex);
        long? GetUsedMemoryBytes(int deviceIndex);
        string GetGpuName(int deviceIndex);
    }
}
