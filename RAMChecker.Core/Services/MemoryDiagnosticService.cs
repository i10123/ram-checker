using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RAMChecker.Models;

namespace RAMChecker.Services;

public record DiagnosticProgress(string Stage, int Pass, int Passes, double Percent, TimeSpan Elapsed,
    long ErrorCount, long ProcessedBytes, byte[]? Map, MemoryError[]? Errors, byte[]? LiveMap = null);

public enum DiagnosticMode { Quick, Full, Continuous, Stress }

public static partial class MemoryDiagnosticService
{
    public const string Algorithm = "Свой адрес с инверсией"; // Значение для каждой ячейки вычисляется по её адресу, затем проверяется и инвертируется
    public const int MapSize = 256;
    public const byte NotChecked = 0, Ok = 1, Error = 2, Waiting = 3, Checking = 4, StepDone = 5;
    private static readonly string[] Steps = ["Заполнение", "Проверка вперёд", "Проверка назад"];
    private static readonly string[] Patterns = ["Свой адрес", "Шахматный шаблон", "Бегущая единица", "Случайный шаблон"];
    private static readonly SemaphoreSlim DiagnosticGate = new(1, 1);
    private const int CancellationCheckMask = 0xFFFF; // Отмена проверяется раз в 256 КБ

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Pattern(long address, int pass) => ((pass - 1) % 4) switch
    {
        // Свой адрес. Вычисляем число по номеру слова и номеру шаблона.
        0 => AddressPattern(address, pass),
        // Шахматный. В соседних словах чередуются 1010… и 0101….
        1 => ((address + pass / 4) & 1) == 0 ? 0xAAAAAAAAu : 0x55555555u,
        // Бегущая единица. В каждом следующем слове единица сдвигается на один бит.
        2 => 1u << (int)((address + pass / 4 + 3) % 32),
        // Псевдослучайный. Перемешиваем биты числа, вычисленного по номеру слова.
        _ => Xorshift(AddressPattern(address, pass))
    };

    private static uint AddressPattern(long address, int pass) =>
        unchecked(((uint)address * 0x9E3779B1u ^ (uint)(address >> 32) * 0x85EBCA6Bu) + (uint)pass * 0x7F4A7C15u);

    private static uint Xorshift(uint value)
    {
        value ^= value << 13;
        value ^= value >> 17;
        return value ^ value << 5;
    }

    public static string PatternName(int pass) => Patterns[(pass - 1) % 4];

