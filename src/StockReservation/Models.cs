namespace StockReservation;

public sealed record OrderLine(string Sku, long Quantity);

public sealed record Stock(string Sku, long OnHand, long Reserved)
{
    public long Available => OnHand - Reserved;
}

public sealed record Reservation(
    Guid Id,
    string Status,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    IReadOnlyList<OrderLine> Lines);

public sealed record Drift(string Sku, long OnHand, long Reserved, long LedgerOnHand, long LedgerReserved);

public enum ReserveOutcome
{
    Created,
    Replayed,
    KeyReused,
    InsufficientStock,
    UnknownSku,
    TooMuchContention,
}

/// <param name="Attempts">Transactions started. Above 1 only when the optimistic strategy retried.</param>
public sealed record ReserveResult(ReserveOutcome Outcome, int Attempts, Reservation? Reservation = null, string? Sku = null);

public enum CloseOutcome
{
    Done,
    NotFound,
    Refused,
}

public sealed record CloseResult(CloseOutcome Outcome, Reservation? Reservation = null);

public enum ReceiveOutcome
{
    Received,
    Replayed,
    KeyReused,
}
