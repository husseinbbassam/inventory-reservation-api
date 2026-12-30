// Load test: compares the reserve strategies through the HTTP API.
//
// Each run is one (scenario, strategy) pair with a new database and a new API process.
// Every round runs all pairs, and the strategy order rotates between rounds, so slow drift
// on the machine does not always hit the same strategy.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using Npgsql;
using StockReservation;
using StockReservation.Strategies;
using Testcontainers.PostgreSql;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var rounds = IntOption("--rounds", 5);
var seconds = IntOption("--seconds", 5);
var clients = IntOption("--clients", 64);
var output = Option("--out") ?? Path.Combine("docs", "benchmark");
var only = Option("--scenario");
const double warmupSeconds = 1.5;
const string postgresImage = "postgres:18.1-alpine";
const int port = 18474;

// Every order takes one unit per line.
Scenario[] scenarios =
[
    new("hot", "every buyer wants the same SKU", Skus: 1, LinesPerOrder: 1, UnitsPerSku: 100_000_000),
    new("spread", "1 random SKU out of 1,000", Skus: 1_000, LinesPerOrder: 1, UnitsPerSku: 100_000_000),
    new("basket", "3 random SKUs out of 100", Skus: 100, LinesPerOrder: 3, UnitsPerSku: 100_000_000),
    new("sold-out", "the same SKU, with no stock left", Skus: 1, LinesPerOrder: 1, UnitsPerSku: 1),
];
scenarios = [.. scenarios.Where(s => only is null || s.Name == only)];

// Testcontainers turns crash safety off to speed up tests. A shop's database needs it, and it changes the
// results, because the commit then waits for the disk while the stock row is still locked.
await using var postgres = new PostgreSqlBuilder(postgresImage)
    .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on", "-c", "max_connections=200")
    .Build();
await postgres.StartAsync();
await AssertCrashSafeAsync();

var runs = new List<Run>();
var started = DateTimeOffset.Now;
for (var round = 1; round <= rounds; round++)
{
    foreach (var scenario in scenarios)
    {
        for (var i = 0; i < StockStrategies.Names.Count; i++)
        {
            var strategy = StockStrategies.Names[(i + round - 1) % StockStrategies.Names.Count];
            var run = await RunAsync(round, scenario, strategy);
            runs.Add(run);
            Console.WriteLine(
                $"round {round}  {scenario.Name,-8}  {strategy,-11}  {run.Throughput,8:F0}/s  p50 {run.P50,6:F1}  p95 {run.P95,6:F1}  " +
                $"p99 {run.P99,6:F1} ms  conflicts {run.ConflictRate,6:P1}  gave up {run.GaveUpRate,6:P1}");
        }
    }
}

Directory.CreateDirectory(output);
await File.WriteAllTextAsync(Path.Combine(output, "runs.csv"), Csv(runs));
await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), await SummaryAsync());
Console.WriteLine($"Wrote runs.csv and summary.md to {Path.GetFullPath(output)}");
return;

async Task AssertCrashSafeAsync()
{
    await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
        "SELECT bool_and(setting = 'on') FROM pg_settings WHERE name IN ('fsync', 'synchronous_commit', 'full_page_writes')",
        connection);
    if (!(bool)(await command.ExecuteScalarAsync())!)
        throw new InvalidOperationException("PostgreSQL must run with crash safety on.");
}

