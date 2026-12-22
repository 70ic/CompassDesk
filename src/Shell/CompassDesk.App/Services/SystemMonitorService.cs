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
    private readonly Task _pollTask;
    private readonly object _pdhLock = new();

    private FILETIME _prevIdle;
    private FILETIME _prevKernel;
    private FILETIME _prevUser;
    private bool _hasPrevCpu;

    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuCounter;
    private bool _pdhReady;
    private bool _pdhPrimed;
    private bool _disposed;

    public SystemMetricsSnapshot Latest { get; private set; } = new(0, 0, 0, 0, null);
    public event Action<SystemMetricsSnapshot>? MetricsUpdated;

    public SystemMonitorService(ILogger logger, int intervalMs = 1500)
    {
        _logger = logger;
        InitializeCpuBaseline();
        InitializeGpuCounter();
        Latest = SampleInternal();
        _pollTask = Task.Run(() => PollLoopAsync(Math.Max(500, intervalMs), _cts.Token));
    }

    public async Task<MemoryCleanupResult> TrimMemorySafelyAsync(CancellationToken ct = default)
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
            var currentSessionId = Process.GetCurrentProcess().SessionId;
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
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (proc.Id <= 4 || ProtectedProcessNames.Contains(proc.ProcessName))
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

            var snapshot = SampleInternal();
            Latest = snapshot;
            MetricsUpdated?.Invoke(snapshot);

            _logger.Information("安全内存整理完成: 释放 {FreedMb:F1} MB | 整理进程数 {Trimmed} | 当前内存 {MemPct}%",
                freedMb, trimmed, snapshot.MemoryPercent);

            return new MemoryCleanupResult(freedMb, trimmed, snapshot);
        }, ct).ConfigureAwait(false);
    }

    private async Task PollLoopAsync(int intervalMs, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var snap = SampleInternal();
                Latest = snap;
                MetricsUpdated?.Invoke(snap);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "系统监控轮询异常。");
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
        lock (_pdhLock)
        {
            try
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 &&
                    PdhAddEnglishCounter(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) == 0)
                {
                    _pdhReady = true;
                    _pdhPrimed = PdhCollectQueryData(_pdhQuery) == 0;
                }
                else if (_pdhQuery != IntPtr.Zero)
                {
                    PdhCloseQuery(_pdhQuery);
                    _pdhQuery = IntPtr.Zero;
                }
            }
            catch
            {
                _pdhReady = false;
                if (_pdhQuery != IntPtr.Zero)
                {
                    try { PdhCloseQuery(_pdhQuery); } catch { }
                    _pdhQuery = IntPtr.Zero;
                }
            }
        }
    }

    private SystemMetricsSnapshot SampleInternal()
    {
        double cpu = SampleCpuPercent();
        var mem = ReadMemoryStatus();
        double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        double usedGb = (mem.ullTotalPhys > mem.ullAvailPhys ? (mem.ullTotalPhys - mem.ullAvailPhys) : 0UL) / (1024.0 * 1024.0 * 1024.0);
        double? gpu = SampleGpuPercent();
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
        lock (_pdhLock)
        {
            if (!_pdhReady || _pdhQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                if (PdhCollectQueryData(_pdhQuery) != 0)
                {
                    return null;
                }

                if (!_pdhPrimed)
                {
                    _pdhPrimed = true;
                    return null;
                }

                uint bufSize = 0;
                uint count = 0;
                PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref count, IntPtr.Zero);
                if (bufSize == 0 || count == 0)
                {
                    return 0.0;
                }

                var buf = Marshal.AllocHGlobal((int)bufSize);
                try
                {
                    if (PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref count, buf) != 0)
                    {
                        return null;
                    }

                    var structSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                    var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(buf, i * structSize));
                        if (item.FmtValue.CStatus is not (0 or 1))
                        {
                            continue;
                        }

                        var name = Marshal.PtrToStringUni(item.szName);
                        if (string.IsNullOrEmpty(name))
                        {
                            continue;
                        }

                        var luidPos = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
                        var engPos = name.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                        var key = luidPos >= 0 ? name[luidPos..] : (engPos >= 0 ? name[engPos..] : name);

                        byEngine.TryGetValue(key, out var prev);
                        byEngine[key] = prev + item.FmtValue.doubleValue;
                    }

                    double maxEngine = 0.0;
                    foreach (var val in byEngine.Values)
                    {
                        if (val > maxEngine)
                        {
                            maxEngine = val;
                        }
                    }

                    return Math.Clamp(maxEngine, 0.0, 100.0);
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cts.Cancel();

        try
        {
            _pollTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Ignore cancellation timeout on exit
        }

        lock (_pdhLock)
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhGpuCounter = IntPtr.Zero;
                _pdhReady = false;
            }
        }

        _cts.Dispose();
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
