using Npgsql;

namespace StockReservation;

public static class Schema
{
    public static async Task ApplyAsync(NpgsqlDataSource db, CancellationToken ct = default)
    {
        await using var stream = typeof(Schema).Assembly.GetManifestResourceStream("schema.sql")!;
        var sql = await new StreamReader(stream).ReadToEndAsync(ct);

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Several instances may start at once; the advisory lock lets one of them create the tables.
        await using (var wait = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274)", connection))
            await wait.ExecuteNonQueryAsync(ct);
        await using (var create = new NpgsqlCommand(sql, connection))
            await create.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
