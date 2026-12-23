using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;

namespace FormsSystemStatsWidget.Core
{
    internal sealed class RocmGpuProvider : IGpuProvider
    {
        public string ProviderName => "AMD (ROCm)";

        public int GetGpuCount()
        {
            // rocm-smi typically lists devices. We'll try to count them.
            var output = ExecuteCommand("rocm-smi --showid");
            if (string.IsNullOrWhiteSpace(output)) return 0;

            // Count occurrences of "Device" or similar in output if needed, 
            // but for now let's assume we can detect them via the output lines.
            // A simple way is to see how many unique IDs are reported.
            var matches = Regex.Matches(output, @"Device\s*(\d+)");
            return matches.Count;
        }

        public List<string> GetGpuNames()
        {
            var names = new List<string>();
            int count = GetGpuCount();
            for (int i = 0; i < count; i++)
            {
                names.Add(GetGpuName(i));
            }
            return names;
        }

        public double? GetUtilization(int deviceIndex)
        {
            // rocm-smi --showuse <index>
            // We expect output containing something like "GPU use: 15%"
            var output = ExecuteCommand($"rocm-smi --showuse {deviceIndex}");
            if (string.IsNullOrWhiteSpace(output)) return null;

            var match = Regex.Match(output, @"(?:GPU|Bus)\s*use:\s*(\d+)%");
            if (match.Success && double.TryParse(match.Groups[1].Value, out double val))
            {
                return val / 100.0;
            }
            return null;
        }

        public uint? GetPowerMilliwatts(int deviceIndex)
        {
            // rocm-smi --showpower <index>
            var output = ExecuteCommand($"rocm-smi --showpower {deviceIndex}");
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Expecting "Power: 25.5 W" or similar
            var match = Regex.Match(output, @"Power:\s*([\d.]+)\s*W");
            if (match.Success && double.TryParse(match.Groups[1].Value, out double watts))
            {
                return (uint)(watts * 1000);
            }
            return null;
        }

        public long? GetTotalMemoryBytes(int deviceIndex)
        {
            // rocm-smi --showmem <index>
            var output = ExecuteCommand($"rocm-smi --showmem {deviceIndex}");
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Expecting "Total Memory: 8192 MB"
            var match = Regex.Match(output, @"Total\s*Memory:\s*([\d.]+)\s*(MB|GB)");
            if (match.Success)
            {
                double val = double.Parse(match.Groups[1].Value);
                string unit = match.Groups[2].Value;
                return unit == "GB" ? (long)(val * 1024 * 1024 * 1024) : (long)(val * 1024 * 1024);
            }
            return null;
        }

        public long? GetUsedMemoryBytes(int deviceIndex)
        {
            var output = ExecuteCommand($"rocm-smi --showmem {deviceIndex}");
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Expecting "Used Memory: 1024 MB"
            var match = Regex.Match(output, @"Used\s*Memory:\s*([\d.]+)\s*(MB|GB)");
            if (match.Success)
            {
                double val = double.Parse(match.Groups[1].Value);
                string unit = match.Groups[2].Value;
                return unit == "GB" ? (long)(val * 1024 * 1024 * 1024) : (long)(val * 1024 * 1024);
            }
            return null;
        }

        public string GetGpuName(int deviceIndex)
        {
            // rocm-smi --showproduct <index>
            var output = ExecuteCommand($"rocm-smi --showproduct {deviceIndex}");
            if (string.IsNullOrWhiteSpace(output)) return $"AMD GPU #{deviceIndex}";

            // Try to extract product name
            var match = Regex.Match(output, @"Product:\s*(.*)");
            return match.Success ? match.Groups[1].Value.Trim() : $"AMD GPU #{deviceIndex}";
        }

        private string ExecuteCommand(string args)
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo =
                    {
                        FileName = "rocm-smi",
                        Arguments = args,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                proc.Start();
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                return output;
            }
            catch { return string.Empty; }
        }
    }
}
