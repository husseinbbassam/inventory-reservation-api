using Npgsql;
using StockReservation.Strategies;
using StockReservation.Tests;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace StockReservation.Tests;

/// <summary>One real PostgreSQL server for the whole run; every test gets its own database on it.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18.1-alpine")
        .WithCommand("-c", "max_connections=500")
        .Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public async Task<TestDatabase> CreateDatabaseAsync(IStockStrategy strategy)
    {
        var name = "t" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = name,
            MaxPoolSize = 60,
            IncludeErrorDetail = true,
        }.ConnectionString;
        var database = new TestDatabase(connectionString, strategy);
        await Schema.ApplyAsync(database.Db);
        return database;
    }
}

public sealed class TestDatabase(string connectionString, IStockStrategy strategy) : IAsyncDisposable
{
    public string ConnectionString { get; } = connectionString;
    public NpgsqlDataSource Db { get; } = NpgsqlDataSource.Create(connectionString);

    public ReservationService Reservations => field ??= new(Db, strategy);
    public StockService Stock => field ??= new(Db);

    public Task ReceiveAsync(string sku, long quantity) =>
        Stock.ReceiveAsync(Guid.NewGuid().ToString(), sku, quantity, TestContext.Current.CancellationToken);

    public Task<ReserveResult> ReserveAsync(params OrderLine[] lines) =>
        Reservations.ReserveAsync(Guid.NewGuid().ToString(), lines, TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = Db.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>Counters match the ledger, and <c>reserved</c> matches the reservations still pending.</summary>
    public async Task AssertConsistentAsync()
    {
        Assert.Empty(await Stock.FindDriftAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await ScalarAsync<long>(
            """
            SELECT count(*) FROM stock_items i
            WHERE reserved <> (SELECT coalesce(sum(l.quantity), 0) FROM reservation_lines l
                               JOIN reservations r ON r.id = l.reservation_id
                               WHERE l.sku = i.sku AND r.status = 'pending')
            """));
    }

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}
