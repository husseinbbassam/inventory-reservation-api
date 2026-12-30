using Npgsql;

namespace StockReservation.Strategies;

/// <summary>Look without locking, then change a row only if its version is still the one we saw.</summary>
public sealed class OptimisticStrategy : IStockStrategy
{
    public async Task<StockResult> TryReserveAsync(
        NpgsqlConnection connection, IReadOnlyList<OrderLine> lines, CancellationToken ct)
    {
        var seen = new Dictionary<string, (long Available, long Version)>();
        await using (var select = new NpgsqlCommand(
            "SELECT sku, on_hand - reserved, version FROM stock_items WHERE sku = ANY($1)", connection))
        {
            select.Parameters.Add(new() { Value = lines.Select(l => l.Sku).ToArray() });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                seen[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        }

        foreach (var line in lines)
        {
            if (!seen.TryGetValue(line.Sku, out var row))
                return new(StockOutcome.UnknownSku, line.Sku);
            if (row.Available < line.Quantity)
                return new(StockOutcome.Insufficient, line.Sku);
        }

        // These updates do take row locks, held until commit, so they still have to run in SKU order.
        await using var update = new NpgsqlBatch(connection);
        foreach (var line in lines)
        {
            update.BatchCommands.Add(new(
                """
                UPDATE stock_items SET reserved = reserved + $2, version = version + 1
                WHERE sku = $1 AND version = $3
                """)
            {
                Parameters =
                {
                    new() { Value = line.Sku }, new() { Value = line.Quantity }, new() { Value = seen[line.Sku].Version },
                },
            });
        }
        await update.ExecuteNonQueryAsync(ct);

        for (var i = 0; i < lines.Count; i++)
        {
            if (update.BatchCommands[i].RecordsAffected == 0)
                return new(StockOutcome.Conflict, lines[i].Sku);
        }
        return new(StockOutcome.Reserved);
    }
}
