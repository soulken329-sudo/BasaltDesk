using System.Diagnostics;
using System.Globalization;

namespace BasaltDesk;

internal sealed class DownloadLimit
{
    private long bytesPerSecond = 20_000_000;
    internal long BytesPerSecond => Interlocked.Read(ref bytesPerSecond);
    internal string Display => (BytesPerSecond / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
    internal void Set(long value) => Interlocked.Exchange(ref bytesPerSecond, value);

    internal static long Parse(string text)
    {
        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mb)
            || mb < 0 || mb > long.MaxValue / 1_000_000m || decimal.Truncate(mb * 1_000_000m) != mb * 1_000_000m)
            throw new ArgumentException("请输入非负的 MB/s 数值，最多保留六位小数。0 表示不限速。");
        return (long)(mb * 1_000_000m);
    }
}

// One pacer per transfer. Keep at most 100 ms of credit, and only charge bytes actually read.
internal sealed class DownloadPacer(DownloadLimit limit)
{
    private long previousRate = -1, sample = Stopwatch.GetTimestamp();
    private double credit;

    internal async ValueTask<int> AllowAsync(int bufferSize, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long rate = limit.BytesPerSecond, now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(sample, now).TotalSeconds;
            sample = now;
            if (rate != previousRate) { previousRate = rate; credit = 0; elapsed = 0; }
            if (rate == 0) return bufferSize;
            credit = Math.Min(Math.Max(1d, rate * 0.1), credit + elapsed * rate);
            int chunk = (int)Math.Clamp(rate / 20, 1L, bufferSize);
            if (credit >= chunk) return (int)Math.Min(bufferSize, credit);
            int delay = (int)Math.Clamp(Math.Ceiling((chunk - credit) * 1000 / rate), 1, 100);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    internal void Charge(int bytes) => credit = Math.Max(0, credit - bytes);
}
