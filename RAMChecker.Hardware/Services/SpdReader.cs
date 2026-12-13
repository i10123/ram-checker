using System.Buffers.Binary;

namespace RAMChecker.Services;

public record SpdInfo(byte Address, int CasLatency, int RasToCasDelay, int RowPrecharge, int RowActiveTime, int RowCycleTime)
{
    public string SerialNumber { get; init; } = "";
}

// Читает тайминги и серийные номера планок из SPD по шине SMBus.
public sealed class SpdReader : IDisposable
{
    private const long SmbusWrite = 0, SmbusRead = 1, ByteTransfer = 1, ByteDataTransfer = 2;
    private readonly PawnIO smbusDriver;
    private readonly Mutex busLock;
    private readonly bool isAmdController;
    private readonly Lock lifetimeLock = new();
    private bool disposed;

    public SpdReader()
    {
        // PIIX4 для AMD, I801 — для Intel
        isAmdController = true;
        try
        {
            smbusDriver = new PawnIO("SmbusPIIX4.bin");
        }
        catch (Exception exception) when (exception is not DllNotFoundException)
        {
            smbusDriver = new PawnIO("SmbusI801.bin");
            isAmdController = false;
        }
        try
        {
            busLock = new(false, @"Global\Access_SMBUS.HTP.Method");
        }
        catch
        {
            smbusDriver.Dispose();
            throw;
        }
    }

    public List<SpdInfo> ReadAll() => RunWithBusLock(() =>
    {
        var result = new List<SpdInfo>();
        var ddr4ResultIndexes = new List<int>();
        // Проверяем восемь возможных адресов SPD, если чтение не удалось, идём дальше
        for (byte address = 0x50; address <= 0x57; address++)
        {
            if (ReadBytes(address, 0, 128) is not { } spdBytes)
                continue;
            // 0x51 и 0x18 — первые байты ответа хаба DDR5.
            if (spdBytes is [0x51, 0x18, ..])
            {
                if (ReadDdr5(address) is { } ddr5Info)
                    result.Add(ddr5Info);
            }
            else if (DecodeDdr4(address, spdBytes) is { } info)
            {
                ddr4ResultIndexes.Add(result.Count);
                result.Add(info);
            }
        }
        // На второй странице DDR4 дочитываем серийный номер.
        if (ddr4ResultIndexes.Count > 0)
        {
            try
            {
                SetPage(1);
                foreach (int resultIndex in ddr4ResultIndexes)
                {
                    var info = result[resultIndex];
                    if (ReadBytes(info.Address, 325 - 256, 4) is { } serialBytes)
                        result[resultIndex] = info with { SerialNumber = Convert.ToHexString(serialBytes) };
                }
            }
            finally { SetPage(0); } // Возвращаем первую страницу даже при ошибке
        }
        return result;
    });

    private byte[]? ReadBytes(byte address, int firstRegister, int byteCount)
    {
        var readBuffer = new byte[byteCount];
        var output = new long[1];
        for (int offset = 0; offset < byteCount; offset++)
        {
            if (!smbusDriver.Execute("ioctl_smbus_xfer", [address, SmbusRead, firstRegister + offset, ByteDataTransfer], output, out nuint returned)
                || returned != 1 || output[0] is < 0 or > byte.MaxValue)
                return null;
            readBuffer[offset] = (byte)output[0];
        }
        return readBuffer;
    }

    private void SetPage(int page) => smbusDriver.Execute("ioctl_smbus_xfer", [0x36 + page, SmbusWrite, 0, ByteTransfer, 0], new long[1]); // переключает страницу SPD у DDR4

    private SpdInfo? ReadDdr5(byte address)
    {
        const int pageSize = 128;
        const int serialOffset = 517;
        const int serialLength = 4;
        var spdBytes = new byte[serialOffset + serialLength];
        try
        {
            for (int page = 0, offset = 0; offset < spdBytes.Length; page++, offset += pageSize)
            {
                // С последней страницы читаем только до конца серийного номера.
                int byteCount = Math.Min(pageSize, spdBytes.Length - offset);
                if (!WriteRegister(address, 11, page) || ReadBytes(address, 0x80, byteCount) is not { } pageBytes)
                    return null;
                pageBytes.CopyTo(spdBytes, offset);
            }
        }
        finally
        {
            WriteRegister(address, 11, 0);
        }
        return DecodeDdr5(address, spdBytes) is { } info
            ? info with { SerialNumber = Convert.ToHexString(spdBytes, serialOffset, serialLength) }
            : null;
    }

    private bool WriteRegister(byte address, int register, int value) =>
        smbusDriver.Execute("ioctl_smbus_xfer", [address, SmbusWrite, register, ByteDataTransfer, value], new long[1]);

