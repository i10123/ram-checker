using System.ComponentModel;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RAMChecker.Services;

public record MemorySnapshot(ulong Total, ulong Available, ulong? Committed, ulong? CommitLimit, ulong? Cache)
{
    public ulong? RemainingCommit => Committed is ulong used && CommitLimit is > 0
        ? CommitLimit.Value - Math.Min(used, CommitLimit.Value) : null;
    public ulong Used => Total - Available;
    public double LoadPercent => Total == 0 ? 0 : Used * 100d / Total;
    public static string Format(ulong bytes) => bytes < 1073741824
        ? $"{bytes / 1048576d:0.#} МБ" : $"{bytes / 1073741824d:0.0} ГБ";
    // Windows и другим программам оставляем не меньше 1 ГБ или 10 %
    public static long SafeTestBytes(MemorySnapshot snapshot)
    {
        ulong available = Math.Min(snapshot.Available, snapshot.RemainingCommit ?? snapshot.Available);
        ulong reserve = Math.Max(1UL << 30, snapshot.Total / 10);
        return (long)Math.Min((ulong)long.MaxValue, available - Math.Min(available, reserve));
    }
}

public static partial class MemoryMonitor
{
    public static void ReturnFreeMemory() => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true); // сборщик мусора

    // отключает переход в спящий режим Windows
    public static void KeepAwake(bool enabled)
    {
        if (SetThreadExecutionState(enabled ? 0x80000001u : 0x80000000u) == 0)
            System.Diagnostics.Trace.TraceWarning("Не удалось изменить режим сна Windows (KeepAwake: {0}).", enabled);
    }

    // запрашивает у Windows текущее состояние памяти
    public static MemorySnapshot Read()
    {
        var performanceInfo = new PerformanceInfo { Size = (uint)Marshal.SizeOf<PerformanceInfo>() };
        if (GetPerformanceInfo(ref performanceInfo, performanceInfo.Size))
        {
            ulong pageSize = (ulong)performanceInfo.PageSize;
            return new((ulong)performanceInfo.PhysicalTotal * pageSize, (ulong)performanceInfo.PhysicalAvailable * pageSize,
                (ulong)performanceInfo.CommitTotal * pageSize, (ulong)performanceInfo.CommitLimit * pageSize,
                (ulong)performanceInfo.SystemCache * pageSize);
        }

        var memoryStatus = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memoryStatus))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new(memoryStatus.TotalPhysical, memoryStatus.AvailablePhysical, null, null, null);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFileBytes, AvailablePageFileBytes, TotalVirtualBytes, AvailableVirtualBytes, AvailableExtendedVirtualBytes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInfo
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    // Запасной источник данных об ОЗУ. Возвращает объёмы в байтах.
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus memoryStatusBuffer);
    // Основной источник данных об ОЗУ, commit и кэше. Возвращает объёмы в страницах.
    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPerformanceInfo(ref PerformanceInfo performanceInformation, uint structureSize);
    // Устанавливает или снимает запрет на автоматический сон. Ноль означает ошибку.
    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint executionStateFlags);
}
