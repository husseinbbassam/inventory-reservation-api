using Npgsql;
using StockReservation.Strategies;

namespace StockReservation;

/// <summary>
/// Reserve, confirm, release and expire. Every method that changes stock runs one transaction that
/// locks in the same order: the reservation row first, then stock rows by ordinal SKU.
/// </summary>
public sealed class ReservationService(NpgsqlDataSource db, IStockStrategy strategy)
{
    public const int MaxAttempts = 10;

    public async Task<ReserveResult> ReserveAsync(
        string idempotencyKey, IEnumerable<OrderLine> order, TimeSpan ttl, CancellationToken ct = default)
    {
        var lines = order.OrderBy(l => l.Sku, StringComparer.Ordinal).ToArray();

        for (var attempt = 1; ; attempt++)
        {
            var result = await TryReserveOnceAsync(idempotencyKey, lines, ttl, attempt, ct);
            if (result is not null)
                return result;
            if (attempt == MaxAttempts)
                return new(ReserveOutcome.TooMuchContention, attempt);

            // Random delay from a growing window, so the losers of one race do not all meet again.
            var windowMs = Math.Min(100, 2 << attempt);
            await Task.Delay(Random.Shared.Next(windowMs + 1), ct);
        }
    }

    /// <returns>Null when another transaction got in the way and the order should be tried again.</returns>
    private async Task<ReserveResult?> TryReserveOnceAsync(
        string key, OrderLine[] lines, TimeSpan ttl, int attempt, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Claims the key. A concurrent request with the same key waits here until we commit or roll back.
        var id = Guid.CreateVersion7();
        DateTime createdAt, expiresAt;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO reservations (id, idempotency_key, created_at, expires_at)
            VALUES ($1, $2, now(), now() + $3)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING created_at, expires_at
            """, connection)
            { Parameters = { new() { Value = id }, new() { Value = key }, new() { Value = ttl } } })
        await using (var reader = await insert.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                await reader.CloseAsync();
                return await ReplayAsync(connection, key, lines, ttl, attempt, ct);
            }
            (createdAt, expiresAt) = (reader.GetDateTime(0), reader.GetDateTime(1));
        }

        // Leaving without a commit rolls everything back, including the claimed key.
        var stock = await strategy.TryReserveAsync(connection, lines, ct);
        switch (stock.Outcome)
        {
            case StockOutcome.Conflict: return null;
            case StockOutcome.Insufficient: return new(ReserveOutcome.InsufficientStock, attempt, Sku: stock.Sku);
            case StockOutcome.UnknownSku: return new(ReserveOutcome.UnknownSku, attempt, Sku: stock.Sku);
        }

        await using (var record = new NpgsqlBatch(connection))
        {
            var skus = lines.Select(l => l.Sku).ToArray();
            var quantities = lines.Select(l => l.Quantity).ToArray();
            record.BatchCommands.Add(new(
                "INSERT INTO reservation_lines (reservation_id, sku, quantity) SELECT $1, * FROM unnest($2, $3)")
            {
                Parameters = { new() { Value = id }, new() { Value = skus }, new() { Value = quantities } },
            });
            record.BatchCommands.Add(new(
                """
                INSERT INTO stock_movements (sku, kind, on_hand_delta, reserved_delta, reservation_id)
                SELECT sku, 'reserve', 0, quantity, $1 FROM unnest($2, $3) AS l (sku, quantity)
                """)
            {
                Parameters = { new() { Value = id }, new() { Value = skus }, new() { Value = quantities } },
            });
            await record.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return new(ReserveOutcome.Created, attempt, new(id, "pending", createdAt, expiresAt, lines));
    }

    private static async Task<ReserveResult> ReplayAsync(
        NpgsqlConnection connection, string key, OrderLine[] lines, TimeSpan ttl, int attempt, CancellationToken ct)
    {
        await using var find = new NpgsqlCommand("SELECT id FROM reservations WHERE idempotency_key = $1", connection)
        {
            Parameters = { new() { Value = key } },
        };
        var id = (Guid)(await find.ExecuteScalarAsync(ct))!;
        var existing = (await FindAsync(connection, id, ct))!;

        var sameRequest = existing.Lines.SequenceEqual(lines) && existing.ExpiresAt - existing.CreatedAt == ttl;
        return sameRequest
            ? new(ReserveOutcome.Replayed, attempt, existing)
            : new(ReserveOutcome.KeyReused, attempt);
    }

    public async Task<CloseResult> ConfirmAsync(Guid id, CancellationToken ct = default)
    {
        // The deadline is checked with the database clock, the same one the expiry sweep uses.
        var reservation = await CloseAsync(id, "confirmed", "AND expires_at > clock_timestamp()", ct);
        return reservation switch
        {
            null => new(CloseOutcome.NotFound),
            { Status: "confirmed" } => new(CloseOutcome.Done, reservation),
            _ => new(CloseOutcome.Refused, reservation),
        };
    }

    public async Task<CloseResult> ReleaseAsync(Guid id, CancellationToken ct = default)
    {
        var reservation = await CloseAsync(id, "released", "", ct);
        return reservation switch
        {
            null => new(CloseOutcome.NotFound),
            { Status: "confirmed" } => new(CloseOutcome.Refused, reservation),
            _ => new(CloseOutcome.Done, reservation), // released now, earlier, or already expired: the stock is back
        };
    }

    /// <summary>Moves a pending reservation to <paramref name="status"/> if it still can, and returns its final state.</summary>
    private async Task<Reservation?> CloseAsync(Guid id, string status, string extraCondition, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Only one transaction can move a row out of 'pending', so stock is given back or shipped once.
        await using (var close = new NpgsqlCommand(
            $"""
            UPDATE reservations SET status = $2, closed_at = clock_timestamp()
            WHERE id = $1 AND status = 'pending' {extraCondition}
            """, connection)
            { Parameters = { new() { Value = id }, new() { Value = status } } })
        {
            if (await close.ExecuteNonQueryAsync(ct) == 1)
                await SettleStockAsync(connection, [id], status == "confirmed" ? "confirm" : "release", ct);
        }

        var reservation = await FindAsync(connection, id, ct);
        await transaction.CommitAsync(ct);
        return reservation;
    }

    /// <summary>Expires up to <paramref name="batchSize"/> overdue reservations. Safe to run from several instances.</summary>
    public async Task<int> ExpireDueAsync(int batchSize = 100, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // SKIP LOCKED: a row locked by a confirm or by another sweeper is being handled already.
        var ids = new List<Guid>();
        await using (var claim = new NpgsqlCommand(
            """
            UPDATE reservations SET status = 'expired', closed_at = clock_timestamp()
            WHERE id = ANY (ARRAY(
                SELECT id FROM reservations
                WHERE status = 'pending' AND expires_at <= clock_timestamp()
                ORDER BY expires_at LIMIT $1
                FOR UPDATE SKIP LOCKED))
            RETURNING id
            """, connection)
            { Parameters = { new() { Value = batchSize } } })
        await using (var reader = await claim.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                ids.Add(reader.GetGuid(0));
        }

        if (ids.Count > 0)
            await SettleStockAsync(connection, [.. ids], "expire", ct);
        await transaction.CommitAsync(ct);
        return ids.Count;
    }

    /// <summary>
    /// Takes closed reservations out of <c>reserved</c>, and out of <c>on_hand</c> when confirmed.
    /// The caller owns the reservations, so there is nothing to check and all strategies share this path.
    /// </summary>
    private static async Task SettleStockAsync(NpgsqlConnection connection, Guid[] ids, string kind, CancellationToken ct)
    {
        var totals = new List<OrderLine>();
        await using (var select = new NpgsqlCommand(
            """
            SELECT sku, sum(quantity)::bigint FROM reservation_lines
            WHERE reservation_id = ANY($1) GROUP BY sku
            """, connection)
            { Parameters = { new() { Value = ids } } })
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                totals.Add(new(reader.GetString(0), reader.GetInt64(1)));
        }

        var shipped = kind == "confirm" ? 1 : 0;
        await using var batch = new NpgsqlBatch(connection);
        foreach (var line in totals.OrderBy(l => l.Sku, StringComparer.Ordinal))
        {
            batch.BatchCommands.Add(new(
                """
                UPDATE stock_items SET on_hand = on_hand - $2, reserved = reserved - $3, version = version + 1
                WHERE sku = $1
                """)
            {
                Parameters =
                {
                    new() { Value = line.Sku }, new() { Value = line.Quantity * shipped }, new() { Value = line.Quantity },
                },
            });
        }
        batch.BatchCommands.Add(new(
            """
            INSERT INTO stock_movements (sku, kind, on_hand_delta, reserved_delta, reservation_id)
            SELECT sku, $2, -quantity * $3, -quantity, reservation_id
            FROM reservation_lines WHERE reservation_id = ANY($1)
            """)
        {
            Parameters = { new() { Value = ids }, new() { Value = kind }, new() { Value = (long)shipped } },
        });
        await batch.ExecuteNonQueryAsync(ct);
    }

    public async Task<Reservation?> FindAsync(Guid id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        return await FindAsync(connection, id, ct);
    }

    private static async Task<Reservation?> FindAsync(NpgsqlConnection connection, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT r.status, r.created_at, r.expires_at, l.sku, l.quantity
            FROM reservations r JOIN reservation_lines l ON l.reservation_id = r.id
            WHERE r.id = $1 ORDER BY l.sku
            """, connection)
            { Parameters = { new() { Value = id } } };
        await using var reader = await command.ExecuteReaderAsync(ct);

        Reservation? reservation = null;
        var lines = new List<OrderLine>();
        while (await reader.ReadAsync(ct))
        {
            reservation ??= new(id, reader.GetString(0), reader.GetDateTime(1), reader.GetDateTime(2), lines);
            lines.Add(new(reader.GetString(3), reader.GetInt64(4)));
        }
        return reservation;
    }
}