async Task<Run> RunAsync(int round, Scenario scenario, string strategy)
{
    // A new database per run, so table size and bloat from earlier runs play no part.
    var name = $"bench_{Guid.NewGuid():N}";
    await ExecuteAsync(postgres.GetConnectionString(), $"CREATE DATABASE {name}");
    var connectionString = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
    {
        Database = name,
        MaxPoolSize = 50,
        MaxAutoPrepare = 50,
    }.ConnectionString;

    await using var db = NpgsqlDataSource.Create(connectionString);
    await Schema.ApplyAsync(db);
    await SeedAsync(db, scenario);
    // Pay for the previous run's dirty pages now rather than during the measurement.
    await ExecuteAsync(connectionString, "CHECKPOINT");

    using var api = StartApi(connectionString, strategy);
    try
    {
        using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = clients })
        {
            BaseAddress = new($"http://127.0.0.1:{port}"),
        };
        await WaitUntilReadyAsync(http, api);
        if (scenario.UnitsPerSku == 1)
            (await PostOrderAsync(http, scenario)).EnsureSuccessStatusCode();

        // Closed loop: each client sends its next order as soon as the previous one is answered.
        var clock = Stopwatch.StartNew();
        var end = warmupSeconds + seconds;
        var samples = await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => Task.Run(async () =>
        {
            var mine = new List<Sample>();
            while (clock.Elapsed.TotalSeconds < end)
            {
                var sentAt = clock.Elapsed;
                using var response = await PostOrderAsync(http, scenario);
                var doneAt = clock.Elapsed;
                if (!response.Headers.TryGetValues("Reservation-Attempts", out var header))
                    throw new InvalidOperationException($"{scenario.Name}/{strategy}: the API answered HTTP {(int)response.StatusCode}.");
                var attempts = int.Parse(header.Single());
                // Counted by completion time, so exactly `seconds` seconds of work are measured.
                if (doneAt.TotalSeconds >= warmupSeconds && doneAt.TotalSeconds < end)
                    mine.Add(new((doneAt - sentAt).TotalMilliseconds, response.StatusCode, attempts));
            }
            return mine;
        })));

        await AssertConsistentAsync(db, name);
        return Summarize(round, scenario, strategy, samples.SelectMany(s => s).ToArray());
    }
    finally
    {
        api.Kill();
        await api.WaitForExitAsync();
        await db.DisposeAsync();
        await ExecuteAsync(postgres.GetConnectionString(), $"DROP DATABASE {name} WITH (FORCE)");
    }
}

Run Summarize(int round, Scenario scenario, string strategy, Sample[] samples)
{
    // The answer this scenario is about: a reservation, or a clear "sold out".
    var wanted = scenario.UnitsPerSku == 1 ? HttpStatusCode.Conflict : HttpStatusCode.Created;
    var unexpected = samples.FirstOrDefault(s => s.Status != wanted && s.Status != HttpStatusCode.ServiceUnavailable);
    if (unexpected is not null)
        throw new InvalidOperationException($"{scenario.Name}/{strategy}: unexpected HTTP {(int)unexpected.Status}.");

    var latencies = samples.Select(s => s.Milliseconds).Order().ToArray();
    var attempts = samples.Sum(s => (long)s.Attempts);
    var gaveUp = samples.Count(s => s.Status == HttpStatusCode.ServiceUnavailable);
    // Every attempt but the last one of a request ended in a conflict; for a 503 the last one did too.
    var conflicts = attempts - samples.Length + gaveUp;
    return new(round, scenario.Name, strategy, samples.Length,
        Throughput: (samples.Length - gaveUp) / (double)seconds,
        P50: Percentile(latencies, 0.50), P95: Percentile(latencies, 0.95), P99: Percentile(latencies, 0.99),
        ConflictRate: conflicts / (double)attempts, GaveUpRate: gaveUp / (double)samples.Length);
}

// Nearest rank: always a latency that was really observed.
static double Percentile(double[] sorted, double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];

static async Task<HttpResponseMessage> PostOrderAsync(HttpClient http, Scenario scenario)
{
    var skus = new HashSet<int>();
    while (skus.Count < scenario.LinesPerOrder)
        skus.Add(Random.Shared.Next(scenario.Skus));
    using var request = new HttpRequestMessage(HttpMethod.Post, "/reservations")
    {
        Content = JsonContent.Create(new { lines = skus.Select(s => new { sku = $"SKU-{s}", quantity = 1 }) }),
    };
    request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
    return await http.SendAsync(request);
}

static async Task SeedAsync(NpgsqlDataSource db, Scenario scenario)
{
    await using var seed = db.CreateCommand(
        """
        WITH items AS (
            INSERT INTO stock_items (sku, on_hand) SELECT 'SKU-' || n, $2 FROM generate_series(0, $1 - 1) n RETURNING sku, on_hand)
        INSERT INTO stock_movements (sku, kind, on_hand_delta, reserved_delta, receipt_key)
        SELECT sku, 'receive', on_hand, 0, 'seed-' || sku FROM items
        """);
    seed.Parameters.Add(new() { Value = scenario.Skus });
    seed.Parameters.Add(new() { Value = scenario.UnitsPerSku });
    await seed.ExecuteNonQueryAsync();
    await using var analyze = db.CreateCommand("ANALYZE");
    await analyze.ExecuteNonQueryAsync();
}

