using Npgsql;
using StockReservation.Strategies;

namespace StockReservation.Tests;

/// <summary>Closing a reservation does not depend on the reserve strategy, so these use one of them.</summary>
public sealed class ExpiryTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Expiry_returns_the_stock_and_a_late_confirm_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 5);
        var overdue = await ReserveAsync(database, "overdue", TimeSpan.FromMilliseconds(1));
        var current = await ReserveAsync(database, "current", TimeSpan.FromMinutes(10));
        await Task.Delay(20, ct);

        // Past the deadline but not swept yet: the confirm must already be refused.
        var early = await database.Reservations.ConfirmAsync(overdue.Id, ct);
        Assert.Equal((CloseOutcome.Refused, "pending"), (early.Outcome, early.Reservation!.Status));

        Assert.Equal(1, await database.Reservations.ExpireDueAsync(ct: ct));
        Assert.Equal(0, await database.Reservations.ExpireDueAsync(ct: ct));

        var late = await database.Reservations.ConfirmAsync(overdue.Id, ct);
        Assert.Equal((CloseOutcome.Refused, "expired"), (late.Outcome, late.Reservation!.Status));
        Assert.Equal(new Stock("A", 5, 1), await database.Stock.FindAsync("A", ct));
        Assert.Equal("pending", (await database.Reservations.FindAsync(current.Id, ct))!.Status);
        await database.AssertConsistentAsync();
    }

    [Fact]
    public async Task The_sweep_skips_a_reservation_whose_confirm_is_in_flight()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", 5);
        var reservation = await ReserveAsync(database, "r", TimeSpan.FromMilliseconds(1));
        await Task.Delay(20, ct);

        await using (var connection = await database.Db.OpenConnectionAsync(ct))
        await using (var inFlight = await connection.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("SELECT FROM reservations WHERE id = $1 FOR UPDATE", connection)
                { Parameters = { new() { Value = reservation.Id } } };
            await hold.ExecuteNonQueryAsync(ct);

            Assert.Equal(0, await database.Reservations.ExpireDueAsync(ct: ct));
            await inFlight.RollbackAsync(ct); // that confirm failed, so the next sweep picks the row up
        }

        Assert.Equal(1, await database.Reservations.ExpireDueAsync(ct: ct));
        await database.AssertConsistentAsync();
    }

    /// <summary>
    /// Each confirm is aimed at the moment its reservation expires, while two sweepers run flat out.
    /// Whoever wins, every reservation must end exactly once and its stock must move exactly once.
    /// </summary>
    [Fact]
    public async Task When_confirm_races_with_expiry_exactly_one_of_them_wins()
    {
        const int count = 300;
        var ct = TestContext.Current.CancellationToken;
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await database.ReceiveAsync("A", count);
        var reservations = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
            Task.Run(() => ReserveAsync(database, $"r{i}", TimeSpan.FromMinutes(10)))));

        // Deadlines are set only now, one every 5 ms, so a slow machine cannot miss them during setup.
        var clockOffset = await MeasureClockOffsetAsync(database);
        var firstDeadline = DateTime.UtcNow + clockOffset + TimeSpan.FromSeconds(1);
        var deadlines = reservations.Select((_, i) => firstDeadline.AddMilliseconds(5 * i)).ToArray();
        await using (var shorten = database.Db.CreateCommand(
            "UPDATE reservations r SET expires_at = d.at FROM unnest($1, $2) AS d (id, at) WHERE r.id = d.id"))
        {
            shorten.Parameters.Add(new() { Value = reservations.Select(r => r.Id).ToArray() });
            shorten.Parameters.Add(new() { Value = deadlines });
            await shorten.ExecuteNonQueryAsync(ct);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sweepers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            var expired = 0;
            while (!stop.IsCancellationRequested)
                expired += await database.Reservations.ExpireDueAsync(ct: ct);
            return expired;
        })).ToArray();

        var confirms = await Task.WhenAll(reservations.Select((reservation, i) => Task.Run(async () =>
        {
            var aim = deadlines[i] - clockOffset + TimeSpan.FromMilliseconds(Random.Shared.Next(-50, 26));
            var wait = aim - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            return (await database.Reservations.ConfirmAsync(reservation.Id, ct)).Outcome;
        })));

        while (await database.ScalarAsync<long>("SELECT count(*) FROM reservations WHERE status = 'pending'") > 0)
            await Task.Delay(20, ct);
        await stop.CancelAsync();
        var expired = (await Task.WhenAll(sweepers)).Sum();
        var confirmed = confirms.Count(o => o == CloseOutcome.Done);

        TestContext.Current.TestOutputHelper?.WriteLine($"{confirmed} confirmed, {expired} expired");
        Assert.True(confirmed > 0 && expired > 0, $"No race happened: {confirmed} confirmed, {expired} expired.");
        Assert.Equal(count, confirmed + expired);
        Assert.Equal(new Stock("A", count - confirmed, 0), await database.Stock.FindAsync("A", ct));
        Assert.Equal((long)count, await database.ScalarAsync<long>(
            "SELECT count(*) FROM stock_movements WHERE kind IN ('confirm', 'expire')"));
        await database.AssertConsistentAsync();
    }

    /// <summary>Database clock minus local clock, taken from the fastest of a few round trips.</summary>
    private static async Task<TimeSpan> MeasureClockOffsetAsync(TestDatabase database)
    {
        var (best, offset) = (TimeSpan.MaxValue, TimeSpan.Zero);
        for (var i = 0; i < 10; i++)
        {
            var before = DateTime.UtcNow;
            var remote = await database.ScalarAsync<DateTime>("SELECT clock_timestamp()");
            var roundTrip = DateTime.UtcNow - before;
            if (roundTrip < best)
                (best, offset) = (roundTrip, remote - before - roundTrip / 2);
        }
        return offset;
    }

    private static async Task<Reservation> ReserveAsync(TestDatabase database, string key, TimeSpan ttl)
    {
        var result = await database.Reservations.ReserveAsync(key, [new("A", 1)], ttl, TestContext.Current.CancellationToken);
        Assert.Equal(ReserveOutcome.Created, result.Outcome);
        return result.Reservation!;
    }
}
