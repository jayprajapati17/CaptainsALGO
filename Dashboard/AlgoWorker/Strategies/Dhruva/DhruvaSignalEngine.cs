using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AlgoWorker.Configuration;
using AlgoWorker.Models;
using AlgoWorker.Strategies.Shared.EmaTrail;
using AlgoWorker.Services.Indicators;

namespace AlgoWorker.Strategies.Dhruva;

/// <summary>
/// EMA 21/50 crossover entry logic (strategy DHRUVA). The crossover candle is the signal candle; the next candle either closes
/// beyond its High / Low (confirmed) or starts the fallback entry (see <see cref="EntrySetupMachine"/>).
/// </summary>
public sealed class DhruvaSignalEngine
{
    private readonly DhruvaOptions _options;
    private readonly ILogger _logger;

    // EmaTrail rules: the crossover candle + the immediate next candle decides.
    private readonly EntrySetupMachine _machine = new();
    private readonly object _emaTrailLock = new();   // candle processing (thread pool) and index ticks (feed thread) both drive the setup
    private IndicatorSnapshot? _signalSnapshot;
    private IndicatorSnapshot? _lastSnapshot;        // the most recent closed candle: spot / ADX context for a tick-triggered entry

    /// <summary>
    /// >>> NEW: set to true while DhruvaSeeder replays past candles.
    /// While true, crossover TRACKING still happens normally (so state carries
    /// over correctly into live trading), but SignalConfirmed is NOT raised --
    /// otherwise every crossover that already happened in history fires a
    /// live alert and opens a virtual position the instant the bot starts.
    /// </summary>
    public bool IsSeeding { get; set; }

    public event Action<DhruvaSignal>? SignalConfirmed;

    /// <summary>EmaTrail rules: an EMA 21/50 crossover has just happened (before its confirmation candle).</summary>
    public event Action<CrossoverInfo>? CrossoverDetected;

    /// <summary>EmaTrail rules: the candle after a crossover did not close beyond the signal candle's High / Low -- the signal is skipped.</summary>
    public event Action<CrossoverRejectedInfo>? CrossoverNotConfirmed;

    /// <summary>EmaTrail rules: the candle after a crossover did not confirm it -- the entry now waits for the previous completed candle's High / Low to break.</summary>
    public event Action<PullbackInfo>? PullbackStarted;

    /// <summary>EmaTrail rules: the setup was abandoned (crossover invalidated, replaced, or the session ended).</summary>
    public event Action<PullbackCancelledInfo>? PullbackCancelled;

