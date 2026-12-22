using FluxoCaixa;
using Npgsql;

if (args is ["health", var address])
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    try { return (await probe.GetAsync(address)).IsSuccessStatusCode ? 0 : 1; }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return 1; }
}
if (args is not [("ledger" or "consolidator" or "relay")])
{
    Console.Error.WriteLine("Escolha ledger, consolidator ou relay.");
    return 1;
}

var mode = args[0];
var connection = new NpgsqlConnectionStringBuilder(Env.Require("DATABASE_URL"))
{
    MaxPoolSize = 12, Timeout = 2, CommandTimeout = 2,
    Options = "-c statement_timeout=1700 -c lock_timeout=1300 -c idle_in_transaction_session_timeout=5000"
};
await using var db = NpgsqlDataSource.Create(connection.ConnectionString);
if (mode == "relay")
{
    var worker = Host.CreateApplicationBuilder();
    ConfigureLogging(worker.Logging);
    worker.Services.AddSingleton(db);
    worker.Services.AddHostedService<RelayWorker>();
    await worker.Build().RunAsync();
    return 0;
}

var builder = WebApplication.CreateBuilder([]);
ConfigureLogging(builder.Logging);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16_384);
var app = builder.Build();
var auth = DemoAuth.FromEnvironment(mode == "consolidator");
var port = Env.Int("PORT", mode == "ledger" ? 8081 : 8082, 1024, 65535);
var host = Environment.GetEnvironmentVariable("HOST") ?? "127.0.0.1";
app.Urls.Add($"http://{host}:{port}");
HttpSupport.Map(app, mode, db, mode == "ledger"
    ? "SELECT 1 FROM ledger_entries CROSS JOIN ledger_outbox LIMIT 0"
    : "SELECT 1 FROM projection_inbox CROSS JOIN daily_totals LIMIT 0");

if (mode == "ledger") Ledger.Map(app, db, auth);
else Consolidation.Map(app, db, auth);

await app.RunAsync();
return 0;

static void ConfigureLogging(ILoggingBuilder logging)
{
    logging.ClearProviders().AddJsonConsole();
    logging.SetMinimumLevel(
        Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("LOG_LEVEL"), true, out var level)
            ? level : LogLevel.Information);
}

file sealed class RelayWorker(NpgsqlDataSource db, ILogger<RelayWorker> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Relay.Run(db, log, stoppingToken);
}