    // заполнение блока
    public static void FillBlock(Span<uint> block, long firstAddress, int pass, CancellationToken cancellationToken = default)
    {
        for (int index = 0; index < block.Length; index++)
        {
            if ((index & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            block[index] = Pattern(firstAddress + index, pass);
        }
    }

    // Сверяет блок с ожидаемыми значениями и записывает инверсию
    public static int CheckBlock(Span<uint> block, long firstAddress, int pass, bool backward, Action<long, uint, uint> onError, CancellationToken cancellationToken = default)
    {
        int errorCount = 0;
        for (int position = 0; position < block.Length; position++)
        {
            if ((position & CancellationCheckMask) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int index = backward ? block.Length - 1 - position : position;
            uint expected = backward ? ~Pattern(firstAddress + index, pass) : Pattern(firstAddress + index, pass);
            uint actual = block[index];
            if (actual != expected)
            {
                errorCount++;
                onError(firstAddress + index, expected, actual);
                cancellationToken.ThrowIfCancellationRequested();
            }
            block[index] = ~expected;
        }   
        return errorCount;
    }

    public static Task<DiagnosticResult> RunAsync(long bytes, DiagnosticMode mode, bool stopOnFirstError,
        IProgress<DiagnosticProgress> progress, CancellationToken cancellationToken, bool imitation = false)
    {
        long wordsPerBlock = bytes / 4 / MapSize;
        if (bytes % (4 * MapSize) != 0 || wordsPerBlock is < 8 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Объём должен быть кратен 1 КБ и не меньше 8 КБ.");
        if (bytes > nint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Объём превышает предел для разрядности процесса.");
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        return Task.Run(async () =>
        {
            var result = new DiagnosticResult {
                RequestedBytes = bytes,
                Mode = ModeName(mode),
                AlgorithmName = Describe(mode)
            };
            try
            {
                await DiagnosticGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result.Status = DiagnosticStatus.Stopped;
                return result;
            }

            try
            {
                return Run(result, (int)wordsPerBlock, mode, stopOnFirstError, progress, imitation, cancellationToken);
            }
            finally
            {
                DiagnosticGate.Release();
            }
        });
    }

    private static unsafe DiagnosticResult Run(DiagnosticResult result, int blockWords, DiagnosticMode mode, bool stopOnFirstError,
        IProgress<DiagnosticProgress> progress, bool imitation, CancellationToken cancellationToken)
    {
        long bytes = result.RequestedBytes; // Запрошенный объём памяти
        using var currentProcess = Process.GetCurrentProcess(); // Процесс нашей программы
        var (originalMinWorkingSet, originalMaxWorkingSet) = (currentProcess.MinWorkingSet, currentProcess.MaxWorkingSet); // Исходные лимиты памяти процесса в ОЗУ
        bool bufferLocked = true; // Станет false, если закрепление не удалось
        bool restoreWorkingSet = false; // Нужно ли вернуть исходные лимиты
        var stopwatch = new Stopwatch(); // Замеряем время теста
        using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); // Связываем отмену теста с отменой запуска
        var blockAddresses = new nint[MapSize]; // Здесь будут адреса блоков
        int pass = 0, sentErrorCount = 0; // Номер цикла и число уже переданных ошибок
        long processedBytes = 0, cycleStart = 0, cycleBytes = 0; // Объём работы всего, на старте и за цикл
        long lastReport = -200; // Когда отправили последнее обновление
        var liveMap = new byte[MapSize]; // Текущее состояние каждого блока
        long lastCompletedFrame = -1000; // Когда показывали итоги последнего цикла
        bool mapChanged = true; // Нужно ли отправить обновлённую карту
        string stage = ""; // Название текущего шага
        var resultLock = new Lock(); // Обновляем результат по очереди
        Span<uint> GetBlock(int index) => new((void*)blockAddresses[index], blockWords); // Доступ к словам блока по его номеру

        void Report(bool force = false)
        {
            long now = stopwatch.ElapsedMilliseconds;
            if (!force && now - Interlocked.Read(ref lastReport) < 200) return;
            lock (resultLock)
            {
                if (!force && now - lastReport < 200) return;
                Interlocked.Exchange(ref lastReport, now);
                long done = Interlocked.Read(ref processedBytes);
                progress.Report(new(stage, pass, result.Passes, 100d * (done - cycleStart) / cycleBytes,
                    stopwatch.Elapsed, result.ErrorCount, done, mapChanged ? (byte[])result.Map.Clone() : null,
                    result.Errors.Count != sentErrorCount ? [.. result.Errors] : null, (byte[])liveMap.Clone()));
                mapChanged = false;
                sentErrorCount = result.Errors.Count;
            }
        }

        void OnError(int block, long address, uint expected, uint actual, bool parity = false)
        {
            lock (resultLock)
            {
                result.ErrorCount++;
                liveMap[block] = result.Map[block] = Error;
                mapChanged = true;
                if (result.Errors.Count < 1000)
                    result.Errors.Add(new(address * 4, expected, actual, parity ? stage + " · Нарушение чётности" : stage, pass));
            }
            // остановка при обнаружении ошибки
            if (stopOnFirstError)
            {
                stopSource.Cancel();
                stopSource.Token.ThrowIfCancellationRequested();
            }
        }

        try
        {
            stopSource.Token.ThrowIfCancellationRequested();
            // Настройка лимитов рабочего набора
            try
            {
                currentProcess.MaxWorkingSet = checked(originalMaxWorkingSet + (nint)bytes);
                restoreWorkingSet = true;
                currentProcess.MinWorkingSet = checked(originalMinWorkingSet + (nint)bytes);
            }
            catch (Exception exception) when (exception is Win32Exception or OverflowException) {
                bufferLocked = false;
            }
            stopwatch.Start();

            var parallelOptions = new ParallelOptions { CancellationToken = stopSource.Token };
            for (int index = 0; index < MapSize; index++)
            {
                parallelOptions.CancellationToken.ThrowIfCancellationRequested();
                blockAddresses[index] = VirtualAlloc(0, (nuint)blockWords * 4, 0x3000, 0x04);
                if (blockAddresses[index] == 0) throw new OutOfMemoryException();
                bufferLocked = bufferLocked && VirtualLock(blockAddresses[index], (nuint)blockWords * 4);
            }
            do
            {
                pass++;
                var plan = BuildPlan(mode, pass);
                // Процент цикла считаем по работе с его начала, общий счётчик продолжается
                cycleStart = processedBytes;
                cycleBytes = plan.Sum(step => step.WorkBytes(bytes));
                foreach (var step in plan)
                {
                    stage = step.Name;
                    result.Map.CopyTo(liveMap, 0);
                    liveMap.AsSpan().Replace(Ok, Waiting);
                    // Шаги идут по очереди, внутри шага блоки обрабатываются параллельно
                    Parallel.For(0, MapSize, parallelOptions, order =>
                    {
                        int block = step.Kind == Operation.Backward ? MapSize - 1 - order : order;
                        bool copy = step.Kind == Operation.Copy;
                        // При копировании работу выполняет только получатель, номер пары задаёт XOR с маской
                        if (copy && (block & step.PairMask) != step.Offset) return;
                        int partner = block ^ step.PairMask;
                        // Текущий статус блока не затирает найденную ошибку, при копировании отмечаем оба блока
                        void MarkLive(byte state)
                        {
                            if (result.Map[block] != Error) liveMap[block] = state;
                            if (copy && result.Map[partner] != Error) liveMap[partner] = state;
                        }
                        lock (resultLock) MarkLive(Checking);
                        Report();
                        long first = (long)block * blockWords;
                        var data = GetBlock(block);
                        var token = parallelOptions.CancellationToken;
                        // На шаге чётности отдельно помечаем ошибки с нечётным числом изменённых битов
                        void ErrorAt(long word, uint expected, uint actual) =>
                            OnError(block, word, expected, actual, step.Kind == Operation.Parity &&
                                (uint.PopCount(expected ^ actual) & 1) != 0);
                        // Подставляем ошибку в копию перед сверкой или после заполнения для следующей проверки
                        if (imitation && block == MapSize / 3 && step.Kind == Operation.CheckCopy)
                            data[7] ^= 1u << 5;
                        long traffic = RunStep(step, data, first, GetBlock(partner), block, ErrorAt, token);
                        if (imitation && block == MapSize / 3 && step.Inject)
                            data[7] ^= 1u << 5;
                        lock (resultLock)
                        {
                            // Отмечаем блок проверенным только после проверяющего шага и при отсутствии ошибки
                            if (step.VerifiesBlock && result.Map[block] == NotChecked)
                            {
                                result.Map[block] = Ok;
                                mapChanged = true;
                            }
                            MarkLive(StepDone);
                        }
                        Interlocked.Add(ref processedBytes, traffic); // прибавляет объём атомарно
                        Report();
                    });
                }
                result.Passes = pass;
                result.Map.CopyTo(liveMap, 0);
                // Итоговую карту отправляем отдельно, чтобы её было видно даже между обычными обновлениями
                if (pass == 1 || stopwatch.ElapsedMilliseconds - lastCompletedFrame >= 1000 ||
                    mode is DiagnosticMode.Quick or DiagnosticMode.Full)
                {
                    Report(force: true);
                    lastCompletedFrame = stopwatch.ElapsedMilliseconds;
                }
            } while (mode is DiagnosticMode.Continuous or DiagnosticMode.Stress);
            result.Status = DiagnosticStatus.Completed;
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == stopSource.Token && stopSource.IsCancellationRequested)
        {
            result.Status = cancellationToken.IsCancellationRequested ? DiagnosticStatus.Stopped : DiagnosticStatus.Errors;
        }
        catch (Exception exception)
        {
            result.Status = DiagnosticStatus.Failed;
            result.Detail = exception is OutOfMemoryException ? "Не удалось выделить память. Уменьшите объём и повторите проверку." : exception.Message;
        }
        finally
        {
            result.ProcessedBytes = processedBytes;
            result.ElapsedSeconds = stopwatch.Elapsed.TotalSeconds;
            if (!bufferLocked && result.Detail == "")
                result.Detail = "Буфер не удалось закрепить в оперативной памяти, часть страниц могла уйти в файл подкачки.";
            Free(blockAddresses);
            if (restoreWorkingSet)
            {
                try
                {
                    currentProcess.MinWorkingSet = originalMinWorkingSet;
                    currentProcess.MaxWorkingSet = originalMaxWorkingSet;
                }
                catch (Win32Exception) { }
            }
        }
        return result;
    }

    private static void Free(nint[] blockAddresses)
    {
        for (int blockIndex = 0; blockIndex < blockAddresses.Length; blockIndex++)
            if (blockAddresses[blockIndex] != 0)
                VirtualFree(blockAddresses[blockIndex], 0, 0x8000); // MEM_RELEASE
        Array.Clear(blockAddresses);
    }

    // выделяет память и возвращает адрес блока
    [LibraryImport("kernel32.dll")]
    private static partial nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);
    // пытается закрепить блок в ОП
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualLock(nint address, nuint size);
    // освобождает блок и снимает закрепление
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(nint address, nuint size, uint freeType);
}
