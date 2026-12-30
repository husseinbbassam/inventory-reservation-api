using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using StockReservation.Strategies;

namespace StockReservation.Tests;

public sealed class ApiTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("pessimistic")]
    [InlineData("optimistic")]
    [InlineData("atomic")]
    public async Task Reserve_confirm_release_and_expire_over_http(string strategy)
    {
        await using var database = await postgres.CreateDatabaseAsync(StockStrategies.Create(strategy));
        await using var app = Start(database, strategy);
        using var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "/stock/A/receipts", "in", new { quantity = 10 })).StatusCode);

        // Reserve, then replay the same key.
        var order = new { lines = new[] { new { sku = "A", quantity = 4 } } };
        var created = await PostAsync(client, "/reservations", "o1", order);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var first = (await created.Content.ReadFromJsonAsync<Reservation>(Ct))!;
        Assert.Equal($"/reservations/{first.Id}", created.Headers.Location!.ToString());
        var replayed = await PostAsync(client, "/reservations", "o1", order);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.Equal(first.Id, (await replayed.Content.ReadFromJsonAsync<Reservation>(Ct))!.Id);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await PostAsync(client, "/reservations", "o1", new { lines = new[] { new { sku = "A", quantity = 5 } } })).StatusCode);

        // Confirm twice, then try to release what has shipped.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/reservations/{first.Id}/confirm", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/reservations/{first.Id}/confirm", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/reservations/{first.Id}/release", null, Ct)).StatusCode);

        // Release, then try to confirm.
        var second = (await (await PostAsync(client, "/reservations", "o2", order)).Content.ReadFromJsonAsync<Reservation>(Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/reservations/{second.Id}/release", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/reservations/{second.Id}/confirm", null, Ct)).StatusCode);

        // The background worker expires the third one on its own.
        var third = (await (await PostAsync(client, "/reservations", "o3", new { order.lines, ttlSeconds = 1 }))
            .Content.ReadFromJsonAsync<Reservation>(Ct))!;
        for (var i = 0; i < 100 && third.Status == "pending"; i++)
        {
            await Task.Delay(100, Ct);
            third = (await client.GetFromJsonAsync<Reservation>($"/reservations/{third.Id}", Ct))!;
        }
        Assert.Equal("expired", third.Status);

        Assert.Equal(new Stock("A", 6, 0), await client.GetFromJsonAsync<Stock>("/stock/A", Ct));
        Assert.Empty((await client.GetFromJsonAsync<Drift[]>("/ledger/drift", Ct))!);
        await database.AssertConsistentAsync();
    }

    [Fact]
    public async Task Bad_requests_are_refused_with_a_reason()
    {
        await using var database = await postgres.CreateDatabaseAsync(new AtomicStrategy());
        await using var app = Start(database, "atomic");
        using var client = app.CreateClient();
        await PostAsync(client, "/stock/A/receipts", "in", new { quantity = 1 });

        var line = new { sku = "A", quantity = 1 };
        await ExpectAsync(400, null, new { lines = new[] { line } });
        await ExpectAsync(400, "k", new { });
        await ExpectAsync(400, "k", new { lines = Array.Empty<object>() });
        await ExpectAsync(400, "k", new { lines = new object?[] { null } });
        await ExpectAsync(400, "k", new { lines = new[] { line, line } });
        await ExpectAsync(400, "k", new { lines = new[] { new { sku = "A", quantity = 0 } } });
        await ExpectAsync(400, "k", new { lines = new[] { new { sku = "š", quantity = 1 } } });
        await ExpectAsync(400, "k", new { lines = new[] { line }, ttlSeconds = 0 });
        await ExpectAsync(404, "k", new { lines = new[] { new { sku = "NOPE", quantity = 1 } } });
        await ExpectAsync(409, "k", new { lines = new[] { new { sku = "A", quantity = 2 } } });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/stock/NOPE", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/reservations/{Guid.NewGuid()}/confirm", null, Ct)).StatusCode);
        Assert.Equal(new Stock("A", 1, 0), await client.GetFromJsonAsync<Stock>("/stock/A", Ct));

        async Task ExpectAsync(int status, string? key, object body)
        {
            var response = await PostAsync(client, "/reservations", key, body);
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Contains("detail", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    private static WebApplicationFactory<Program> Start(TestDatabase database, string strategy) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Stock", database.ConnectionString)
            .UseSetting("Strategy", strategy));

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string? key, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request, Ct);
    }
}
