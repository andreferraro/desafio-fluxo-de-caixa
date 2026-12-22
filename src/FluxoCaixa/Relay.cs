using System.Net;
using System.Security.Cryptography.X509Certificates;
using Npgsql;

namespace FluxoCaixa;

internal static class Relay
{
    internal const int LeaseMs = 15_000;
    private sealed record Work(CashEvent Event, int Attempts);

    internal static int RetryDelay(int attempt, double jitter)
    {
        var exponential = 500 * (1 << Math.Clamp(attempt - 1, 0, 6));
        return Math.Min(30_000, (int)(exponential * (0.8 + 0.4 * jitter)));
    }

    internal static async Task Run(NpgsqlDataSource db, ILogger log, CancellationToken ct)
    {
        var uri = new Uri(new Uri(Env.Require("CONSOLIDATOR_URL")), "/internal/v1/entries");
        if (uri.Scheme != "https") throw new InvalidOperationException("Use HTTPS no relay.");
        using var cert = Security.ReadPfx("CLIENT_CERT");
        var caPath = Environment.GetEnvironmentVariable("MTLS_CA_PATH");
        if (Security.IsLocal() && caPath is null) throw new InvalidOperationException("Defina MTLS_CA_PATH.");
        using var ca = caPath is not null ? X509CertificateLoader.LoadCertificateFromFile(caPath) : null;
        var poll = Env.Int("POLL_MS", 250, 50, 10_000);
        var size = Env.Int("BATCH_SIZE", 8, 1, 32);
        using var http = new HttpClient(Security.RelayHandler(cert, ca))
        {
            Timeout = TimeSpan.FromMilliseconds(1500)
        };

        async Task<string> Send(CashEvent ev, CancellationToken cancel)
        {
            using var response = await http.PostAsJsonAsync(uri, ev, cancel);
            return response.StatusCode == HttpStatusCode.NoContent ? "DELIVERED" : "HTTP_" + (int)response.StatusCode;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var outcomes = await RunBatch(db, Send, size, ct);
                    if (outcomes.Length > 0)
                    {
                        var counts = outcomes.GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
                        log.LogInformation("relay_batch claimed={Claimed} outcomes={Outcomes}", outcomes.Length,
                            System.Text.Json.JsonSerializer.Serialize(counts));
                    }
                    if (outcomes.Length < size || outcomes.Any(x => x != "DELIVERED"))
                        await Task.Delay(poll, ct);
                }
                catch (NpgsqlException e)
                {
                    log.LogError("relay_cycle_failed code={Code}", e.SqlState);
                    await Task.Delay(1000, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal static async Task<string[]> RunBatch(NpgsqlDataSource db,
        Func<CashEvent, CancellationToken, Task<string>> send, int size, CancellationToken ct)
    {
        var token = Guid.NewGuid();
        var items = await Lease(db, token, size, ct);
        return await Task.WhenAll(items.Select(async item =>
        {
            string status;
            try { status = await send(item.Event, ct); }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                status = "UNREACHABLE";
            }

            var delivered = status == "DELIVERED";
            await using var update = db.CreateCommand(delivered
                ? "UPDATE ledger_outbox SET delivered_at = now(), lease_token = NULL "
                    + "WHERE entry_id = $1 AND lease_token = $2 AND delivered_at IS NULL"
                : "UPDATE ledger_outbox SET next_attempt_at = now() + ($3 * interval '1 millisecond'), lease_token = NULL "
                    + "WHERE entry_id = $1 AND lease_token = $2 AND delivered_at IS NULL");
            update.Parameters.AddWithValue(item.Event.EventId);
            update.Parameters.AddWithValue(token);
            if (!delivered) update.Parameters.AddWithValue(RetryDelay(item.Attempts, Random.Shared.NextDouble()));
            return await update.ExecuteNonQueryAsync(ct) == 1 ? status : "LEASE_EXPIRED";
        }));
    }

    private static async Task<List<Work>> Lease(NpgsqlDataSource db, Guid token, int size, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            WITH selected AS (
                SELECT entry_id FROM ledger_outbox WHERE delivered_at IS NULL AND next_attempt_at <= now()
                ORDER BY next_attempt_at, entry_id LIMIT $1 FOR UPDATE SKIP LOCKED
            ), claimed AS (
                UPDATE ledger_outbox o SET next_attempt_at = now() + ($3 * interval '1 millisecond'),
                    lease_token = $2, attempts = o.attempts + 1 FROM selected s WHERE o.entry_id = s.entry_id
                RETURNING o.entry_id, o.attempts
            )
            SELECT e.id, e.merchant_id, to_char(e.business_date, 'YYYY-MM-DD'), e.direction,
                   e.amount_minor::text, c.attempts FROM claimed c JOIN ledger_entries e ON e.id = c.entry_id
            """);
        cmd.Parameters.AddWithValue(size);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(LeaseMs);
        var items = new List<Work>();
        await using var data = await cmd.ExecuteReaderAsync(ct);
        while (await data.ReadAsync(ct))
            items.Add(new Work(new CashEvent(data.GetGuid(0), data.GetString(1), data.GetString(2),
                data.GetString(3), data.GetString(4), 1), data.GetInt32(5)));
        return items;
    }
}
