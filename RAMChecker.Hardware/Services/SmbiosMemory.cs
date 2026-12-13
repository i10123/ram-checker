using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using RAMChecker.Models;

namespace RAMChecker.Services;

// Читает сведения об установленных планках ОЗУ из записей типа 17 (Memory Device) таблицы SMBIOS
public static partial class SmbiosMemory
{
    private const uint Signature = 0x52534D42; // 'RSMB' — «сырая» таблица SMBIOS
    private const int HeaderLength = 8;
    private const int MemoryDevice = 17, EndOfTable = 127;

    public static List<ModuleMemoryModel> Read()
    {
        uint tableSize = GetSystemFirmwareTable(Signature, 0, null, 0); // размер массива байт
        if (tableSize == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (tableSize < HeaderLength || tableSize > Array.MaxLength)
            throw new InvalidDataException("Недопустимый размер таблицы SMBIOS.");
        
        var rawTable = new byte[tableSize]; // создание буфера
        uint bytesWritten = GetSystemFirmwareTable(Signature, 0, rawTable, tableSize);
        if (bytesWritten == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (bytesWritten < HeaderLength || bytesWritten > tableSize)
            throw new InvalidDataException("Не удалось получить таблицу SMBIOS целиком.");

        return Parse(rawTable.AsSpan(0, (int)bytesWritten));
    }

    private static List<ModuleMemoryModel> Parse(ReadOnlySpan<byte> rawTable)
    {
        var modules = new List<ModuleMemoryModel>();
        uint tableLength = BinaryPrimitives.ReadUInt32LittleEndian(rawTable[4..]); // длина таблицы без заголовка
        if (tableLength > rawTable.Length - HeaderLength)
            return modules;

        int tableEnd = HeaderLength + (int)tableLength;
        for (int recordStart = HeaderLength; tableEnd - recordStart >= 4 && rawTable[recordStart] != EndOfTable;)
        {
            int formattedLength = rawTable[recordStart + 1]; // длина фиксированной части
            if (formattedLength < 4 || formattedLength > tableEnd - recordStart - 2)
                break;
            // Набор строк заканчивается двумя нулями подряд
            int stringsStart = recordStart + formattedLength;
            int stringsEnd = stringsStart;
            while (stringsEnd < tableEnd - 1 && (rawTable[stringsEnd] != 0 || rawTable[stringsEnd + 1] != 0))
                stringsEnd++;
            if (stringsEnd == tableEnd - 1)
                break;

            if (rawTable[recordStart] == MemoryDevice && formattedLength >= 0x1B && ParseMemoryDevice(rawTable[recordStart..stringsStart], rawTable[stringsStart..stringsEnd], modules.Count + 1) is { } parsedModule)
                modules.Add(parsedModule);
            recordStart = stringsEnd + 2;
        }
        return modules;
    }

    private static ModuleMemoryModel? ParseMemoryDevice(ReadOnlySpan<byte> record, ReadOnlySpan<byte> recordStrings, int moduleNumber)
    {
        static ushort ReadWord(ReadOnlySpan<byte> data, int offset) =>
            offset + 2 <= data.Length ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : (ushort)0;

        static string ReadString(ReadOnlySpan<byte> strings, int index)
        {
            for (int current = 1; index > 0 && !strings.IsEmpty; current++)
            {
                int terminator = strings.IndexOf((byte)0);
                if (current == index)
                {
                    var value = Encoding.ASCII.GetString(terminator < 0 ? strings : strings[..terminator]).Trim();
                    return value.Length == 0 ? ModuleMemoryModel.NoData : value;
                }
                if (terminator < 0)
                    break;
                strings = strings[(terminator + 1)..];
            }
            return ModuleMemoryModel.NoData;
        }

        ushort sizeField = ReadWord(record, 0x0C);
        long megabytes = sizeField switch
        {
            0 or 0xFFFF => 0,
            0x7FFF => ReadWord(record, 0x1C) | (long)(ReadWord(record, 0x1E) & 0x7FFF) << 16,
            _ => (sizeField & 0x8000) != 0 ? (sizeField & 0x7FFF) / 1024 : sizeField
        };
        if (megabytes == 0)
            return null;
        int speedMTs = ReadWord(record, 0x20), voltageMillivolts = ReadWord(record, 0x26);
        return new ModuleMemoryModel
        {
            Number = moduleNumber,
            Size_GB = (int)(megabytes >> 10),
            RAM_maker = ReadString(recordStrings, record[0x17]),
            RAM_partNumber = ReadString(recordStrings, record[0x1A]),
            RAM_serialNumber = ReadString(recordStrings, record[0x18]),
            RAM_type = record[0x12] switch {
                24 => "DDR3",
                26 => "DDR4",
                30 => "LPDDR4",
                34 => "DDR5",
                35 => "LPDDR5",
                _ => ModuleMemoryModel.NoData
            },
            RAM_formFactor = record[0x0E] switch {
                9 => "DIMM",
                13 => "SO-DIMM",
                _ => ModuleMemoryModel.NoData
            },
            RAM_slot = $"{ReadString(recordStrings, record[0x11])} · {ReadString(recordStrings, record[0x10])}",
            RAM_speed = speedMTs > 0 ? $"{speedMTs} MT/s ({speedMTs / 2} МГц)" : ModuleMemoryModel.NoData,
            RAM_voltage = voltageMillivolts > 0 ? $"{voltageMillivolts / 1000m:0.00} В" : ModuleMemoryModel.NoData
        };
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetSystemFirmwareTable(uint signature, uint tableId, [Out] byte[]? buffer, uint bufferSize);
}
