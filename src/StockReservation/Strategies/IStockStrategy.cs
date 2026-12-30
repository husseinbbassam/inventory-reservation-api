using Npgsql;

namespace StockReservation.Strategies;

public enum StockOutcome
{
    Reserved,
    Insufficient,
    UnknownSku,

    /// <summary>Another transaction changed a row first. Roll back and try again.</summary>
    Conflict,
}

public readonly record struct StockResult(StockOutcome Outcome, string? Sku = null);

/// <summary>
/// Decides whether every line fits in the available stock and, if so, adds it to <c>reserved</c>.
/// Runs inside the caller's READ COMMITTED transaction; the caller rolls back on anything but Reserved.
/// </summary>
public interface IStockStrategy
{
    /// <param name="lines">Distinct SKUs in ordinal order. Rows must be locked in this order.</param>
    Task<StockResult> TryReserveAsync(NpgsqlConnection connection, IReadOnlyList<OrderLine> lines, CancellationToken ct);
}

public static class StockStrategies
{
    public static readonly IReadOnlyList<string> Names = ["pessimistic", "optimistic", "atomic"];

    public static IStockStrategy Create(string name) => name switch
    {
        "pessimistic" => new PessimisticStrategy(),
        "optimistic" => new OptimisticStrategy(),
        "atomic" => new AtomicStrategy(),
        _ => throw new ArgumentException($"Unknown strategy '{name}'. Use one of: {string.Join(", ", Names)}."),
    };
}
