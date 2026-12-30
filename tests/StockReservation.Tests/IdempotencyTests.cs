using StockReservation.Strategies;

namespace StockReservation.Tests;

public sealed class IdempotencyTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("pessimistic")]
    [InlineData("optimistic")]
    [InlineData("atomic")]
    public async Task Parallel_requests_with_one_key_reserve_once(string strategy)
    {
        await using var database = await postgres.CreateDatabaseAsync(StockStrategies.Create(strategy));
        await database.ReceiveAsync("A", 100);
        await database.ReceiveAsync("B", 100);

        // The same order, with its lines listed in either order.
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() =>
        {
            OrderLine[] lines = i % 2 == 0 ? [new("A", 2), new("B", 1)] : [new("B", 1), new("A", 2)];
            return database.Reservations.ReserveAsync("same-key", lines, TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);
        })));

        Assert.Single(results, r => r.Outcome == ReserveOutcome.Created);
        Assert.Equal(39, results.Count(r => r.Outcome == ReserveOutcome.Replayed));
        Assert.Single(results.Select(r => r.Reservation!.Id).Distinct());
        Assert.Equal(3L, await database.ScalarAsync<long>("SELECT sum(reserved)::bigint FROM stock_items"));
        await database.AssertConsistentAsync();
    }

    [Fact]
    public async Task A_rejected_order_does_not_use_up_its_key()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 1);
        Task<ReserveResult> TryAsync() =>
            database.Reservations.ReserveAsync("k", [new("A", 2)], TimeSpan.FromMinutes(10), ct);

        Assert.Equal(ReserveOutcome.InsufficientStock, (await TryAsync()).Outcome);
        await database.ReceiveAsync("A", 1);
        Assert.Equal(ReserveOutcome.Created, (await TryAsync()).Outcome);
    }

    [Fact]
    public async Task Parallel_confirms_ship_the_stock_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 10);
        var reservation = (await database.ReserveAsync(new OrderLine("A", 3))).Reservation!;

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => database.Reservations.ConfirmAsync(reservation.Id, ct))));

        Assert.All(results, r => Assert.Equal(CloseOutcome.Done, r.Outcome));
        Assert.Equal(new Stock("A", 7, 0), await database.Stock.FindAsync("A", ct));
        await database.AssertConsistentAsync();
    }

    [Fact]
    public async Task Parallel_receipts_with_one_key_add_stock_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => database.Stock.ReceiveAsync("delivery-1", "A", 10, ct))));

        Assert.Single(results, ReceiveOutcome.Received);
        Assert.Equal(ReceiveOutcome.KeyReused, await database.Stock.ReceiveAsync("delivery-1", "A", 11, ct));
        Assert.Equal(new Stock("A", 10, 0), await database.Stock.FindAsync("A", ct));
        await database.AssertConsistentAsync();
    }
}
