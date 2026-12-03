using AlgoWorker.Configuration;
using AlgoWorker.Models;
using Microsoft.Extensions.Options;

namespace AlgoWorker.Services;

/// <summary>
/// Opening Range Breakout (ORB) entry rules, per the ORB specification. Fed with CLOSED 5-min Nifty candles.
///
///   Opening range : the day's first 5-min candle (High / Low), fixed for the whole session.
///   Breakout      : a candle closes above ORB High (CE) / below ORB Low (PE). Its close is stored.
///   Direct entry  : the NEXT candle closes beyond the breakout candle's close -> entry.
///   Pending       : the next candle breaks the breakout candle's High (Low) but fails the close test -> stay pending;
///                   every following candle re-checks the close test until a candle closes back inside the range.
///   Pullback      : otherwise (close test failed, breakout High / Low not broken) -> pullback mode. The reference is the
///                   immediately previous completed candle (rolling, moves forward every candle). A candle that CLOSES
///                   beyond that reference candle's High (Low) -> entry. A touch / intrabar break is not enough.
///   Invalidation  : a candle closes inside the opening range -> the setup is cancelled; a fresh breakout is needed.
///   Cutoff        : no new entry at / after BreakoutLastEntryTime (default 15:15).
///
/// After a signal the machine is idle again; the position tracker ignores a signal while a trade is open or the daily cap
/// is reached. A new candle close outside the range is a fresh breakout even when the index is already outside it.
/// Day change is detected automatically: the first candle of a new date is that day's opening range.
/// </summary>
public sealed class BreakoutSignalEngine
{
    private enum Phase { Idle, AwaitConfirm, Pullback }

    private readonly ILogger<BreakoutSignalEngine> _logger;
    private readonly StrategyOptions _options;

    private decimal? _orbHigh;
    private decimal? _orbLow;
    private DateOnly _currentDay;

    private Phase _phase = Phase.Idle;
    private bool _up;                    // direction of the running setup
    private decimal _breakClose;
    private decimal _breakHigh;
    private decimal _breakLow;
    private bool _pending;               // the edge case: breakout High / Low broken but the close test failed
    private Candle? _reference;          // pullback: the previous completed candle

    /// <summary>True while today's already-elapsed candles are replayed at startup: the setup state is kept, no signal is raised.</summary>
    public bool IsSeeding { get; set; }

    public event Action<BreakoutSignal>? BreakoutConfirmed;

    public BreakoutSignalEngine(IOptions<StrategyOptions> options, ILogger<BreakoutSignalEngine> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Feed every CLOSED 5-min candle here, in chronological order.</summary>
    public void OnCandleClosed(Candle candle)
    {
        var candleDay = AlgoData.Models.MarketTime.DateOf(candle.OpenTime);

        if (_currentDay != candleDay)
        {
            // First candle of a new trading day: THIS candle is the opening range.
            _currentDay = candleDay;
            _orbHigh = candle.High;
            _orbLow = candle.Low;
            ResetSetup();
            _logger.LogInformation("Opening range captured for {Day} from the first 5-min candle ({Time}): High={High}, Low={Low}",
                candleDay, candle.OpenTime, candle.High, candle.Low);
            return;
        }

        if (_orbHigh is not { } high || _orbLow is not { } low) return;

        var inside = candle.Close <= high && candle.Close >= low;
        var closeUp = candle.Close > high;
        var closeDown = candle.Close < low;

        // 1) a setup that is already running
        if (_phase == Phase.AwaitConfirm)
        {
            if (inside)
            {
                _logger.LogInformation("ORB {Dir} setup cancelled: a candle closed inside the opening range.", Label(_up));
                ResetSetup();
            }
            else if (_up ? closeDown : closeUp)
            {
                _logger.LogInformation("ORB {Dir} setup cancelled: price closed beyond the opposite side of the range.", Label(_up));
                ResetSetup();
            }
            else if (_up ? candle.Close > _breakClose : candle.Close < _breakClose)
            {
                Raise(candle, "Direct", _up ? high : low);
                ResetSetup();
                return;
            }
            else if (_pending || (_up ? candle.High > _breakHigh : candle.Low < _breakLow))
            {
                if (!_pending) _logger.LogInformation("ORB {Dir}: the breakout candle's {Side} was broken but the close test failed -- setup stays pending.", Label(_up), _up ? "high" : "low");
                _pending = true;   // conservative: no pullback mode from here, re-check the close test on every candle
                return;
            }
            else
            {
                _phase = Phase.Pullback;
                _reference = candle;
                _logger.LogInformation("ORB {Dir}: direct confirmation failed -- pullback mode, waiting for a close beyond the previous candle's {Side} {Level}.",
                    Label(_up), _up ? "high" : "low", _up ? candle.High : candle.Low);
                return;
            }
        }
        else if (_phase == Phase.Pullback && _reference is { } r)
        {
            if (inside)
            {
                _logger.LogInformation("ORB {Dir} pullback setup cancelled: a candle closed inside the opening range.", Label(_up));
                ResetSetup();
            }
            else if (_up ? closeDown : closeUp)
            {
                _logger.LogInformation("ORB {Dir} pullback setup cancelled: price closed beyond the opposite side of the range.", Label(_up));
                ResetSetup();
            }
            else if (_up ? candle.Close > r.High : candle.Close < r.Low)
            {
                Raise(candle, "Pullback", _up ? high : low);
                ResetSetup();
                return;
            }
            else
            {
                _reference = candle;   // rolling: always the immediately previous completed candle
                return;
            }
        }

        // 2) idle: a close outside the range is a (fresh) breakout candle
        if (_phase == Phase.Idle && (closeUp || closeDown))
        {
            _phase = Phase.AwaitConfirm;
            _up = closeUp;
            _breakClose = candle.Close;
            _breakHigh = candle.High;
            _breakLow = candle.Low;
            _pending = false;
            _logger.LogInformation("ORB breakout candle {Dir} at {Time}: close {Close} vs ORB {Level}. The next candle must close {Rel} {Close}.",
                Label(_up), candle.OpenTime, candle.Close, _up ? high : low, _up ? "above" : "below", candle.Close);
        }
    }

    private void Raise(Candle candle, string entryType, decimal level)
    {
        if (IsSeeding)
        {
            _logger.LogDebug("(seeding) ORB {Dir} {Type} entry at {Time} -- not traded, historical replay only.", Label(_up), entryType, candle.OpenTime);
            return;
        }

        var closeTime = candle.OpenTime.AddMinutes(5);
        if (TimeOfDay.TryParse(_options.BreakoutLastEntryTime, out var cutoff) && TimeOfDay.Of(closeTime) >= cutoff)
        {
            _logger.LogInformation("ORB {Dir} {Type} entry condition met at {Time} but it is at/after the last entry time {Cutoff} -- no trade.",
                Label(_up), entryType, TimeOfDay.Of(closeTime), _options.BreakoutLastEntryTime);
            return;
        }

        var signal = new BreakoutSignal(_up ? BreakoutDirection.Up : BreakoutDirection.Down, candle.OpenTime, candle.Close, level, entryType);
        _logger.LogInformation("ORB {Dir} {Type} entry confirmed at {Time}: close {Close}, ORB level {Level}.", Label(_up), entryType, candle.OpenTime, candle.Close, level);
        BreakoutConfirmed?.Invoke(signal);
    }

    private void ResetSetup()
    {
        _phase = Phase.Idle;
        _pending = false;
        _reference = null;
    }

    private static string Label(bool up) => up ? "UP" : "DOWN";
}