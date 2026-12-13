namespace RAMChecker.Models
{
    // Характеристики одного модуля памяти
    public class ModuleMemoryModel
    {
        public const string NoData = "Нет данных";

        public int Number { get; set; }
        public int Size_GB { get; set; }
        public string RAM_maker { get; set; } = NoData;
        public string RAM_partNumber { get; set; } = NoData;
        public string RAM_serialNumber { get; set; } = NoData;
        public string RAM_type { get; set; } = NoData;
        public string RAM_formFactor { get; set; } = NoData;
        public string RAM_slot { get; set; } = NoData;
        public string RAM_voltage { get; set; } = NoData;
        public string RAM_speed { get; set; } = NoData; // Настроенная из SMBIOS
        public string RAM_timings { get; set; } = NoData; // Тайминги CL-tRCD-tRP-tRAS по паспорту SPD
        public string RAM_tRC { get; set; } = NoData; // Тайминг tRC по паспорту SPD
        public string DisplayName => $"Модуль {Number} · {RAM_maker} {RAM_partNumber}";
    }
}
