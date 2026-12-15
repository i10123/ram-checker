using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RAMChecker.Services;

public record BenchmarkResult(double ReadMegabytesPerSecond, double WriteMegabytesPerSecond, double CopyMegabytesPerSecond, double LatencyNanoseconds);

public static partial class MemoryBenchmark
{
    public static Task<BenchmarkResult> RunAsync() => Task.Run(() =>
    {
        int threadCount = Environment.ProcessorCount;
        int wordsPerThread = (int)(Math.Clamp(4 * GetL3CacheBytes(), 256L << 20, 1L << 30) / 4 / threadCount) & ~15;
        int totalWords = wordsPerThread * threadCount;
        if (totalWords * 8L > MemorySnapshot.SafeTestBytes(MemoryMonitor.Read()))
            throw new InvalidOperationException("Для измерения не хватает свободной памяти.");
        var source = new uint[totalWords];
        var destination = new uint[totalWords];
        var threadSums = new uint[threadCount];
        void RunOnAllCores(Action<int, int> threadWork) => Parallel.For(0, threadCount, threadIndex => threadWork(threadIndex, threadIndex * wordsPerThread));

        double Measure(Action measuredOperation)
        {
            measuredOperation();
            var measuredSeconds = new double[5];
            for (int attempt = 0; attempt < measuredSeconds.Length; attempt++)
            {
                long startTimestamp = Stopwatch.GetTimestamp();
                measuredOperation();
                measuredSeconds[attempt] = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;
            }
            Array.Sort(measuredSeconds);
            return totalWords * 4d / 1048576 / measuredSeconds[2];
        }

        double writeSpeed = Measure(() => RunOnAllCores((_, firstWord) => source.AsSpan(firstWord, wordsPerThread).Fill(0xA5A5A5A5u)));
        double readSpeed = Measure(() => RunOnAllCores((threadIndex, firstWord) =>
        {
            var vectorSum = Vector<uint>.Zero;
            foreach (var vector in MemoryMarshal.Cast<uint, Vector<uint>>(source.AsSpan(firstWord, wordsPerThread)))
                vectorSum += vector;
            threadSums[threadIndex] = Vector.Sum(vectorSum);
        }));
        double copySpeed = Measure(() => RunOnAllCores((_, firstWord) => source.AsSpan(firstWord, wordsPerThread).CopyTo(destination.AsSpan(firstWord, wordsPerThread))));

        if (threadSums.Any(threadSum => threadSum != unchecked(0xA5A5A5A5u * (uint)wordsPerThread)) || !source.AsSpan().SequenceEqual(destination))
            throw new InvalidOperationException("Данные после замера не совпали.");
        //задержка
        var nextIndex = MemoryMarshal.Cast<uint, int>(destination.AsSpan());
        const int WordsPerCacheLine = 16;
        for (int index = 0; index < totalWords; index += WordsPerCacheLine)
            nextIndex[index] = index;
        for (int lineIndex = totalWords / WordsPerCacheLine - 1; lineIndex > 0; lineIndex--)
        {
            int otherLineIndex = Random.Shared.Next(lineIndex);
            (nextIndex[lineIndex * WordsPerCacheLine], nextIndex[otherLineIndex * WordsPerCacheLine]) = (nextIndex[otherLineIndex * WordsPerCacheLine], nextIndex[lineIndex * WordsPerCacheLine]);
        }
        const int JumpCount = 10_000_000;
        int currentIndex = 0;
        long latencyStart = Stopwatch.GetTimestamp();
        for (int jump = 0; jump < JumpCount; jump++)
            currentIndex = nextIndex[currentIndex];
        double latencyNanoseconds = Stopwatch.GetElapsedTime(latencyStart).TotalNanoseconds / JumpCount;
        GC.KeepAlive(currentIndex);
        return new BenchmarkResult(readSpeed, writeSpeed, copySpeed, latencyNanoseconds);
    });

    private static long GetL3CacheBytes()
    {
        uint bufferLength = 0;
        GetLogicalProcessorInformation(null, ref bufferLength);
        var buffer = new byte[bufferLength];
        long totalCacheBytes = 0;
        int cacheOffset = IntPtr.Size * 2;
        int recordSize = cacheOffset + 16;
        if (GetLogicalProcessorInformation(buffer, ref bufferLength))
            for (int recordOffset = 0; recordOffset + recordSize <= bufferLength; recordOffset += recordSize)
                if (BitConverter.ToInt32(buffer, recordOffset + IntPtr.Size) == 2 && buffer[recordOffset + cacheOffset] == 3)
                    totalCacheBytes += BitConverter.ToUInt32(buffer, recordOffset + cacheOffset + 4);
        return totalCacheBytes;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLogicalProcessorInformation([Out] byte[]? buffer, ref uint bufferLength);
}
