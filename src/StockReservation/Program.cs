using Npgsql;
using StockReservation;
using StockReservation.Strategies;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddSingleton(services => NpgsqlDataSource.Create(
    services.GetRequiredService<IConfiguration>().GetConnectionString("Stock")
    ?? throw new InvalidOperationException("Set ConnectionStrings:Stock.")));
builder.Services.AddSingleton(services => StockStrategies.Create(
    services.GetRequiredService<IConfiguration>()["Strategy"] ?? "atomic"));
builder.Services.AddSingleton<ReservationService>();
builder.Services.AddSingleton<StockService>();
builder.Services.AddHostedService<ExpiryWorker>();

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapApi();

await Schema.ApplyAsync(app.Services.GetRequiredService<NpgsqlDataSource>());
await app.RunAsync();

public partial class Program;
