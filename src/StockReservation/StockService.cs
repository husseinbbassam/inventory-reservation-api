using Npgsql;

namespace StockReservation;

/// <summary>Stock receipts, stock queries and the ledger check.</summary>
public sealed class StockService(NpgsqlDataSource db)
{
    public async Task<ReceiveOutcome> ReceiveAsync(
        string idempotencyKey, string sku, long quantity, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using var record = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new("INSERT INTO stock_items (sku) VALUES ($1) ON CONFLICT DO NOTHING")
                {
                    Parameters = { new() { Value = sku } },
                },
                new("""
                    INSERT INTO stock_movements (sku, kind, on_hand_delta, reserved_delta, receipt_key)
                    VALUES ($1, 'receive', $2, 0, $3) ON CONFLICT (receipt_key) DO NOTHING
                    """)
                {
                    Parameters = { new() { Value = sku }, new() { Value = quantity }, new() { Value = idempotencyKey } },
                },
            },
        };
        await record.ExecuteNonQueryAsync(ct);

        if (record.BatchCommands[1].RecordsAffected == 0)
        {
            await using var same = new NpgsqlCommand(
                "SELECT EXISTS (SELECT FROM stock_movements WHERE receipt_key = $1 AND sku = $2 AND on_hand_delta = $3)",
                connection)
                { Parameters = { new() { Value = idempotencyKey }, new() { Value = sku }, new() { Value = quantity } } };
            return (bool)(await same.ExecuteScalarAsync(ct))! ? ReceiveOutcome.Replayed : ReceiveOutcome.KeyReused;
        }

        await using var update = new NpgsqlCommand(
            "UPDATE stock_items SET on_hand = on_hand + $2, version = version + 1 WHERE sku = $1", connection)
            { Parameters = { new() { Value = sku }, new() { Value = quantity } } };
        await update.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return ReceiveOutcome.Received;
    }

    public async Task<Stock?> FindAsync(string sku, CancellationToken ct = default)
    {
        await using var command = db.CreateCommand("SELECT on_hand, reserved FROM stock_items WHERE sku = $1");
        command.Parameters.Add(new() { Value = sku });
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(sku, reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    /// <summary>SKUs whose counters differ from the sum of their ledger rows. Empty when all is well.</summary>
    public async Task<IReadOnlyList<Drift>> FindDriftAsync(CancellationToken ct = default)
    {
        await using var command = db.CreateCommand(
            "SELECT sku, on_hand, reserved, ledger_on_hand, ledger_reserved FROM stock_drift ORDER BY sku");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var drift = new List<Drift>();
        while (await reader.ReadAsync(ct))
            drift.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        return drift;
    }
}
