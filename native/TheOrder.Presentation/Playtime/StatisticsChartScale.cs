namespace TheOrder.Presentation;

public sealed record StatisticsChartScale(double Minimum, double Maximum, double Step, double Divisor, string Unit)
{
    // Bar height, the highlighted point and the scale all use absolute peak
    // duration. Ties select the first bucket. Zero-only data has no peak.
    public int? PeakIndex { get; private init; }

    public static StatisticsChartScale For(IEnumerable<long> values)
    {
        double low = 0, high = 0, largest = 0;
        int index = 0, peak = 0;
        foreach (double seconds in values)
        {
            low = Math.Min(low, seconds);
            high = Math.Max(high, seconds);
            if (Math.Abs(seconds) > largest)
            {
                largest = Math.Abs(seconds);
                peak = index;
            }
            index++;
        }

        if (largest == 0) return new(0, 3600, 1200, 3600, "时");
        double divisor = largest < 60 ? 1 : largest < 3600 ? 60 : 3600;
        string unit = divisor == 1 ? "秒" : divisor == 60 ? "分" : "时";
        double rough = Math.Max(1, (high - low) / divisor / 3);
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double step = new[] { 1d, 2, 3, 5, 10 }.First(x => x * magnitude >= rough) * magnitude * divisor;
        return new(Math.Floor(low / step) * step, Math.Ceiling(high / step) * step, step, divisor, unit)
        {
            PeakIndex = peak
        };
    }

    public double[] Ticks()
    {
        if (PeakIndex is null) return [0];
        int intervals = (int)Math.Round((Maximum - Minimum) / Step);
        return Enumerable.Range(0, intervals + 1).Select(i => Minimum + i * Step).ToArray();
    }

    public string TickText(double value)
    {
        double units = value / Divisor;
        return (Math.Abs(units) >= 100_000 ? $"{units:0.#E+0}" : $"{units:0}") + Unit;
    }
}
