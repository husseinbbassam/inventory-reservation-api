using Npgsql;

namespace StockReservation.Strategies;

/// <summary>Check and change in one statement. PostgreSQL re-checks the condition after any lock wait.</summary>
public sealed class AtomicStrategy : IStockStrategy
{
    public async Task<StockResult> TryReserveAsync(
        NpgsqlConnection connection, IReadOnlyList<OrderLine> lines, CancellationToken ct)
    {
        // One statement per line, sent together. A single multi-row UPDATE would be shorter,
        // but PostgreSQL does not promise the order in which it locks the rows.
        await using var update = new NpgsqlBatch(connection);
        foreach (var line in lines)
        {
            update.BatchCommands.Add(new(
                """
                UPDATE stock_items SET reserved = reserved + $2, version = version + 1
                WHERE sku = $1 AND on_hand - reserved >= $2
                """)
            {
                Parameters = { new() { Value = line.Sku }, new() { Value = line.Quantity } },
            });
        }
        await update.ExecuteNonQueryAsync(ct);

        for (var i = 0; i < lines.Count; i++)
        {
            if (update.BatchCommands[i].RecordsAffected == 0)
                return new(await ExistsAsync(connection, lines[i].Sku, ct)
                    ? StockOutcome.Insufficient
                    : StockOutcome.UnknownSku, lines[i].Sku);
        }
        return new(StockOutcome.Reserved);
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection connection, string sku, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT FROM stock_items WHERE sku = $1)", connection)
        {
            Parameters = { new() { Value = sku } },
        };
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }
}
