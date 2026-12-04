using System.Text.Json;
using System.Text.Json.Serialization;
using FlakeLedger.Api;
using FlakeLedger.Api.Data;
using FlakeLedger.Api.Domain;
using FlakeLedger.Api.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<LedgerDb>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Ledger") ?? "Data Source=flake-ledger.db"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(ClassifierOptions.Default);
builder.Services.AddScoped<Ingest>();
builder.Services.AddScoped<Ledger>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<LedgerDb>();
    db.Database.EnsureCreated();
    if (app.Configuration.GetValue<bool>("Seed:Demo"))
        await DemoSeed.RunAsync(scope.ServiceProvider.GetRequiredService<Ingest>(), db);
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapLedgerEndpoints();
app.Run();

public partial class Program
{
    public const long MaxReportBytes = 5 * 1024 * 1024;
}
