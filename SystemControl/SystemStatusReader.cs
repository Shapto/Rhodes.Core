using System.Diagnostics;
using System.Globalization;

namespace Rhodes.Core.SystemControl;

/// <summary>
/// One graphics card as nvidia-smi reports it.
/// </summary>
public sealed record GraphicsCardStatus(string Name, double? TemperatureCelsius, double? UtilizationPercent, double? MemoryUsedMegabytes, double? MemoryTotalMegabytes, double? PowerWatts);

/// <summary>
/// The battery, when there is one: charge in percent and "Charging", "Discharging", "Full" or "Not charging".
/// </summary>
public sealed record BatteryStatus(double Percent, string State);

/// <summary>
/// What the home page's SYSTEM panel shows about the computer the core runs on.
/// </summary>
public sealed record SystemStatus(
    string MachineName,
    string OperatingSystem,
    double? UptimeSeconds,
    double? ProcessorPercent,
    double? ProcessorTemperatureCelsius,
    long? MemoryUsedBytes,
    long? MemoryTotalBytes,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    BatteryStatus? Battery,
    IReadOnlyList<GraphicsCardStatus> GraphicsCards,
    string? LastPowerError,
    DateTimeOffset CheckedAt);

/// <summary>
/// Reads the laptop's vitals from /proc, /sys and nvidia-smi. Readings are kept for a couple of seconds,
/// so several open pages polling at once don't each start nvidia-smi. Anything that can't be read comes back null.
/// </summary>
public sealed class SystemStatusReader
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcessorSampleGap = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan NvidiaSmiTimeout = TimeSpan.FromSeconds(3);

    private readonly string diskPath;
    private readonly PowerControl powerControl;
    private readonly SemaphoreSlim readGate = new(1, 1);
    private SystemStatus? cachedStatus;

    public SystemStatusReader(string diskPath, PowerControl powerControl)
    {
        this.diskPath = diskPath;
        this.powerControl = powerControl;
    }

    public async Task<SystemStatus> ReadAsync(CancellationToken cancellationToken)
    {
        await readGate.WaitAsync(cancellationToken);
        try
        {
            if (cachedStatus is not null && DateTimeOffset.Now - cachedStatus.CheckedAt < CacheLifetime)
            {
                return cachedStatus with { LastPowerError = powerControl.LastError };
            }

            var processorPercentTask = ReadProcessorPercentAsync(cancellationToken);
            var graphicsCardsTask = ReadGraphicsCardsAsync(cancellationToken);
            var (memoryUsedBytes, memoryTotalBytes) = ReadMemory();
            var (diskFreeBytes, diskTotalBytes) = ReadDisk();
            cachedStatus = new SystemStatus(
                Environment.MachineName,
                System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ReadUptimeSeconds(),
                await processorPercentTask,
                ReadProcessorTemperature(),
                memoryUsedBytes,
                memoryTotalBytes,
                diskFreeBytes,
                diskTotalBytes,
                ReadBattery(),
                await graphicsCardsTask,
                powerControl.LastError,
                DateTimeOffset.Now);
            return cachedStatus;
        }
        finally
        {
            readGate.Release();
        }
    }

    private static double? ReadUptimeSeconds()
    {
        if (TryReadFirstLine("/proc/uptime") is { } uptimeLine && double.TryParse(uptimeLine.Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var uptimeSeconds))
        {
            return uptimeSeconds;
        }

        // Not Linux: the tick count is the time since boot.
        return Environment.TickCount64 / 1000.0;
    }

    /// <summary>
    /// Busy share of all cores between two readings of /proc/stat a moment apart.
    /// </summary>
    private static async Task<double?> ReadProcessorPercentAsync(CancellationToken cancellationToken)
    {
        if (ReadProcessorTicks() is not { } firstReading)
        {
            return null;
        }

        await Task.Delay(ProcessorSampleGap, cancellationToken);
        if (ReadProcessorTicks() is not { } secondReading)
        {
            return null;
        }

        var totalDifference = secondReading.TotalTicks - firstReading.TotalTicks;
        var idleDifference = secondReading.IdleTicks - firstReading.IdleTicks;
        return totalDifference <= 0 ? null : Math.Round(100.0 * (totalDifference - idleDifference) / totalDifference, 1);
    }

    private static (long TotalTicks, long IdleTicks)? ReadProcessorTicks()
    {
        // "cpu  user nice system idle iowait irq softirq steal ..." — idle and iowait count as idle.
        if (TryReadFirstLine("/proc/stat") is not { } statLine || !statLine.StartsWith("cpu ", StringComparison.Ordinal))
        {
            return null;
        }

        var tickValues = statLine[4..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(tickText => long.TryParse(tickText, out var tickValue) ? tickValue : 0)
            .ToArray();
        return tickValues.Length < 5 ? null : (tickValues.Sum(), tickValues[3] + tickValues[4]);
    }

    /// <summary>
    /// The CPU package temperature from hwmon: k10temp on AMD, coretemp on Intel.
    /// </summary>
    private static double? ReadProcessorTemperature()
    {
        const string hardwareMonitorFolder = "/sys/class/hwmon";
        if (!Directory.Exists(hardwareMonitorFolder))
        {
            return null;
        }

        foreach (var sensorFolder in Directory.GetDirectories(hardwareMonitorFolder))
        {
            var sensorName = TryReadFirstLine(Path.Combine(sensorFolder, "name"));
            if (sensorName is not ("k10temp" or "coretemp" or "zenpower"))
            {
                continue;
            }

            if (TryReadFirstLine(Path.Combine(sensorFolder, "temp1_input")) is { } temperatureText && double.TryParse(temperatureText, NumberStyles.Float, CultureInfo.InvariantCulture, out var millidegrees))
            {
                return Math.Round(millidegrees / 1000.0, 1);
            }
        }

        return null;
    }

    private static (long? UsedBytes, long? TotalBytes) ReadMemory()
    {
        if (!File.Exists("/proc/meminfo"))
        {
            var memoryInfo = GC.GetGCMemoryInfo();
            return (null, memoryInfo.TotalAvailableMemoryBytes);
        }

        long? totalKilobytes = null;
        long? availableKilobytes = null;
        foreach (var memoryLine in File.ReadLines("/proc/meminfo"))
        {
            if (memoryLine.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                totalKilobytes = ParseKilobytes(memoryLine);
            }
            else if (memoryLine.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                availableKilobytes = ParseKilobytes(memoryLine);
            }
        }

        return totalKilobytes is { } total && availableKilobytes is { } available ? ((total - available) * 1024, total * 1024) : (null, totalKilobytes * 1024);
    }

    private static long? ParseKilobytes(string memoryLine)
    {
        var lineParts = memoryLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return lineParts.Length >= 2 && long.TryParse(lineParts[1], out var kilobytes) ? kilobytes : null;
    }

    private (long? FreeBytes, long? TotalBytes) ReadDisk()
    {
        try
        {
            var driveInfo = new DriveInfo(Path.GetFullPath(diskPath));
            return (driveInfo.AvailableFreeSpace, driveInfo.TotalSize);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static BatteryStatus? ReadBattery()
    {
        const string powerSupplyFolder = "/sys/class/power_supply";
        if (!Directory.Exists(powerSupplyFolder))
        {
            return null;
        }

        foreach (var supplyFolder in Directory.GetDirectories(powerSupplyFolder))
        {
            if (TryReadFirstLine(Path.Combine(supplyFolder, "type")) != "Battery")
            {
                continue;
            }

            if (TryReadFirstLine(Path.Combine(supplyFolder, "capacity")) is { } capacityText && double.TryParse(capacityText, NumberStyles.Float, CultureInfo.InvariantCulture, out var capacityPercent))
            {
                return new BatteryStatus(capacityPercent, TryReadFirstLine(Path.Combine(supplyFolder, "status")) ?? "Unknown");
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<GraphicsCardStatus>> ReadGraphicsCardsAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total,power.draw --format=csv,noheader,nounits")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        try
        {
            using var nvidiaProcess = Process.Start(startInfo);
            if (nvidiaProcess is null)
            {
                return [];
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(NvidiaSmiTimeout);
            var outputText = await nvidiaProcess.StandardOutput.ReadToEndAsync(timeoutSource.Token);
            await nvidiaProcess.WaitForExitAsync(timeoutSource.Token);
            return outputText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ParseGraphicsCardLine)
                .ToList();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            // No NVIDIA driver, or nvidia-smi hung (it can while the card wakes up).
            return [];
        }
    }

    private static GraphicsCardStatus ParseGraphicsCardLine(string csvLine)
    {
        var columns = csvLine.Split(',', StringSplitOptions.TrimEntries);
        double? ReadColumn(int columnIndex) => columnIndex < columns.Length && double.TryParse(columns[columnIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var columnValue) ? columnValue : null;
        return new GraphicsCardStatus(columns[0], ReadColumn(1), ReadColumn(2), ReadColumn(3), ReadColumn(4), ReadColumn(5));
    }

    private static string? TryReadFirstLine(string filePath)
    {
        try
        {
            return File.Exists(filePath) ? File.ReadLines(filePath).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
