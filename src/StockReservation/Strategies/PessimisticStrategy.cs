using Npgsql;

namespace StockReservation.Strategies;

/// <summary>Lock the rows, look at them, then change them. Competing buyers queue on the lock.</summary>
public sealed class PessimisticStrategy : IStockStrategy
{
    public async Task<StockResult> TryReserveAsync(
        NpgsqlConnection connection, IReadOnlyList<OrderLine> lines, CancellationToken ct)
    {
        // FOR NO KEY UPDATE is the lock a plain UPDATE of these columns takes. FOR UPDATE would also
        // block the foreign key checks of other transactions, which gains nothing here.
        var available = new Dictionary<string, long>();
        await using (var select = new NpgsqlCommand(
            """
            SELECT sku, on_hand - reserved FROM stock_items
            WHERE sku = ANY($1) ORDER BY sku FOR NO KEY UPDATE
            """, connection))
        {
            select.Parameters.Add(new() { Value = lines.Select(l => l.Sku).ToArray() });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                available[reader.GetString(0)] = reader.GetInt64(1);
        }

        foreach (var line in lines)
        {
            if (!available.TryGetValue(line.Sku, out var free))
                return new(StockOutcome.UnknownSku, line.Sku);
            if (free < line.Quantity)
                return new(StockOutcome.Insufficient, line.Sku);
        }

        await using var update = new NpgsqlBatch(connection);
        foreach (var line in lines)
        {
            update.BatchCommands.Add(new(
                "UPDATE stock_items SET reserved = reserved + $2, version = version + 1 WHERE sku = $1")
            {
                Parameters = { new() { Value = line.Sku }, new() { Value = line.Quantity } },
            });
        }
        await update.ExecuteNonQueryAsync(ct);
        return new(StockOutcome.Reserved);
    }
}
