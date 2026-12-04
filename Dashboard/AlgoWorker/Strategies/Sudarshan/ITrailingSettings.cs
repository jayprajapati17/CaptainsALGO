namespace AlgoWorker.Strategies.Sudarshan;

/// <summary>The seven numbers of the premium step-trailing stop-loss rule (see TrailingStop.cs). SUDARSHAN exposes them.</summary>
public interface ITrailingSettings
{
    double TrailingInitialRiskPoints { get; }
    double TrailingStepPoints { get; }
    double TrailingStepSlPoints { get; }
    double TrailingTargetPoints { get; }
    double TrailingTargetLockPoints { get; }
    /// <summary>After the target: points gained per further step. 0 = same as <see cref="TrailingStepPoints"/>.</summary>
    double TrailingPostStepPoints { get; }
    /// <summary>After the target: stop-loss move per further step. 0 = same as <see cref="TrailingStepSlPoints"/>.</summary>
    double TrailingPostStepSlPoints { get; }
}
