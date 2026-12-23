using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Serilog;

namespace CompassDesk.App.Services;

public sealed record SystemMetricsSnapshot(
    double CpuPercent,
    int MemoryPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    double? GpuPercent);

public sealed record MemoryCleanupResult(
    double FreedMb,
    int TrimmedProcesses,
    SystemMetricsSnapshot Snapshot);

/// <summary>
/// Lightweight native Win32/PDH system monitor (CPU, RAM, GPU) with safe working-set memory trimming.
/// Uses zero external packages and zero pruned BCL dependencies.
/// </summary>
public sealed class SystemMonitorService : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "dwm",
        "audiodg",
        "MsMpEng",
        "Memory Compression",
        "fontdrvhost",
        "WmiPrvSE"
    };

    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private readonly Task _pollTask;
    private readonly Dictionary<string, double> _usageByEngine = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _paused;
    private long _lastSampleTickMs;

    private FILETIME _prevIdle;
    private FILETIME _prevKernel;
    private FILETIME _prevUser;
    private bool _hasPrevCpu;

    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuCounter;
    private IntPtr _gpuBuffer;
    private uint _gpuBufferSize;
    private bool _pdhReady;
    private bool _pdhPrimed;
    private int _disposed;

    public SystemMetricsSnapshot Latest { get; private set; } = new(0, 0, 0, 0, null);
    public event Action<SystemMetricsSnapshot>? MetricsUpdated;

    public SystemMonitorService(ILogger logger, int intervalMs = 1500)
    {
        _logger = logger;
        InitializeCpuBaseline();
        Latest = CreateSnapshot(0, ReadMemoryStatus(), null);
        var token = _cts.Token;
        _pollTask = Task.Run(() => PollLoopAsync(Math.Max(500, intervalMs), token));
    }

    public void SetPaused(bool paused)
    {
        var wasPaused = _paused;
        _paused = paused;
        if (wasPaused && !paused && Volatile.Read(ref _disposed) == 0 &&
            Environment.TickCount64 - Volatile.Read(ref _lastSampleTickMs) >= 500)
        {
            try
            {
                if (_wakeSignal.CurrentCount == 0)
                {
                    _wakeSignal.Release();
                }
            }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task<MemoryCleanupResult> TrimMemorySafelyAsync(CancellationToken ct = default)
    {
        await _trimGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
            var before = ReadMemoryStatus();
            var availBefore = before.ullAvailPhys;

            // 1. Compact this app's own managed heap first
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                EmptyWorkingSet(GetCurrentProcess());
            }
            catch
            {
                // Ignore self-trim errors
            }

            // 2. Safely trim non-critical user-accessible process working sets (never kills/suspends anything)
            int trimmed = 0;
            using var current = Process.GetCurrentProcess();
            var currentSessionId = current.SessionId;
            Process[] procs;
            try
            {
                procs = Process.GetProcesses();
            }
            catch
            {
                procs = Array.Empty<Process>();
            }

            foreach (var proc in procs)
            {
                try
                {
                    if (ct.IsCancellationRequested || proc.Id <= 4 || proc.Id == Environment.ProcessId ||
                        ProtectedProcessNames.Contains(proc.ProcessName))
                    {
                        continue;
                    }

                    int sessionId;
                    try
                    {
                        sessionId = proc.SessionId;
                    }
                    catch
                    {
                        continue;
                    }

                    if (sessionId != currentSessionId)
                    {
                        continue;
                    }

                    var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, proc.Id);
                    if (handle == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        if (EmptyWorkingSet(handle))
                        {
                            trimmed++;
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                catch
                {
                    // Skip inaccessible/exiting processes cleanly
                }
                finally
                {
                    proc.Dispose();
                }
            }

            var after = ReadMemoryStatus();
            var freedBytes = after.ullAvailPhys > availBefore ? (after.ullAvailPhys - availBefore) : 0UL;
            var freedMb = freedBytes / (1024.0 * 1024.0);

            var previous = Latest;
            var snapshot = CreateSnapshot(previous.CpuPercent, after, previous.GpuPercent);
            Latest = snapshot;
            MetricsUpdated?.Invoke(snapshot);

            _logger.Information("安全内存整理完成: 释放 {FreedMb:F1} MB | 整理进程数 {Trimmed} | 当前内存 {MemPct}%",
                freedMb, trimmed, snapshot.MemoryPercent);

                return new MemoryCleanupResult(freedMb, trimmed, snapshot);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _trimGate.Release();
        }
    }

    private async Task PollLoopAsync(int intervalMs, CancellationToken ct)
    {
        try
        {
            // PDH 初始化和采样都在同一后台任务中进行。
            ct.ThrowIfCancellationRequested();
            InitializeGpuCounter();
            while (!ct.IsCancellationRequested)
            {
                await _wakeSignal.WaitAsync(intervalMs, ct).ConfigureAwait(false);
                if (_paused) continue;
                var snap = CreateSnapshot(SampleCpuPercent(), ReadMemoryStatus(), SampleGpuPercent());
                Volatile.Write(ref _lastSampleTickMs, Environment.TickCount64);
                if (ct.IsCancellationRequested) return;
                Latest = snap;
                MetricsUpdated?.Invoke(snap);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "系统监控轮询异常。");
        }
        finally
        {
            if (_pdhQuery != IntPtr.Zero) PdhCloseQuery(_pdhQuery);
            if (_gpuBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_gpuBuffer);
        }
    }

    private void InitializeCpuBaseline()
    {
        try
        {
            if (GetSystemTimes(out _prevIdle, out _prevKernel, out _prevUser))
            {
                _hasPrevCpu = true;
            }
        }
        catch
        {
            _hasPrevCpu = false;
        }
    }

    private void InitializeGpuCounter()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 &&
                PdhAddEnglishCounter(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) == 0)
            {
                _pdhReady = true;
                _pdhPrimed = PdhCollectQueryData(_pdhQuery) == 0;
            }
        }
        catch (Exception ex)
        {
            _pdhReady = false;
            _logger.Debug(ex, "GPU 计数器不可用。");
        }
    }

    private static SystemMetricsSnapshot CreateSnapshot(double cpu, MEMORYSTATUSEX mem, double? gpu)
    {
        double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = (mem.ullTotalPhys > mem.ullAvailPhys ? (mem.ullTotalPhys - mem.ullAvailPhys) : 0UL) / (1024.0 * 1024.0 * 1024.0);
        return new SystemMetricsSnapshot(cpu, (int)mem.dwMemoryLoad, usedGb, totalGb, gpu);
    }

    private double SampleCpuPercent()
    {
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
            {
                return Latest.CpuPercent;
            }

            if (!_hasPrevCpu)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasPrevCpu = true;
                return 0;
            }

            var idleDelta = idle.ToUInt64() - _prevIdle.ToUInt64();
            var kernelDelta = kernel.ToUInt64() - _prevKernel.ToUInt64();
            var userDelta = user.ToUInt64() - _prevUser.ToUInt64();

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            var total = kernelDelta + userDelta;
            if (total == 0)
            {
                return Latest.CpuPercent;
            }

            var busy = total > idleDelta ? (total - idleDelta) : 0UL;
            return Math.Clamp(busy * 100.0 / total, 0.0, 100.0);
        }
        catch
        {
            return Latest.CpuPercent;
        }
    }

    private static MEMORYSTATUSEX ReadMemoryStatus()
    {
        var stat = new MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
        };
        GlobalMemoryStatusEx(ref stat);
        return stat;
    }

    private double? SampleGpuPercent()
    {
        if (!_pdhReady || _pdhQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero) return null;

        try
        {
            if (PdhCollectQueryData(_pdhQuery) != 0) return null;
            if (!_pdhPrimed)
            {
                _pdhPrimed = true;
                return null;
            }

            uint count = 0;
            var size = _gpuBufferSize;
            var result = PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref size, ref count, _gpuBuffer);
            if (result != 0 && _gpuBuffer != IntPtr.Zero && size <= _gpuBufferSize)
            {
                size = 0;
                PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref size, ref count, IntPtr.Zero);
            }
            if (result != 0 && size > _gpuBufferSize)
            {
                var buffer = Marshal.AllocHGlobal(checked((int)size));
                if (_gpuBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_gpuBuffer);
                _gpuBuffer = buffer;
                _gpuBufferSize = size;
                result = PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref size, ref count, buffer);
            }
            if (result != 0) return null;

            var structSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            if (count > _gpuBufferSize / structSize) return null;
            _usageByEngine.Clear();
            double maxEngine = 0;
            var useDirectRead = IntPtr.Size == 8 && structSize == 24;
            for (int i = 0; i < count; i++)
            {
                var itemPtr = IntPtr.Add(_gpuBuffer, i * structSize);
                uint cStatus;
                double usage;
                IntPtr namePtr;
                if (useDirectRead)
                {
                    cStatus = (uint)Marshal.ReadInt32(itemPtr, 8);
                    usage = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(itemPtr, 16));
                    if (cStatus is not (0 or 1) || usage <= 0 || !double.IsFinite(usage)) continue;
                    namePtr = Marshal.ReadIntPtr(itemPtr, 0);
                }
                else
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                    cStatus = item.FmtValue.CStatus;
                    usage = item.FmtValue.doubleValue;
                    if (cStatus is not (0 or 1) || usage <= 0 || !double.IsFinite(usage)) continue;
                    namePtr = item.szName;
                }

                var name = Marshal.PtrToStringUni(namePtr);
                if (string.IsNullOrEmpty(name)) continue;
                var pos = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
                if (pos < 0) pos = name.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                var key = pos < 0 ? name : name[pos..];
                _usageByEngine.TryGetValue(key, out var prev);
                _usageByEngine[key] = prev + usage;
                maxEngine = Math.Max(maxEngine, prev + usage);
            }

            return Math.Min(maxEngine, 100.0);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _ = _pollTask.ContinueWith(_ =>
        {
            _cts.Dispose();
            _wakeSignal.Dispose();
        }, TaskScheduler.Default);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