// A fast strategy that loses count is worthless, so every run ends with this check.
static async Task AssertConsistentAsync(NpgsqlDataSource db, string database)
{
    if ((await new StockService(db).FindDriftAsync()).Count > 0)
        throw new InvalidOperationException("Counters do not match the ledger.");
    await using var deadlocks = db.CreateCommand("SELECT deadlocks FROM pg_stat_database WHERE datname = $1");
    deadlocks.Parameters.Add(new() { Value = database });
    if ((long)(await deadlocks.ExecuteScalarAsync())! > 0)
        throw new InvalidOperationException("PostgreSQL reported a deadlock.");
}

static Process StartApi(string connectionString, string strategy)
{
    var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "StockReservation.dll")])
    {
        WorkingDirectory = AppContext.BaseDirectory,
        Environment =
        {
            ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Logging__LogLevel__Default"] = "Warning",
            ["ConnectionStrings__Stock"] = connectionString,
            ["Strategy"] = strategy,
        },
    };
    return Process.Start(start)!;
}

static async Task WaitUntilReadyAsync(HttpClient http, Process api)
{
    for (var i = 0; i < 100; i++)
    {
        if (api.HasExited)
            throw new InvalidOperationException($"The API process stopped with exit code {api.ExitCode}.");
        try
        {
            if ((await http.GetAsync("/health")).IsSuccessStatusCode)
                return;
        }
        catch (HttpRequestException)
        {
            // Not listening yet.
        }
        await Task.Delay(100);
    }
    throw new TimeoutException("The API did not become ready.");
}

static async Task ExecuteAsync(string connectionString, string sql)
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
}

static string Csv(IEnumerable<Run> runs)
{
    var csv = new StringBuilder("round,scenario,strategy,requests,throughput_per_s,p50_ms,p95_ms,p99_ms,conflict_rate,gave_up_rate\n");
    foreach (var r in runs)
        csv.Append($"{r.Round},{r.Scenario},{r.Strategy},{r.Requests},{r.Throughput:F1},{r.P50:F2},{r.P95:F2},{r.P99:F2},{r.ConflictRate:F4},{r.GaveUpRate:F4}\n");
    return csv.ToString();
}

async Task<string> SummaryAsync()
{
    await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
    await connection.OpenAsync();
    await using var version = new NpgsqlCommand("SELECT version()", connection);

    var text = new StringBuilder();
    text.Append($"""
        Generated by `bench/StockReservation.Bench` on {started:yyyy-MM-dd HH:mm zzz}.

        - Load: {clients} clients in a closed loop, {warmupSeconds} s warm-up, then {seconds} s measured, {rounds} rounds
        - Client and API machine: {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical CPUs, .NET {Environment.Version}
        - Database: `{postgresImage}` in Docker, {await version.ExecuteScalarAsync()};
          default settings except `max_connections=200`, so every commit is flushed to disk

        Each cell is the median of the rounds, with the lowest and highest round in brackets.

        """);
    foreach (var scenario in scenarios)
    {
        var unit = scenario.UnitsPerSku == 1 ? "Rejections/s" : "Reservations/s";
        text.Append($"\n### {scenario.Name}: {scenario.Description}\n\n");
        text.Append($"| Strategy | {unit} | p50 ms | p95 ms | p99 ms | Conflict rate | Gave up (503) |\n|---|---|---|---|---|---|---|\n");
        foreach (var strategy in StockStrategies.Names)
        {
            var own = runs.Where(r => r.Scenario == scenario.Name && r.Strategy == strategy).ToArray();
            text.Append($"| {strategy} | {Cell(own, r => r.Throughput, "F0")} | {Cell(own, r => r.P50, "F1")} | {Cell(own, r => r.P95, "F1")} " +
                $"| {Cell(own, r => r.P99, "F1")} | {Cell(own, r => r.ConflictRate, "P1")} | {Cell(own, r => r.GaveUpRate, "P1")} |\n");
        }
    }
    return text.ToString();
}

static string Cell(Run[] runs, Func<Run, double> value, string format)
{
    var sorted = runs.Select(value).Order().ToArray();
    var middle = sorted.Length / 2;
    var median = sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    return sorted[^1] == 0 ? "0" : $"{median.ToString(format)} ({sorted[0].ToString(format)}–{sorted[^1].ToString(format)})";
}

string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

int IntOption(string name, int fallback) => Option(name) is { } value ? int.Parse(value) : fallback;

internal sealed record Scenario(string Name, string Description, int Skus, int LinesPerOrder, long UnitsPerSku);

internal sealed record Sample(double Milliseconds, HttpStatusCode Status, int Attempts);

internal sealed record Run(
    int Round, string Scenario, string Strategy, int Requests,
    double Throughput, double P50, double P95, double P99, double ConflictRate, double GaveUpRate);
