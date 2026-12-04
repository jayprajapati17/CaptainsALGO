namespace AlgoWorker.Strategies.Shared;

/// <summary>Which index a strategy trades: display name for alerts, the Underlying tag stored in the DB, and the Upstox underlying key.</summary>
public sealed record IndexTarget(string Name, string Underlying, string UnderlyingKey);
