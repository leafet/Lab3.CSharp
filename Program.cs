using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Globalization;

internal static class Program
{
    private const int MiB = 1024 * 1024;

    // Права и флаги Linux mmap для x86-64.
    private const int PROT_READ = 0x01;
    private const int PROT_WRITE = 0x02;
    private const int MAP_PRIVATE = 0x02;
    private const int MAP_ANONYMOUS = 0x20;

    // P/Invoke: вызовы функций Linux из стандартной библиотеки libc.
    [DllImport("libc", SetLastError = true)]
    private static extern nint mmap(
        nint address, nuint length, int protection,
        int flags, int fileDescriptor, nint offset);

    [DllImport("libc", SetLastError = true)]
    private static extern int munmap(nint address, nuint length);

    private static long? previousFaults;

    private static void Main(string[] args)
    {
        // Единый формат десятичной точки (независимо от языка Ubuntu).
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8)
            throw new PlatformNotSupportedException("Requires 64-bit Linux / WSL2.");

        if (args.Length != 1)
        {
            Console.WriteLine("Usage: dotnet run -c Release -- 1|2");
            Environment.ExitCode = 1;
            return;
        }

        switch (args[0])
        {
            case "1":
                Experiment1();
                break;
            case "2":
                Experiment2();
                break;
            default:
                Console.WriteLine("Choose experiment 1 or 2.");
                Environment.ExitCode = 1;
                break;
        }
    }

    // Значение VmSize или VmRSS из /proc/self/status (в КиБ).
    private static long ReadMemoryValue(string[] lines, string field)
    {
        string line = lines.First(line => line.StartsWith(field + ":"));
        return long.Parse(line[(line.IndexOf(':') + 1)..].Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0]);
    }

    // minflt — 10-е поле /proc/self/stat.
    private static long ReadMinorFaults()
    {
        string stat = File.ReadAllText("/proc/self/stat");

        // Имя процесса находится в скобках и может включать пробелы.
        // После последней ')' начинается третье поле (state).
        string[] fields = stat[(stat.LastIndexOf(')') + 1)..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return long.Parse(fields[7]);
    }

    // Состояние всего процесса, включая среду .NET.
    private static void PrintMemory(string stage, double elapsedMs = 0)
    {
        string[] status = File.ReadAllLines("/proc/self/status");
        double virtualMiB = ReadMemoryValue(status, "VmSize") / 1024.0;
        double residentMiB = ReadMemoryValue(status, "VmRSS") / 1024.0;

        long faults = ReadMinorFaults();
        long newFaults = previousFaults.HasValue
            ? faults - previousFaults.Value
            : 0;

        previousFaults = faults;

        Console.WriteLine(
            $"{stage,-14} {virtualMiB,8:F2} {residentMiB,8:F2} " +
            $"{newFaults,8} {elapsedMs,9:F3}");
    }

    // ОПЫТ 1: резервирование виртуальных и выделение физических страниц.
    private static unsafe void Experiment1()
    {
        const int blockSize = 256 * MiB;
        int pageSize = Environment.SystemPageSize;

        Console.WriteLine($"page={pageSize}, pages={blockSize / pageSize}");
        Console.WriteLine("stage          VmSize   RSS      deltaPF    ms");

        // 1. Исходное состояние.
        PrintMemory("start");

        // 2. Анонимное приватное отображение без предварительного заполнения.
        // mmap возвращает адрес нативной памяти, вне управляемой кучи .NET.
        nint address = mmap(
            0, (nuint)blockSize, PROT_READ | PROT_WRITE,
            MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);

        if (address == (nint)(-1))
            throw new InvalidOperationException(
                $"mmap failed: errno={Marshal.GetLastPInvokeError()}");

        byte* memory = (byte*)address;

        try
        {
            PrintMemory("allocated");

            // 3. Читаем первый байт каждой страницы.
            // Volatile гарантирует, что выполняются реальные обращения.
            long checksum = 0;
            var timer = Stopwatch.StartNew();

            for (int offset = 0; offset < blockSize; offset += pageSize)
                checksum += Volatile.Read(ref memory[offset]);

            timer.Stop();
            PrintMemory("read", timer.Elapsed.TotalMilliseconds);
            Console.WriteLine($"read sum={checksum}");

            // 4. Первая запись — выделяются приватные физические страницы.
            timer.Restart();

            for (int offset = 0; offset < blockSize; offset += pageSize)
                Volatile.Write(ref memory[offset], (byte)1);

            timer.Stop();
            PrintMemory("write1", timer.Elapsed.TotalMilliseconds);

            // 5. Повторная запись в уже предоставленные страницы.
            timer.Restart();

            for (int offset = 0; offset < blockSize; offset += pageSize)
                Volatile.Write(ref memory[offset], (byte)2);

            timer.Stop();
            PrintMemory("write2", timer.Elapsed.TotalMilliseconds);

            // Проверяем, что записанные значения действительно изменились.
            int[] positions = [0, pageSize, 2 * pageSize, blockSize - pageSize];
            foreach (int offset in positions)
            {
                if (memory[offset] != 2)
                    throw new InvalidOperationException("Memory check failed.");
            }
        }
        finally
        {
            // 6. Снимаем отображение даже при возникновении ошибки.
            if (munmap(address, (nuint)blockSize) != 0)
                throw new InvalidOperationException(
                    $"munmap failed: errno={Marshal.GetLastPInvokeError()}");
        }

        PrintMemory("free");
    }

    // ОПЫТ 2: сравнение обхода матрицы по строкам и по столбцам.
    private static void Experiment2()
    {
        const int size = 8192;
        const int repetitions = 3;

        // Одномерный массив: 8192² чисел int, всего 256 МиБ.
        int[] matrix = new int[size * size];

        // Заполняем массив до начала замеров.
        for (int i = 0; i < matrix.Length; i++)
            matrix[i] = i % 97;

        double totalRowTime = 0;
        double totalColumnTime = 0;

        for (int run = 1; run <= repetitions; run++)
        {
            // long нужен, чтобы сумма не переполнила int.
            long rowSum = 0;
            long columnSum = 0;

            // По строкам: шаг 4 байта.
            var timer = Stopwatch.StartNew();

            for (int row = 0; row < size; row++)
            {
                for (int column = 0; column < size; column++)
                    rowSum += matrix[row * size + column];
            }

            timer.Stop();
            double rowTime = timer.Elapsed.TotalMilliseconds;

            // По столбцам: шаг 8192 * 4 = 32768 байт.
            timer.Restart();

            for (int column = 0; column < size; column++)
            {
                for (int row = 0; row < size; row++)
                    columnSum += matrix[row * size + column];
            }

            timer.Stop();
            double columnTime = timer.Elapsed.TotalMilliseconds;

            if (rowSum != columnSum)
                throw new InvalidOperationException("Matrix sums differ.");

            Console.WriteLine(
                $"run{run} row={rowTime:F3} col={columnTime:F3} sum={rowSum}");

            totalRowTime += rowTime;
            totalColumnTime += columnTime;
        }

        double averageRowTime = totalRowTime / repetitions;
        double averageColumnTime = totalColumnTime / repetitions;

        Console.WriteLine(
            $"mean row={averageRowTime:F3} col={averageColumnTime:F3} " +
            $"ratio={averageColumnTime / averageRowTime:F2}");
    }
}
