using Npgsql;
using StockReservation.Strategies;

namespace StockReservation.Tests;

public sealed class LedgerTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Damaged_counters_are_detected_and_rebuilt_from_the_ledger()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 10);
        await database.ReceiveAsync("B", 10);
        await database.ReserveAsync(new OrderLine("A", 4));
        var shipped = await database.ReserveAsync(new OrderLine("A", 3));
        await database.Reservations.ConfirmAsync(shipped.Reservation!.Id, ct);
        await database.AssertConsistentAsync();

        await using (var damage = database.Db.CreateCommand("UPDATE stock_items SET on_hand = 99, reserved = 1 WHERE sku = 'A'"))
            await damage.ExecuteNonQueryAsync(ct);

        Assert.Equal([new Drift("A", 99, 1, 7, 4)], await database.Stock.FindDriftAsync(ct));
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT rebuild_stock_from_ledger()"));
        Assert.Equal(new Stock("A", 7, 4), await database.Stock.FindAsync("A", ct));
        await database.AssertConsistentAsync();
    }

    [Theory]
    [InlineData("UPDATE stock_movements SET on_hand_delta = 0")]
    [InlineData("DELETE FROM stock_movements")]
    [InlineData("TRUNCATE stock_movements")]
    public async Task Ledger_rows_cannot_be_changed(string sql)
    {
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 10);

        await using var command = database.Db.CreateCommand(sql);
        var error = await Assert.ThrowsAsync<PostgresException>(
            () => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        Assert.Contains("append-only", error.MessageText);
    }
}
