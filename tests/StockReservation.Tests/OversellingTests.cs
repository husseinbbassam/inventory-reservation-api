using Npgsql;
using StockReservation.Strategies;

namespace StockReservation.Tests;

public sealed class OversellingTests(PostgresFixture postgres)
{
    private const int Buyers = 300;
    private const int Units = 40;

    [Theory]
    [InlineData("pessimistic")]
    [InlineData("optimistic")]
    [InlineData("atomic")]
    public async Task Many_buyers_on_one_hot_item_get_exactly_the_stock_there_is(string strategy)
    {
        await using var database = await postgres.CreateDatabaseAsync(StockStrategies.Create(strategy));
        await database.ReceiveAsync("HOT", Units);

        var results = await BuyInParallelAsync(database);

        var sold = results.Count(r => r.Outcome == ReserveOutcome.Created);
        Assert.All(results, r => Assert.Contains(r.Outcome,
            new[] { ReserveOutcome.Created, ReserveOutcome.InsufficientStock, ReserveOutcome.TooMuchContention }));

        // Only the optimistic strategy may turn a buyer away for contention while units are left.
        if (strategy == "optimistic")
            Assert.InRange(sold, 1, Units);
        else
            Assert.Equal(Units, sold);

        var stock = await database.Stock.FindAsync("HOT", TestContext.Current.CancellationToken);
        Assert.Equal(new Stock("HOT", Units, sold), stock);
        await database.AssertConsistentAsync();
    }

    /// <summary>Control: shows that the load above does catch a strategy that oversells.</summary>
    [Fact]
    public async Task The_same_load_oversells_when_the_strategy_reads_then_writes_without_protection()
    {
        await using var database = await postgres.CreateDatabaseAsync(new UnprotectedStrategy());
        await database.ReceiveAsync("HOT", Units);

        var results = await BuyInParallelAsync(database);

        Assert.True(results.Count(r => r.Outcome == ReserveOutcome.Created) > Units);
        Assert.NotEmpty(await database.Stock.FindDriftAsync(TestContext.Current.CancellationToken));
    }

    private static Task<ReserveResult[]> BuyInParallelAsync(TestDatabase database) =>
        Task.WhenAll(Enumerable.Range(0, Buyers).Select(_ => Task.Run(() => database.ReserveAsync(new OrderLine("HOT", 1)))));

    /// <summary>The classic lost update: two buyers read the same number and both write "that plus one".</summary>
    private sealed class UnprotectedStrategy : IStockStrategy
    {
        public async Task<StockResult> TryReserveAsync(
            NpgsqlConnection connection, IReadOnlyList<OrderLine> lines, CancellationToken ct)
        {
            var line = lines.Single();
            long onHand, reserved;
            await using (var select = new NpgsqlCommand("SELECT on_hand, reserved FROM stock_items WHERE sku = $1", connection)
                { Parameters = { new() { Value = line.Sku } } })
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                (onHand, reserved) = (reader.GetInt64(0), reader.GetInt64(1));
            }
            if (onHand - reserved < line.Quantity)
                return new(StockOutcome.Insufficient, line.Sku);

            await using var update = new NpgsqlCommand("UPDATE stock_items SET reserved = $2 WHERE sku = $1", connection)
                { Parameters = { new() { Value = line.Sku }, new() { Value = reserved + line.Quantity } } };
            await update.ExecuteNonQueryAsync(ct);
            return new(StockOutcome.Reserved);
        }
    }
}
