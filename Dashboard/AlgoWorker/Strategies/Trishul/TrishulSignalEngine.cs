using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Strategies.Trishul;

/// <summary>
/// Entry / exit signals of TRISHUL, from CLOSED 5-min index candles (never an unfinished one).
///   Bullish entry : close &gt; EMA 9, RSI(14) &gt; 50 and the MACD line crosses ABOVE its signal line on the same candle.
///   Bearish entry : close &lt; EMA 9, RSI(14) &lt; 50 and the MACD line crosses BELOW its signal line on the same candle.
///   If the three do not line up on that candle the signal is skipped (no late entry).
/// Every MACD crossover is also reported (CrossUp / CrossDown), because the opposite crossover is the exit of an open trade.
/// Indicators run continuously across days (history is replayed at startup); nothing is reported while seeding.
/// </summary>
public sealed class TrishulSignalEngine
{
    private readonly TrishulOptions _o;
    private readonly ILogger<TrishulSignalEngine> _logger;
    private readonly Ema _ema, _fast, _slow, _sig;
    private readonly Rsi _rsi;
    private double? _prevMacd, _prevSignal;
    private DateTimeOffset _lastCandle;

    public bool IsSeeding { get; set; }

    public TrishulSignalEngine(IOptions<TrishulOptions> options, ILogger<TrishulSignalEngine> logger)
    {
        _o = options.Value;
        _logger = logger;
        _ema = new Ema(_o.EmaPeriod);
        _fast = new Ema(_o.MacdFastPeriod);
        _slow = new Ema(_o.MacdSlowPeriod);
        _sig = new Ema(_o.MacdSignalPeriod);
        _rsi = new Rsi(_o.RsiPeriod);
    }

    public TrishulCandleResult OnCandleClosed(Candle candle)
    {
        if (candle.OpenTime <= _lastCandle) return default;   // each candle is processed once
        _lastCandle = candle.OpenTime;

        var close = (double)candle.Close;
        var ema = _ema.Update(close);
        var macd = _fast.Update(close) - _slow.Update(close);
        var signalReady = _slow.Ready;                          // the MACD line is only meaningful once the slow EMA exists
        var signal = signalReady ? _sig.Update(macd) : double.NaN;
        var rsi = _rsi.Update(close);

        var ready = signalReady && _sig.Ready && _ema.Ready && _rsi.Ready;
        var crossUp = false; var crossDown = false;
        if (ready && _prevMacd is { } pm && _prevSignal is { } ps)
        {
            crossUp = pm <= ps && macd > signal;
            crossDown = pm >= ps && macd < signal;
        }
        if (ready) { _prevMacd = macd; _prevSignal = signal; }

        if (IsSeeding || !ready) return default;

        TrishulSignal? entry = null;
        var rsiLevel = _o.RsiLevel;
        if (crossUp && close > ema && rsi > rsiLevel)
            entry = new TrishulSignal(true, candle.OpenTime, candle.Close, ema, rsi, macd, signal);
        else if (crossDown && close < ema && rsi < rsiLevel)
            entry = new TrishulSignal(false, candle.OpenTime, candle.Close, ema, rsi, macd, signal);

        if (crossUp || crossDown)
            _logger.LogInformation("MACD {Dir} crossover at {Time}: close {Close:N2}, EMA{EmaP} {Ema:N2}, RSI {Rsi:N1}, MACD {Macd:N3} / signal {Sig:N3} -> {Result}",
                crossUp ? "bullish" : "bearish", candle.OpenTime, candle.Close, _o.EmaPeriod, ema, rsi, macd, signal,
                entry is null ? "entry filters not met, skipped" : "ENTRY signal");
        return new TrishulCandleResult(crossUp, crossDown, entry);
    }

    /// <summary>EMA seeded with the SMA of its first N values (the usual charting-platform behaviour).</summary>
    private sealed class Ema
    {
        private readonly int _n; private readonly double _k; private double _sum; private int _count; private double _value;
        public Ema(int n) { _n = Math.Max(1, n); _k = 2.0 / (_n + 1); }
        public bool Ready => _count >= _n;
        public double Update(double x)
        {
            _count++;
            if (_count < _n) { _sum += x; return x; }
            if (_count == _n) { _sum += x; _value = _sum / _n; return _value; }
            _value = x * _k + _value * (1 - _k);
            return _value;
        }
    }

    /// <summary>Wilder RSI: the first N changes are averaged, then smoothed (RMA).</summary>
    private sealed class Rsi
    {
        private readonly int _n; private double? _prev; private double _gain, _loss; private int _count;
        public Rsi(int n) { _n = Math.Max(1, n); }
        public bool Ready => _count >= _n;
        public double Update(double x)
        {
            if (_prev is not { } p) { _prev = x; return 50; }
            var d = x - p; _prev = x;
            var g = Math.Max(d, 0); var l = Math.Max(-d, 0);
            _count++;
            if (_count <= _n) { _gain += g; _loss += l; if (_count < _n) return 50; _gain /= _n; _loss /= _n; }
            else { _gain = (_gain * (_n - 1) + g) / _n; _loss = (_loss * (_n - 1) + l) / _n; }
            return _loss == 0 ? 100 : 100 - 100 / (1 + _gain / _loss);
        }
    }
}