    public static SpdInfo? DecodeDdr4(byte address, byte[] spd)
    {
        // Проверяем длину, тип DDR4 и совпадение CRC с числом в паспорте
        if (spd.Length < 128 || spd[2] != 0x0C || Crc16(spd, 126) != (spd[126] | spd[127] << 8))
            return null;

        // Время в DDR4 хранится в шагах по 125 пс с отдельной знаковой поправкой
        int ToPicoseconds(int coarseSteps, int fineCorrectionIndex) => coarseSteps * 125 + (sbyte)spd[fineCorrectionIndex];
        int clockPeriod = ToPicoseconds(spd[18], 125);
        // Проверяем длительность такта и коды характеристик планки
        if (clockPeriod is < 625 or > 1500 || (spd[12] & 7) > 3 || (spd[13] & 7) > 3 || (spd[4] & 0x0F) > 9)
            return null;

        // Переводим задержки из пикосекунд в такты памяти
        int minimumCasClocks = PicosecondsToClocks(ToPicoseconds(spd[24], 123), clockPeriod), rasToCasDelay = PicosecondsToClocks(ToPicoseconds(spd[25], 122), clockPeriod), rowPrecharge = PicosecondsToClocks(ToPicoseconds(spd[26], 121), clockPeriod);
        int rowActiveTime = PicosecondsToClocks(((spd[27] & 0x0F) << 8 | spd[28]) * 125, clockPeriod), rowCycleTime = PicosecondsToClocks(ToPicoseconds((spd[27] >> 4) << 8 | spd[29], 120), clockPeriod);

        // Ищем первый поддерживаемый CL не ниже расчётного. Список начинается с CL7 или CL23
        int firstListedCas = (spd[23] & 0x80) != 0 ? 23 : 7;
        uint supportedCasMask = BinaryPrimitives.ReadUInt32LittleEndian(spd.AsSpan(20)) & 0x3FFFFFFF;
        int casLatency = Math.Max(firstListedCas, minimumCasClocks);
        while (casLatency < firstListedCas + 30 && (supportedCasMask >> (casLatency - firstListedCas) & 1) == 0)
            casLatency++;
        if (casLatency >= firstListedCas + 30 || new[] { minimumCasClocks, rasToCasDelay, rowPrecharge, rowActiveTime, rowCycleTime }.Min() <= 0)
            return null;
        return new(address, casLatency, rasToCasDelay, rowPrecharge, rowActiveTime, rowCycleTime);
    }

    public static SpdInfo? DecodeDdr5(byte address, byte[] spd)
    {
        // Проверяем длину, тип DDR5 и совпадение CRC с числом в паспорте
        if (spd.Length < 512 || spd[2] != 0x12 || Crc16(spd, 510) != (spd[510] | spd[511] << 8))
            return null;

        // Время в DDR5 хранится в пикосекундах, младший байт идёт первым
        int ReadPicoseconds(int spdOffset) => spd[spdOffset] | spd[spdOffset + 1] << 8;
        int clockPeriod = ReadPicoseconds(20);
        // Проверяем длительность такта и коды характеристик планки
        int densityCode = spd[4] & 0x1F, packageCode = spd[4] >> 5, deviceWidthCode = spd[6] >> 5;
        if (clockPeriod is < 200 or > 700 || densityCode is 0 or > 8 || packageCode > 5 || deviceWidthCode > 3 || (spd[235] & 7) > 3)
            return null;

        // Переводим задержку в такты с поправкой на округлённый период такта
        int Ddr5Clocks(int spdOffset)
        {
            int picoseconds = ReadPicoseconds(spdOffset);
            return picoseconds == 0 ? 0 : (picoseconds * 997 / clockPeriod + 1000) / 1000;
        }
        int minimumCasClocks = Ddr5Clocks(30), rasToCasDelay = Ddr5Clocks(32), rowPrecharge = Ddr5Clocks(34), rowActiveTime = Ddr5Clocks(36), rowCycleTime = Ddr5Clocks(38);

        // Биты списка означают CL20, CL22, CL24 и далее. Ищем первый CL не ниже расчётного
        long supportedCasMask = BinaryPrimitives.ReadInt64LittleEndian(spd.AsSpan(24)) & 0xFF_FFFF_FFFF;
        int casBitIndex = Math.Max(0, (minimumCasClocks - 20 + 1) / 2);
        while (casBitIndex < 40 && (supportedCasMask >> casBitIndex & 1) == 0)
            casBitIndex++;
        if (casBitIndex >= 40 || new[] { minimumCasClocks, rasToCasDelay, rowPrecharge, rowActiveTime, rowCycleTime }.Min() <= 0)
            return null;
        return new(address, 20 + 2 * casBitIndex, rasToCasDelay, rowPrecharge, rowActiveTime, rowCycleTime);
    }

    private static int PicosecondsToClocks(int picoseconds, int clockPeriod) => (picoseconds * 1000 / clockPeriod + 974) / 1000;

    public static int Crc16(byte[] data, int count)
    {
        int crc = 0;
        for (int byteIndex = 0; byteIndex < count; byteIndex++)
        {
            crc ^= data[byteIndex] << 8;
            for (int bitIndex = 0; bitIndex < 8; bitIndex++)
                crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1;
        }
        return crc & 0xFFFF;
    }

    private T RunWithBusLock<T>(Func<T> action) 
    {
        lock (lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                if (!busLock.WaitOne(500))
                    throw new TimeoutException("шина занята другой программой.");
            }
            catch (AbandonedMutexException) { }
            try
            {
                if (isAmdController && !smbusDriver.Execute("ioctl_piix4_port_sel", [0], new long[1]))
                    throw new InvalidOperationException("Не удалось выбрать порт SMBus.");
                return action();
            }
            finally { busLock.ReleaseMutex(); }
        }
    }

    public void Dispose()
    {
        lock (lifetimeLock)
        {
            if (disposed)
                return;
            disposed = true;
            smbusDriver.Dispose();
            busLock.Dispose();
        }
    }
}
