using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FormsSystemStatsWidget.Core
{
    public sealed class GpuStats : IDisposable
    {
        // ------------------------ Public API ------------------------

        public sealed record Sample(DateTimeOffset Timestamp, double GpuUtil01, double? PowerWatts);

        public sealed class ProcessingSession
        {
            public int DeviceIndex { get; internal set; }
            public DateTimeOffset StartedAt { get; internal set; }
            public DateTimeOffset EndedAt { get; internal set; }
            public TimeSpan Duration => this.EndedAt - this.StartedAt;

            public double AvgUtil01 { get; internal set; }
            public double PeakUtil01 { get; internal set; }

            public double? AvgPowerWatts { get; internal set; }
            public double? PeakPowerWatts { get; internal set; }

            public double? EnergyJoules { get; internal set; }
            public double? EnergyWh => this.EnergyJoules is null ? null : this.EnergyJoules.Value / 3600.0;

            public IReadOnlyList<Sample> Samples => this._samples;
            private readonly List<Sample> _samples = [];

            internal void Add(Sample s, int maxSamples)
            {
                if (maxSamples > 0 && this._samples.Count >= maxSamples)
                {
                    return;
                }

                this._samples.Add(s);
            }

            public override string ToString()
            {
                return $"GPU#{this.DeviceIndex} Session {this.StartedAt:u} - {this.EndedAt:u} ({this.Duration}): AvgUtil={this.AvgUtil01:P1}, PeakUtil={this.PeakUtil01:P1}, AvgPower={this.AvgPowerWatts:0.0}W, PeakPower={this.PeakPowerWatts:0.0}W, Energy={this.EnergyWh:0.000}Wh, Samples={this.Samples.Count}";
            }
        }

        public List<ProcessingSession> ProcessingSessions { get; } = [];

        public double CurrentLoad01 => Volatile.Read(ref this._currentLoad01);

        public double? CurrentPowerWatts
        {
            get
            {
                var v = Volatile.Read(ref this._currentPowerMilliwatts);
                return v < 0 ? null : v / 1000.0;
            }
        }

        public ProcessingSession? LastSessionOrDefault()
        {
            lock (this._sessionsLock)
            {
                return this.ProcessingSessions.Count == 0 ? null : this.ProcessingSessions[^1];
            }
        }

        // ------------------------ Options ------------------------

        public int DeviceIndex { get; }
        public TimeSpan SampleInterval { get; set; } = TimeSpan.FromMilliseconds(100);

        public double StartThresholdUtil01 { get; set; } = 0.10; // 10%
        public double EndThresholdUtil01 { get; set; } = 0.07; // 7%

        public TimeSpan StartHold { get; set; } = TimeSpan.FromMilliseconds(300);
        public TimeSpan EndHold { get; set; } = TimeSpan.FromMilliseconds(600);

        public int MaxSamplesPerSession { get; set; } = 0;

        /// <summary>
        /// Gets the number of GPUs detected by the active provider.
        /// </summary>
        public static int GpuCount => GpuProviderFactory.GetActiveProvider().GetGpuCount();

        /// <summary>
        /// Gets the names of detected GPUs.
        /// </summary>
        public static List<string> GpuNames => GpuProviderFactory.GetActiveProvider().GetGpuNames();

        // ------------------------ Lifecycle ------------------------

        private readonly IGpuProvider _provider;
        private readonly Lock _sessionsLock = new();
        private readonly Lock _stateLock = new();
        private readonly CancellationTokenSource _cts;
        private readonly Task _worker;

        private double _currentLoad01;
        private long _currentPowerMilliwatts = -1;

        public GpuStats(int deviceIndex = 0)
        {
            this.DeviceIndex = Math.Max(0, deviceIndex);
            this._provider = GpuProviderFactory.GetActiveProvider();

            this._cts = new CancellationTokenSource();
            this._worker = Task.Run(() => this.WorkerLoop(this._cts.Token), CancellationToken.None);
        }

        public void Dispose()
        {
            try
            {
                this._cts.Cancel();
            }
            catch { /* ignore */ }

            try
            {
                _ = this._worker.Wait(500);
            }
            catch { /* ignore */ }

            this._cts.Dispose();
        }

        // ------------------------ Internals ------------------------

        private async Task WorkerLoop(CancellationToken ct)
        {
            TimeSpan aboveAccum = TimeSpan.Zero;
            TimeSpan belowAccum = TimeSpan.Zero;
            Sample? prev = null;

            while (!ct.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;

                // Sample GPU via Provider
                double util01 = _provider.GetUtilization(this.DeviceIndex) ?? 0.0;
                uint? mw = _provider.GetPowerMilliwatts(this.DeviceIndex);

                Volatile.Write(ref this._currentLoad01, util01);
                Volatile.Write(ref this._currentPowerMilliwatts, mw.HasValue ? mw.Value : -1);

                var s = new Sample(now, util01, mw.HasValue ? mw.Value / 1000.0 : null);

                lock (this._stateLock)
                {
                    if (this._currentSession == null)
                    {
                        if (util01 >= this.StartThresholdUtil01)
                        {
                            aboveAccum += this.SampleInterval;
                            if (aboveAccum >= this.StartHold)
                            {
                                this._currentSession = new ProcessingSession
                                {
                                    DeviceIndex = this.DeviceIndex,
                                    StartedAt = now
                                };
                                this._currentSession.Add(s, this.MaxSamplesPerSession);

                                aboveAccum = TimeSpan.Zero;
                                belowAccum = TimeSpan.Zero;
                                prev = null;
                            }
                        }
                        else
                        {
                            aboveAccum = TimeSpan.Zero;
                        }
                    }
                    else
                    {
                        this._currentSession.Add(s, this.MaxSamplesPerSession);

                        if (s.PowerWatts is double pw && prev?.PowerWatts is double pprev)
                        {
                            double dt = (s.Timestamp - prev.Timestamp).TotalSeconds;
                            if (dt > 0 && dt < 5.0)
                            {
                                double joules = 0.5 * (pprev + pw) * dt;
                                this._currentSession.EnergyJoules = (this._currentSession.EnergyJoules ?? 0.0) + joules;
                            }
                        }

                        if (util01 < this.EndThresholdUtil01)
                        {
                            belowAccum += this.SampleInterval;
                            if (belowAccum >= this.EndHold)
                            {
                                this._currentSession.EndedAt = now;
                                FinalizeSession(this._currentSession);

                                lock (this._sessionsLock)
                                {
                                    this.ProcessingSessions.Add(this._currentSession);
                                }

                                this._currentSession = null;
                                aboveAccum = TimeSpan.Zero;
                                belowAccum = TimeSpan.Zero;
                                prev = null;
                            }
                        }
                        else
                        {
                            belowAccum = TimeSpan.Zero;
                        }
                    }
                }

                prev = s;

                try
                {
                    await Task.Delay(this.SampleInterval, ct).ConfigureAwait(false);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }

            lock (this._stateLock)
            {
                if (this._currentSession != null)
                {
                    this._currentSession.EndedAt = DateTimeOffset.UtcNow;
                    FinalizeSession(this._currentSession);

                    lock (this._sessionsLock)
                    {
                        this.ProcessingSessions.Add(this._currentSession);
                    }

                    this._currentSession = null;
                }
            }
        }

        private static void FinalizeSession(ProcessingSession sess)
        {
            var samples = sess.Samples;
            if (samples.Count == 0)
            {
                sess.AvgUtil01 = 0;
                sess.PeakUtil01 = 0;
                sess.AvgPowerWatts = null;
                sess.PeakPowerWatts = null;
                return;
            }

            double sumU = 0, peakU = 0;
            double sumP = 0, peakP = 0;
            int cntP = 0;

            for (int i = 0; i < samples.Count; i++)
            {
                var u = samples[i].GpuUtil01;
                sumU += u;
                if (u > peakU) peakU = u;

                if (samples[i].PowerWatts is double pw)
                {
                    sumP += pw;
                    if (pw > peakP) peakP = pw;
                    cntP++;
                }
            }

            sess.AvgUtil01 = sumU / samples.Count;
            sess.PeakUtil01 = peakU;
            sess.AvgPowerWatts = cntP > 0 ? sumP / cntP : null;
            sess.PeakPowerWatts = cntP > 0 ? peakP : null;
        }

        public long GetTotalVramBytes() => _provider.GetTotalMemoryBytes(this.DeviceIndex) ?? -1;
        public long GetUsedVramBytes() => _provider.GetUsedMemoryBytes(this.DeviceIndex) ?? -1;

        private ProcessingSession? _currentSession;
    }

    // ------------------------ Provider Factory ------------------------

    public static class GpuProviderFactory
    {
        private static IGpuProvider? _activeProvider;

        public static IGpuProvider GetActiveProvider()
        {
            if (_activeProvider != null) return _activeProvider;

            lock (typeof(GpuProviderFactory))
            {
                if (_activeProvider != null) return _activeProvider;

                if (IsCommandAvailable("nvidia-smi") || IsCommandAvailable("nvcc"))
                {
                    _activeProvider = new NvmlGpuProvider();
                }
                else if (IsCommandAvailable("rocminfo") || IsCommandAvailable("rocm-smi"))
                {
                    _activeProvider = new RocmGpuProvider();
                }
                else
                {
                    // Try Windows Performance Counters (Task Manager approach)
                    // This works without ROCm SDK or vendor-specific tools
                    _activeProvider = new WindowsPerfCounterGpuProvider();
                }

                return _activeProvider;
            }
        }

        private static bool IsCommandAvailable(string cmd)
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo =
                    {
                        FileName = "where",
                        Arguments = cmd,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                proc.Start();
                proc.WaitForExit();
                return proc.ExitCode == 0;
            }
            catch { return false; }
        }
    }

    // ------------------------ NVML Provider ------------------------

    internal sealed class NvmlGpuProvider : IGpuProvider
    {
        public string ProviderName => "NVIDIA (NVML)";

        public int GetGpuCount()
        {
            if (!EnsureInitialized()) return 0;
            int count = 0;
            while (NvmlGpu.TryGetGpuUtilization(count).HasValue)
            {
                count++;
            }
            return count;
        }

        public List<string> GetGpuNames()
        {
            var names = new List<string>();
            int index = 0;
            while (true)
            {
                if (!NvmlGpu.TryGetGpuUtilization(index).HasValue) break;
                names.Add($"GPU#{index}");
                index++;
            }
            return names;
        }

        public double? GetUtilization(int deviceIndex) => NvmlGpu.TryGetGpuUtilization(deviceIndex);
        public uint? GetPowerMilliwatts(int deviceIndex) => NvmlGpu.TryGetGpuPowerMilliwatts(deviceIndex);
        public long? GetTotalMemoryBytes(int deviceIndex) => NvmlGpu.TryGetGpuTotalMemoryBytes(deviceIndex);
        public long? GetUsedMemoryBytes(int deviceIndex) => NvmlGpu.TryGetGpuUsedMemoryBytes(deviceIndex);
        public string GetGpuName(int deviceIndex) => $"GPU#{deviceIndex}";

        private bool EnsureInitialized() => NvmlGpu.EnsureInitialized();

        private static class NvmlGpu
        {
            private static int _initialized;
            private static readonly Lock InitLock = new();

            public static bool EnsureInitialized()
            {
                if (Volatile.Read(ref _initialized) == 1) return true;
                lock (InitLock)
                {
                    if (_initialized == 1) return true;
                    try
                    {
                        var rc = nvmlInit_v2();
                        if (rc != NvmlReturn.Success) return false;
                        _initialized = 1;
                        AppDomain.CurrentDomain.ProcessExit += (_, __) => { try { _ = nvmlShutdown(); } catch { } };
                        return true;
                    }
                    catch { return false; }
                }
            }

            public static double? TryGetGpuUtilization(int deviceIndex)
            {
                if (!EnsureInitialized()) return null;
                var rc = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, out var device);
                if (rc != NvmlReturn.Success) return null;
                rc = nvmlDeviceGetUtilizationRates(device, out var util);
                return rc != NvmlReturn.Success ? null : util.gpu / 100.0;
            }

            public static uint? TryGetGpuPowerMilliwatts(int deviceIndex)
            {
                if (!EnsureInitialized()) return null;
                var rc = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, out var device);
                if (rc != NvmlReturn.Success) return null;
                rc = nvmlDeviceGetPowerUsage(device, out var milliwatts);
                return rc != NvmlReturn.Success ? null : milliwatts;
            }

            public static long? TryGetGpuTotalMemoryBytes(int deviceIndex)
            {
                if (!EnsureInitialized()) return null;
                var rc = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, out var device);
                if (rc != NvmlReturn.Success) return null;
                rc = nvmlDeviceGetMemoryInfo(device, out var memInfo);
                return rc != NvmlReturn.Success ? null : (long)memInfo.total;
            }

            public static long? TryGetGpuUsedMemoryBytes(int deviceIndex)
            {
                if (!EnsureInitialized()) return null;
                var rc = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, out var device);
                if (rc != NvmlReturn.Success) return null;
                rc = nvmlDeviceGetMemoryInfo(device, out var memInfo);
                return rc != NvmlReturn.Success ? null : (long)memInfo.used;
            }

            private enum NvmlReturn : int { Success = 0, ErrorUninitialized = 1, ErrorInvalidArgument = 2, ErrorNotSupported = 3, ErrorNoPermission = 4, ErrorAlreadyInitialized = 5, ErrorNotFound = 6, ErrorInsufficientSize = 7, ErrorUnknown = 999 }

            [StructLayout(LayoutKind.Sequential)] private struct nvmlUtilization_t { public uint gpu; public uint memory; }
            [StructLayout(LayoutKind.Sequential)] private struct nvmlDevice_t { public IntPtr Handle; }
            [StructLayout(LayoutKind.Sequential)] private struct nvmlMemory_t { public ulong total; public ulong free; public ulong used; }

            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlInit_v2();
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlShutdown();
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlDeviceGetHandleByIndex_v2(uint index, out nvmlDevice_t device);
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlDeviceGetUtilizationRates(nvmlDevice_t device, out nvmlUtilization_t utilization);
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlDeviceGetPowerUsage(nvmlDevice_t device, out uint powerMilliwatts);
            [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern NvmlReturn nvmlDeviceGetMemoryInfo(nvmlDevice_t device, out nvmlMemory_t memory);
        }
    }

    // ------------------------ Null Provider (Fallback) ------------------------

    internal sealed class NullGpuProvider : IGpuProvider
    {
        public string ProviderName => "None";
        public int GetGpuCount() => 0;
        public List<string> GetGpuNames() => [];
        public double? GetUtilization(int deviceIndex) => null;
        public uint? GetPowerMilliwatts(int deviceIndex) => null;
        public long? GetTotalMemoryBytes(int deviceIndex) => null;
        public long? GetUsedMemoryBytes(int deviceIndex) => null;
        public string GetGpuName(int deviceIndex) => "No GPU detected";
    }
}
