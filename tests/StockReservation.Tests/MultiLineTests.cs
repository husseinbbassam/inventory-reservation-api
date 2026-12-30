using Npgsql;
using StockReservation.Strategies;

namespace StockReservation.Tests;

public sealed class MultiLineTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("pessimistic")]
    [InlineData("optimistic")]
    [InlineData("atomic")]
    public async Task An_order_with_one_short_line_reserves_nothing(string strategy)
    {
        await using var database = await postgres.CreateDatabaseAsync(StockStrategies.Create(strategy));
        await database.ReceiveAsync("A", 10);
        await database.ReceiveAsync("B", 1);
        await database.ReceiveAsync("C", 10);

        var shortLine = await database.ReserveAsync(new("A", 5), new("B", 2), new("C", 5));
        var unknownSku = await database.ReserveAsync(new("A", 5), new("NOPE", 1));

        Assert.Equal((ReserveOutcome.InsufficientStock, "B"), (shortLine.Outcome, shortLine.Sku));
        Assert.Equal((ReserveOutcome.UnknownSku, "NOPE"), (unknownSku.Outcome, unknownSku.Sku));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT sum(reserved)::bigint FROM stock_items"));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM reservations"));
        await database.AssertConsistentAsync();
    }

    /// <summary>
    /// Orders list overlapping SKUs in random order while other tasks confirm, release and expire them.
    /// A deadlock would surface as PostgresException 40P01, which nothing in the service catches.
    /// </summary>
    [Theory]
    [InlineData("pessimistic")]
    [InlineData("optimistic")]
    [InlineData("atomic")]
    public async Task Overlapping_orders_do_not_deadlock(string strategy)
    {
        var ct = TestContext.Current.CancellationToken;
        // Mixed case and punctuation: a linguistic collation would sort these differently from C#.
        string[] skus = ["a-1", "A-2", "b_3", "B.4", "Z5", "z6"];
        await using var database = await postgres.CreateDatabaseAsync(StockStrategies.Create(strategy));
        foreach (var sku in skus)
            await database.ReceiveAsync(sku, 100_000);

        var orders = Enumerable.Range(0, 400).Select(i => Task.Run(async () =>
        {
            var lines = Random.Shared.GetItems(skus, 4).Distinct().Select(s => new OrderLine(s, 1)).ToArray();
            var ttl = i % 3 == 0 ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromMinutes(10);
            var result = await database.Reservations.ReserveAsync($"order-{i}", lines, ttl, ct);
            if (result.Reservation is not { } reservation)
                return result.Outcome;
            if (i % 3 == 1)
                await database.Reservations.ConfirmAsync(reservation.Id, ct);
            else if (i % 3 == 2)
                await database.Reservations.ReleaseAsync(reservation.Id, ct);
            return result.Outcome;
        })).ToArray();
        var all = Task.WhenAll(orders);
        while (!all.IsCompleted)
            await database.Reservations.ExpireDueAsync(10, ct);

        var outcomes = await all;
        if (strategy != "optimistic")
            Assert.All(outcomes, o => Assert.Equal(ReserveOutcome.Created, o));
        Assert.Contains(ReserveOutcome.Created, outcomes);
        await database.AssertConsistentAsync();
    }

    /// <summary>Control: the same rows locked in opposite orders do deadlock, so ordering is what prevents it.</summary>
    [Fact]
    public async Task Locking_in_opposite_orders_deadlocks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 10);
        await database.ReceiveAsync("B", 10);
        using var bothHoldOne = new Barrier(2);

        async Task LockBothAsync(string first, string second)
        {
            await using var connection = await database.Db.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await LockAsync(first);
            Assert.True(bothHoldOne.SignalAndWait(TimeSpan.FromSeconds(10), ct));
            await LockAsync(second);

            async Task LockAsync(string sku)
            {
                await using var command = new NpgsqlCommand("UPDATE stock_items SET version = version WHERE sku = $1", connection)
                    { Parameters = { new() { Value = sku } } };
                await command.ExecuteNonQueryAsync(ct);
            }
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => Task.WhenAll(
            Task.Run(() => LockBothAsync("A", "B"), ct), Task.Run(() => LockBothAsync("B", "A"), ct)));
        Assert.Equal(PostgresErrorCodes.DeadlockDetected, error.SqlState);
    }
}
