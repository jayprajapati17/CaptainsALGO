namespace AlgoWorker.Strategies.Shatkon;

/// <summary>Fibonacci daily pivots calculated from the previous trading day's High / Low / Close.</summary>
public sealed record PivotLevels(DateOnly ForDay, DateOnly FromDay, decimal High, decimal Low, decimal Close,
    decimal P, decimal R1, decimal R2, decimal R3, decimal S1, decimal S2, decimal S3)
{
    public decimal Range => High - Low;

    public static PivotLevels Build(DateOnly forDay, DateOnly fromDay, decimal h, decimal l, decimal c)
    {
        var p = (h + l + c) / 3m;
        var r = h - l;
        return new PivotLevels(forDay, fromDay, h, l, c, p,
            p + r * 0.382m, p + r * 0.618m, p + r,
            p - r * 0.382m, p - r * 0.618m, p - r);
    }

    /// <summary>All seven levels, lowest first.</summary>
    public IReadOnlyList<(string Name, decimal Value)> Ascending => new[]
    {
        ("S3", S3), ("S2", S2), ("S1", S1), ("P", P), ("R1", R1), ("R2", R2), ("R3", R3)
    };

    public decimal Get(string name) => Ascending.First(l => l.Name == name).Value;

    public override string ToString() =>
        $"prev day {FromDay:dd-MMM} H {High:N2} L {Low:N2} C {Close:N2} (range {Range:N2}) -> S3 {S3:N2} | S2 {S2:N2} | S1 {S1:N2} | P {P:N2} | R1 {R1:N2} | R2 {R2:N2} | R3 {R3:N2}";
}

/// <summary>An entry signal from a CLOSED 5-min index candle (the entry itself happens on the next candle, i.e. now).</summary>
public sealed record ShatkonSignal(bool Bullish, string Setup, string LevelName, decimal LevelValue, DateTimeOffset CandleOpenTime,
    decimal Spot, double Ema, decimal TargetSpot, string Summary);

public readonly record struct ShatkonCandleResult(ShatkonSignal? Entry);
