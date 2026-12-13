using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using System.Windows;
using System.Windows.Media;
using RAMChecker.Helpers;
using RAMChecker.Models;
using RAMChecker.Services;

namespace RAMChecker.ViewModels;

public record BarItem(string Name, string Value, double RelativeSpeed);

public class OverviewViewModel : ObservableObject
{
    private const double ChartLeft = 58, ChartRight = 600, ChartTop = 34, ChartBottom = 136; // Границы графика
    private readonly MainViewModel main; // Главная модель окна
    private readonly Queue<double> loadSamples = new(); // Замеры загрузки ОЗУ
    public PointCollection CommitPoints { get; private set; } = []; // Точки линии commit
    public PointCollection CommitArea { get; private set; } = []; // Точки заливки графика commit
    private readonly Queue<double> commits = new(); // Замеры загрузки commit
    private string wheaErrors = "…"; // Ошибки памяти из журнала Windows

    public ObservableCollection<ModuleMemoryModel> ModulesMemory { get; } = []; // Список модулей памяти
    public MemorySnapshot? Memory { get; private set; } // Последний снимок памяти
    public PointCollection UsagePoints { get; private set; } = []; // Точки линии загрузки ОЗУ
    public PointCollection UsageArea { get; private set; } = []; // Точки заливки графика ОЗУ
    public List<BarItem> BenchmarkBars { get; private set; } = []; // Полоски результатов замера скорости
    public string BenchmarkText { get; private set; } = "Замер ещё не выполнялся"; // Текст состояния или результата замера
    public bool BenchmarkRunning { get; private set; } // Признак активного замера скорости
    public string SpdStatus { get; private set; } = ""; // Сообщение о чтении SPD
    public bool NeedsAdministrator { get; } = !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); // Нужен ли запуск от администратора
    public RelayCommand BenchmarkCommand { get; } // Команда замера скорости
    public RelayCommand AdministratorCommand { get; } // Команда перезапуска от администратора

    public string TotalText => Memory is null ? "—" : MemorySnapshot.Format(Memory.Total); // Общий объём ОЗУ
    public string UsedText => Memory is null ? "—" : $"{MemorySnapshot.Format(Memory.Used)} · {Memory.LoadPercent:0}%"; // Занятый объём и процент загрузки ОЗУ
    public string LoadText => Memory is null ? "—" : $"{Memory.LoadPercent:0}%"; // Процент загрузки ОЗУ
    public string CommitText => Memory is { Committed: ulong committedBytes, CommitLimit: ulong commitLimitBytes } ? $"{MemorySnapshot.Format(committedBytes)} из {MemorySnapshot.Format(commitLimitBytes)}" : "—"; // Текущий объём commit и его лимит
    public string CommitPercentText => Memory is { Committed: ulong committedBytes, CommitLimit: > 0 } ? $"{100d * committedBytes / Memory.CommitLimit.Value:0}%" : "—"; // Процент использованного лимита commit
    public GridLength CommitUsed => new(Memory?.Committed ?? 0, GridUnitType.Star); // Ширина занятой части полосы commit
    public GridLength CommitFree => new(Memory?.RemainingCommit ?? 1, GridUnitType.Star); // Ширина свободной части полосы commit
    public List<KeyValuePair<string, string>> MemoryRows { get; private set; } = []; // Строки таблицы показателей памяти
    public string AvailableText => Memory is null ? "—" : MemorySnapshot.Format(Memory.Available); // Доступный объём ОЗУ
    public bool Loading { get; private set; } = true; // Признак загрузки сведений о модулях
    public string ModulesText => Loading ? "…" : $"{ModulesMemory.Count} шт. · {ModulesMemory.FirstOrDefault()?.RAM_type ?? "—"}"; // Количество модулей и тип первого

    public OverviewViewModel(MainViewModel main)
    {
        this.main = main;
        BenchmarkCommand = new(async () => await BenchmarkAsync(), () => !BenchmarkRunning && !main.Test.IsRunning);
        AdministratorCommand = new(RestartAsAdministrator, () => !BenchmarkRunning && !main.Test.IsRunning);
    }

    public void RefreshLanguage() => NotifyChanged();

    public ModuleMemoryModel? SelectedModule
    {
        get;
        set
        {
            field = value;
            NotifyChanged();
        }
    }

    public List<KeyValuePair<string, string>> ModuleRows
    {
        get
        {
            if (SelectedModule is not { } module)
                return [];

            List<KeyValuePair<string, string>> rows =
            [
                new("Производитель", module.RAM_maker), new("Модель", module.RAM_partNumber), new("Серийный номер", module.RAM_serialNumber),
                new("Тип", $"{module.RAM_type} {module.RAM_formFactor}"), new("Объём", $"{module.Size_GB} ГБ"), new("Слот", module.RAM_slot),
                new("Настроенная скорость", module.RAM_speed)
            ];
            if (module.RAM_timings != ModuleMemoryModel.NoData)
            {
                rows.Add(new("Тайминги: CL, tRCD, tRP, tRAS", module.RAM_timings));
                rows.Add(new("tRC", module.RAM_tRC));
            }
            rows.Add(new("Напряжение", module.RAM_voltage));
            return rows;
        }
    }

    public async Task LoadModulesAsync()
    {
        try
        {
            var modules = await Task.Run(SmbiosMemory.Read);
            if (!NeedsAdministrator)
                await Task.Run(() => ReadSpd(modules));
            foreach (var module in modules)
                ModulesMemory.Add(module);
            SelectedModule = ModulesMemory.FirstOrDefault();
        }
        catch (Exception ex) { main.Notice = "Не удалось получить сведения о модулях: " + ex.Message; }
        Loading = false;
        NotifyChanged();
        await ReadWheaAsync();
    }

    // Читает SPD — паспортные данные планок памяти
    private void ReadSpd(List<ModuleMemoryModel> modules)
    {
        try
        {
            using var sensorBus = new SpdReader();
            var spdInfos = sensorBus.ReadAll();
            // Тайминги показываем только при уникальном совпадении серийного номера.
            var modulesBySerial = modules.ToLookup(module => module.RAM_serialNumber.Trim(), StringComparer.OrdinalIgnoreCase);
            var spdBySerial = spdInfos
                .Where(info => info.SerialNumber is not ("" or "00000000" or "FFFFFFFF"))
                .ToLookup(info => info.SerialNumber, StringComparer.OrdinalIgnoreCase);
            int matchedCount = 0;
            foreach (var group in modulesBySerial)
            {
                var matchingSpd = spdBySerial[group.Key];
                if (group.Count() != 1 || matchingSpd.Count() != 1)
                    continue;

                var module = group.Single();
                var info = matchingSpd.Single();
                module.RAM_timings = $"{info.CasLatency}-{info.RasToCasDelay}-{info.RowPrecharge}-{info.RowActiveTime}";
                module.RAM_tRC = info.RowCycleTime.ToString();
                matchedCount++;
            }
            SpdStatus = spdInfos.Count == 0 ? "Паспорт SPD DDR4 или DDR5 не найден на шине SMBus."
                : matchedCount == 0 ? "Тайминги SPD не сопоставлены с планками по серийным номерам."
                : matchedCount < modules.Count ? $"Паспорт SPD найден у {matchedCount} из {modules.Count} модулей."
                : "";
        }
        catch (DllNotFoundException) { SpdStatus = "Для таймингов установите драйвер PawnIO."; }
        catch (Exception ex) { SpdStatus = "Шина SMBus недоступна: " + ex.Message; }
    }

    public async Task ReadWheaAsync() => wheaErrors = await Task.Run(ReadWhea);

    // Читает журнал Windows и возвращает кол-во событий и время самого свежего события
    private static string ReadWhea()
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and EventID=47]]") { ReverseDirection = true });
            int eventCount = 0;
            DateTime? lastEventTime = null;
            for (var eventRecord = reader.ReadEvent(); eventRecord is not null; eventRecord = reader.ReadEvent())
                using (eventRecord)
                {
                    lastEventTime ??= eventRecord.TimeCreated;
                    eventCount++;
                }
            return eventCount == 0 ? "Нет" : $"{eventCount}, последняя {lastEventTime:dd.MM.yyyy HH:mm}";
        }
        catch (Exception) { return ModuleMemoryModel.NoData; }
    }

    // Считывает текущее состояние памяти и обновляет показатели и графики
    public void Tick()
    {
        try
        {
            Memory = MemoryMonitor.Read();
            if (Memory.Committed is ulong used && Memory.CommitLimit is > 0)
            {
                commits.Enqueue(100.0 * used / Memory.CommitLimit.Value);
                if (commits.Count > 60) commits.Dequeue();
            }
            else commits.Clear();
            loadSamples.Enqueue(Memory.LoadPercent);
            if (loadSamples.Count > 60)
                loadSamples.Dequeue();
            UpdateMemoryRows(Memory);
            UpdateChart();
        }
        catch (Exception ex) {
            main.Notice = "Мониторинг недоступен: " + ex.Message;
        }
        NotifyChanged(nameof(TotalText), nameof(UsedText), nameof(AvailableText), nameof(LoadText), nameof(CommitText), nameof(CommitPercentText), nameof(CommitUsed), nameof(CommitFree));
    }

    // Строит линии и заливку графиков загрузки RAM и commit по накопленным замерам
    public void UpdateChart()
    {
        if (loadSamples.Count == 0)
            return;
        double ChartX(int count, int index) => ChartLeft + (60 - count + index) * (ChartRight - ChartLeft) / 59d;
        double ChartY(double percent) => ChartBottom - percent * (ChartBottom - ChartTop) / 100d;
        var chartPoints = loadSamples.Select((loadPercent, sampleIndex) => new Point(ChartX(loadSamples.Count, sampleIndex), ChartY(loadPercent))).ToList();
        UsagePoints = [.. chartPoints];
        UsageArea = [.. chartPoints.Append(new(ChartRight, ChartBottom)).Append(new(chartPoints[0].X, ChartBottom))];
        UsagePoints.Freeze();
        UsageArea.Freeze();
        var commitPoints = commits.Select((value, sampleIndex) => new Point(ChartX(commits.Count, sampleIndex), ChartY(value))).ToList();
        CommitPoints = [.. commitPoints];
        CommitArea = [.. commitPoints.Append(new(ChartRight, ChartBottom)).Append(new(commitPoints.Count > 0 ? commitPoints[0].X : ChartRight, ChartBottom))];
        CommitPoints.Freeze();
        CommitArea.Freeze();
        NotifyChanged(nameof(CommitPoints), nameof(CommitArea), nameof(UsagePoints), nameof(UsageArea));
    }

    private void UpdateMemoryRows(MemorySnapshot snapshot)
    {
        List<KeyValuePair<string, string>> rows =
        [
            new("Системный кэш", snapshot.Cache is ulong cache ? MemorySnapshot.Format(cache) : ModuleMemoryModel.NoData),
            new("Остаток лимита выделения", snapshot.RemainingCommit is ulong remaining ? MemorySnapshot.Format(remaining) : ModuleMemoryModel.NoData),
            new("Доступно для проверки", MemorySnapshot.Format((ulong)MemorySnapshot.SafeTestBytes(snapshot))),
            new("Ошибки памяти в журнале Windows", wheaErrors)
        ];
        if (rows.SequenceEqual(MemoryRows))
            return;
        MemoryRows = rows;
        NotifyChanged(nameof(MemoryRows));
    }

    private async Task BenchmarkAsync()
    {
        BenchmarkRunning = true;
        BenchmarkText = "Идёт замер…";
        NotifyChanged();
        try
        {
            var benchmark = await MemoryBenchmark.RunAsync();
            double bestSpeed = Math.Max(benchmark.ReadMegabytesPerSecond, Math.Max(benchmark.WriteMegabytesPerSecond, benchmark.CopyMegabytesPerSecond));
            BenchmarkBars = [.. new[] { ("Чтение", benchmark.ReadMegabytesPerSecond), ("Запись", benchmark.WriteMegabytesPerSecond), ("Копирование", benchmark.CopyMegabytesPerSecond) }
                .Select(bar => new BarItem(bar.Item1, $"{bar.Item2:N0} МБ/с", bestSpeed > 0 ? bar.Item2 / bestSpeed : 0))];
            BenchmarkText = $"Задержка: {benchmark.LatencyNanoseconds:0.0} нс";
        }
        catch (Exception ex) { BenchmarkText = "Замер не выполнен: " + ex.Message; }
        MemoryMonitor.ReturnFreeMemory();
        BenchmarkRunning = false;
        NotifyChanged();
    }

    private void RestartAsAdministrator()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Environment.GetCommandLineArgs().Skip(1)) { UseShellExecute = true, Verb = "runas" });
            Application.Current.MainWindow.Close();
        }
        catch (Exception) { }
    }
}
