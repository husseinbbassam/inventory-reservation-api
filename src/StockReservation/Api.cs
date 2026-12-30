using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace StockReservation;

public sealed record ReserveRequest(IReadOnlyList<OrderLine>? Lines, int? TtlSeconds);

public sealed record ReceiptRequest(long Quantity);

public static partial class Api
{
    private const int DefaultTtlSeconds = 15 * 60;
    private const int MaxTtlSeconds = 24 * 60 * 60;
    private const int MaxLines = 50;
    private const long MaxQuantity = 1_000_000;

    // ASCII only, so C# and PostgreSQL cannot disagree about sort order (see schema.sql).
    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex SkuPattern();

    public static void MapApi(this WebApplication app)
    {
        app.MapGet("/health", async (Npgsql.NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var ping = db.CreateCommand("SELECT 1");
            await ping.ExecuteScalarAsync(ct);
            return Results.Ok(new { status = "ok" });
        });

        app.MapPost("/stock/{sku}/receipts", ReceiveAsync);
        app.MapGet("/stock/{sku}", async (string sku, StockService stock, CancellationToken ct) =>
            await stock.FindAsync(sku, ct) is { } found ? Results.Ok(found) : Results.NotFound());

        app.MapPost("/reservations", ReserveAsync);
        app.MapGet("/reservations/{id:guid}", async (Guid id, ReservationService reservations, CancellationToken ct) =>
            await reservations.FindAsync(id, ct) is { } found ? Results.Ok(found) : Results.NotFound());
        app.MapPost("/reservations/{id:guid}/confirm", async (Guid id, ReservationService reservations, CancellationToken ct) =>
            ToHttp(await reservations.ConfirmAsync(id, ct)));
        app.MapPost("/reservations/{id:guid}/release", async (Guid id, ReservationService reservations, CancellationToken ct) =>
            ToHttp(await reservations.ReleaseAsync(id, ct)));

        app.MapGet("/ledger/drift", (StockService stock, CancellationToken ct) => stock.FindDriftAsync(ct));
    }

    private static async Task<IResult> ReceiveAsync(
        string sku, ReceiptRequest request, [FromHeader(Name = "Idempotency-Key")] string? key,
        StockService stock, CancellationToken ct)
    {
        var error = KeyError(key) ?? LineError(new(sku, request.Quantity));
        if (error is not null)
            return Problem(400, error);

        return await stock.ReceiveAsync(key!, sku, request.Quantity, ct) switch
        {
            ReceiveOutcome.KeyReused => KeyReused(),
            _ => Results.Ok(await stock.FindAsync(sku, ct)),
        };
    }

    private static async Task<IResult> ReserveAsync(
        ReserveRequest request, [FromHeader(Name = "Idempotency-Key")] string? key,
        ReservationService reservations, HttpResponse response, CancellationToken ct)
    {
        var error = KeyError(key) ?? OrderError(request);
        if (error is not null)
            return Problem(400, error);

        var ttl = TimeSpan.FromSeconds(request.TtlSeconds ?? DefaultTtlSeconds);
        var result = await reservations.ReserveAsync(key!, request.Lines!, ttl, ct);
        response.Headers["Reservation-Attempts"] = result.Attempts.ToString();

        switch (result.Outcome)
        {
            case ReserveOutcome.Created:
                return Results.Created($"/reservations/{result.Reservation!.Id}", result.Reservation);
            case ReserveOutcome.Replayed:
                return Results.Ok(result.Reservation);
            case ReserveOutcome.KeyReused:
                return KeyReused();
            case ReserveOutcome.InsufficientStock:
                return Problem(409, $"Not enough stock for '{result.Sku}'. Nothing was reserved.");
            case ReserveOutcome.UnknownSku:
                return Problem(404, $"Unknown SKU '{result.Sku}'. Nothing was reserved.");
            default:
                response.Headers.RetryAfter = "1";
                return Problem(503, "Too many buyers are competing for this stock. Nothing was reserved; retry with the same key.");
        }
    }

    private static IResult ToHttp(CloseResult result) => result.Outcome switch
    {
        CloseOutcome.Done => Results.Ok(result.Reservation),
        CloseOutcome.NotFound => Results.NotFound(),
        _ => Problem(409, result.Reservation!.Status == "pending"
            ? "The reservation is past its expiry time."
            : $"The reservation is already {result.Reservation.Status}."),
    };

    private static string? KeyError(string? key) =>
        key is { Length: >= 1 and <= 200 } ? null : "Send an Idempotency-Key header of 1 to 200 characters.";

    private static string? OrderError(ReserveRequest request)
    {
        if (request.Lines is not { Count: >= 1 and <= MaxLines } lines)
            return $"Send 1 to {MaxLines} lines.";
        if (request.TtlSeconds is < 1 or > MaxTtlSeconds)
            return $"ttlSeconds must be between 1 and {MaxTtlSeconds}.";
        if (lines.Select(LineError).FirstOrDefault(e => e is not null) is { } lineError)
            return lineError;
        return lines.DistinctBy(l => l.Sku).Count() == lines.Count ? null : "Each SKU may appear only once.";
    }

    private static string? LineError(OrderLine? line) => line switch
    {
        { Sku: { } sku } when !SkuPattern().IsMatch(sku) =>
            "A SKU is 1 to 64 characters: letters, digits, dot, underscore or hyphen.",
        { Sku: not null, Quantity: >= 1 and <= MaxQuantity } => null,
        { Sku: not null } => $"Quantity must be between 1 and {MaxQuantity}.",
        _ => "Each line needs a sku and a quantity.",
    };

    private static IResult KeyReused() => Problem(422, "This Idempotency-Key was already used for a different request.");

    private static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);
}
