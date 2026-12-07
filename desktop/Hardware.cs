using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace BasaltDesk;

internal sealed record GpuReading(string Name, double Total, double Used, double? Util, double? Temp, double? Power);
internal sealed record HardwareReading(double? RamTotal, double? RamAvailable, double? Cpu, GpuReading? Gpu);

internal sealed class Hardware
{
    private ulong previousIdle, previousTotal;

    internal async Task<HardwareReading> SampleAsync(CancellationToken cancel)
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        bool ramValid = GlobalMemoryStatusEx(ref memory);
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var total = kernel + user;
            if (previousTotal != 0 && total > previousTotal)
                cpu = Math.Clamp(100d * (1 - (double)(idle - previousIdle) / (total - previousTotal)), 0, 100);
            previousIdle = idle;
            previousTotal = total;
        }
        const double gib = 1073741824d;
        return new(ramValid ? memory.Total / gib : null, ramValid ? memory.Available / gib : null, cpu,
            await ReadGpuAsync(cancel));
    }

    private static double? Parse(string value) => double.TryParse(value.Trim(), NumberStyles.Float,
        CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) ? n : null;

    private static async Task<GpuReading?> ReadGpuAsync(CancellationToken cancel)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            "--id=0 --query-gpu=name,memory.total,memory.used,utilization.gpu,temperature.gpu,power.draw --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (!File.Exists(psi.FileName)) psi.FileName = "nvidia-smi.exe";
        using var p = new Process { StartInfo = psi };
        try
        {
            if (!p.Start()) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(2800);
            try
            {
                var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = p.StandardError.ReadToEndAsync(timeout.Token);
                await Task.WhenAll(output, errors, p.WaitForExitAsync(timeout.Token));
                var parts = (await output).Trim().Split(',');
                if (p.ExitCode != 0 || parts.Length != 6 || Parse(parts[1]) is not double total
                    || Parse(parts[2]) is not double used || total <= 0) return null;
                return new(parts[0].Trim(), total / 1024, used / 1024, Parse(parts[3]), Parse(parts[4]), Parse(parts[5]));
            }
            finally { if (!p.HasExited) { try { p.Kill(); } catch (InvalidOperationException) { } } }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OperationCanceledException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    { public uint Length, Load; public ulong Total, Available, PageTotal, PageAvailable, VirtualTotal, VirtualAvailable, Extended; }
    [DllImport("kernel32", SetLastError=true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32", SetLastError=true)] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