    public DhruvaSignalEngine(IOptions<DhruvaOptions> options, ILogger<DhruvaSignalEngine> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Call once per closed candle, AFTER the DhruvaIndicatorEngine has processed it.</summary>
    public void OnIndicatorSnapshot(DhruvaIndicatorEngine engine, IndicatorSnapshot current)
    {
        var previous = engine.NCandlesAgo(1);
        if (previous is null)
            return; // not enough history yet

        OnSnapshotEmaTrail(engine, previous, current);
    }

    /// <summary>
    /// EmaTrail entry rule (see <see cref="EntrySetupMachine"/>): the crossover candle is the SIGNAL candle; the candle after it
    /// either closes beyond the signal candle's High / Low (confirmed, enter) or starts the FALLBACK -- enter as soon as price breaks the
    /// previous completed candle's High / Low (see <see cref="OnSpotTick"/>). No waiting for an EMA pullback and no fixed number of bars.
    /// </summary>
    private void OnSnapshotEmaTrail(DhruvaIndicatorEngine engine, IndicatorSnapshot previous, IndicatorSnapshot current)
    {
        lock (_emaTrailLock)
        {
            _lastSnapshot = current;

            bool? crossedUp = null;
            if (!previous.Ema21AboveEma50 && current.Ema21AboveEma50) crossedUp = true;
            else if (previous.Ema21AboveEma50 && !current.Ema21AboveEma50) crossedUp = false;

            var candle = new SetupCandle(current.CandleTime, current.Open, current.High, current.Low, current.Close);
            var rules = new SetupRules(_options.PullbackEnabled, _options.RequireBullishConfirmation, "EMA 21", "EMA 50");
            var signalSnapshot = _signalSnapshot;   // the snapshot of the crossover candle that is being decided on now

            foreach (var e in _machine.OnCandleClosed(candle, (decimal)current.Ema21, (decimal)current.Ema50, crossedUp, rules, breakOnCandleData: IsSeeding))
            {
                var bullish = e.Signal.Bullish;
                var dir = bullish ? SignalDirection.GoldenCross : SignalDirection.DeathCross;
                switch (e.Kind)
                {
                    case SetupEventKind.CrossoverRecorded:
                        _signalSnapshot = current;
                        _logger.LogInformation("New {Direction} crossover at {Time}: signal candle H {High} L {Low} C {Close}.", dir, current.CandleTime, current.High, current.Low, current.Close);
                        if (!IsSeeding) CrossoverDetected?.Invoke(new CrossoverInfo(bullish, current.CandleTime, current.High, current.Low, current.Close, current.Adx));
                        break;

                    case SetupEventKind.NotConfirmed:
                    {
                        var level = bullish ? e.Signal.High : e.Signal.Low;
                        _logger.LogInformation("{Direction} crossover of {Time} NOT confirmed: the next candle closed at {Close} (signal candle {Side} {Level}) -- skipped.", dir, e.Signal.Time, current.Close, bullish ? "high" : "low", level);
                        if (!IsSeeding) CrossoverNotConfirmed?.Invoke(new CrossoverRejectedInfo(bullish, level, current.Close));
                        break;
                    }

                    case SetupEventKind.Confirmed:
                        ConfirmEmaTrail(e.Signal, signalSnapshot ?? current, current, e.Signal.High, e.Signal.Low, "Confirmed", spot: null);
                        break;

                    case SetupEventKind.PullbackStarted:
                        _logger.LogInformation("{Direction} crossover of {Time}: waiting for the previous candle's {Side} to break ({Reason}).", dir, e.Signal.Time, bullish ? "high" : "low", e.Detail);
                        if (!IsSeeding && e.Pullback is { } started) PullbackStarted?.Invoke(new PullbackInfo(bullish, started.High, started.Low, e.Detail ?? ""));
                        break;

                    case SetupEventKind.PullbackEntry:
                        // only reached from a history replay (breakOnCandleData): the break is already in the past, so nothing is traded
                        ConfirmEmaTrail(e.Signal, signalSnapshot ?? current, current, e.Pullback!.High, e.Pullback.Low, "Pullback", spot: null);
                        break;

                    case SetupEventKind.PullbackCancelled:
                        _logger.LogInformation("Setup of {Time} cancelled: {Reason}.", e.Signal.Time, e.Detail);
                        if (!IsSeeding) PullbackCancelled?.Invoke(new PullbackCancelledInfo(bullish, e.Detail ?? ""));
                        break;
                }
            }
        }
    }

    /// <summary>
    /// EmaTrail fallback entry: feed every live index tick. While the setup is waiting, the first tick beyond the previous completed
    /// candle's High (bearish: Low) opens the trade right away, with the initial stop-loss at that candle's Low (High).
    /// </summary>
    public void OnSpotTick(decimal price)
    {
        if (IsSeeding || !_machine.InPullbackMode) return;

        lock (_emaTrailLock)
        {
            if (_machine.OnTick(price) is not { Kind: SetupEventKind.PullbackEntry } e || e.Pullback is null || _lastSnapshot is not { } last) return;

            ConfirmEmaTrail(e.Signal, _signalSnapshot ?? last, last, e.Pullback.High, e.Pullback.Low, "Pullback", spot: price);
        }
    }

    private void ConfirmEmaTrail(SignalCandle signalCandle, IndicatorSnapshot atSignal, IndicatorSnapshot current, decimal stopHigh, decimal stopLow, string entryKind, decimal? spot)
    {
        var direction = signalCandle.Bullish ? SignalDirection.GoldenCross : SignalDirection.DeathCross;
        var adxRising = current.Adx > atSignal.Adx;
        var confidence = direction switch
        {
            SignalDirection.GoldenCross when adxRising => ConfidenceLevel.High,
            SignalDirection.GoldenCross => ConfidenceLevel.Medium,
            _ => ConfidenceLevel.Low
        };

        // When the entry happens: a tick entry is "now"; a candle entry is the moment the confirming candle closed.
        var entryClock = spot is null ? current.CandleTime.AddMinutes(_options.CandleMinutes) : AlgoData.Models.MarketTime.ToIst(DateTimeOffset.UtcNow);

        if (confidence == ConfidenceLevel.Low && !_options.AlertBothSides)
        {
            _logger.LogInformation("Death Cross confirmed at {Time} but AlertBothSides=false -- suppressing alert.", current.CandleTime);
            return;
        }
        if (!IsSeeding && !_options.Enabled)
        {
            _logger.LogInformation("{Direction} confirmed at {Time} but Enabled=false -- no trade.", direction, current.CandleTime);
            return;
        }
        if (IsSeeding)
        {
            _logger.LogDebug("(seeding) {Direction} confirmed at {Time} -- not alerting, historical replay only.", direction, current.CandleTime);
            return;
        }
        if (TimeOfDay.TryParse(_options.LastEntryTime, out var lastEntry) && TimeOfDay.Of(entryClock) >= lastEntry)
        {
            _logger.LogInformation("{Direction} entry condition met at {Time} but it is at/after the last entry time {Cutoff} -- no trade.", direction, TimeOfDay.Of(entryClock), _options.LastEntryTime);
            return;
        }

        var spotNow = spot ?? current.Close;
        var signal = new DhruvaSignal(
            Direction: direction,
            Confidence: confidence,
            ConfirmedAtCandleTime: spot is null ? current.CandleTime : entryClock,
            NiftySpotAtConfirmation: spotNow,
            AdxAtConfirmation: current.Adx,
            AdxNCandlesAgo: atSignal.Adx,
            SignalCandleHigh: stopHigh,      // the stop-loss reference candle: the signal candle, or the previous completed candle for the fallback entry
            SignalCandleLow: stopLow,
            SignalCandleClose: signalCandle.Close,
            EntryKind: entryKind);

        _logger.LogInformation("CONFIRMED {Direction} ({Confidence} confidence) at {Time}, spot {Spot}; initial SL = {Kind} candle {Side} {Level}.",
            direction, confidence, current.CandleTime, spotNow, entryKind == "Pullback" ? "previous" : "signal", direction == SignalDirection.GoldenCross ? "low" : "high",
            direction == SignalDirection.GoldenCross ? stopLow : stopHigh);

        SignalConfirmed?.Invoke(signal);
    }
}
