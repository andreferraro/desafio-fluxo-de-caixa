using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluxoCaixa;
using Npgsql;
using Xunit;

namespace FluxoCaixa.Tests;

[Trait("Category", "Integration")]
public sealed class IntegrationTests : IAsyncLifetime
{
    private const string merchant = "loja-demo";
    private const string businessDay = "2026-12-01";
    private const string token = "teste-loja-token-2026";
    private const string other = "teste-outra-token-2026";
    private const string relayToken = "teste-relay-token-2026";
    private static readonly DateOnly day = new DateOnly(2026, 12, 1);
    private static readonly CancellationToken ct = CancellationToken.None;

    // xUnit executa em série os testes da mesma classe.
    private readonly NpgsqlDataSource ledger = TestDataSource("LEDGER_TEST_DB");
    private readonly NpgsqlDataSource consolidator = TestDataSource("CONSOLIDATOR_TEST_DB");

    public async Task InitializeAsync()
    {
        await Exec(ledger, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "ledger.sql")));
        await Exec(consolidator, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "consolidator.sql")));
        await Task.WhenAll(Exec(ledger, "TRUNCATE ledger_outbox, ledger_entries"),
            Exec(consolidator, "TRUNCATE projection_inbox, daily_totals"));
    }

    public async Task DisposeAsync()
    {
        await ledger.DisposeAsync();
        await consolidator.DisposeAsync();
    }

    private Task<(EntryView Entry, bool Replay)> Add(string direction, long amount, Guid? key = null)
        => Ledger.Record(ledger, merchant, key ?? Guid.NewGuid(), day, direction, amount, ct);

    private async Task<string> Deliver(CashEvent ev, CancellationToken cancel)
    {
        var (date, amount) = Contract.Entry(ev.BusinessDate, ev.Direction, ev.AmountMinor);
        await Consolidation.Project(consolidator, ev.EventId, ev.MerchantId, date, ev.Direction, amount, cancel);
        return "DELIVERED";
    }

    [Fact(DisplayName = "Rollback do registro e idempotência concorrente")]
    public async Task RegistroAtomicoEIdempotente()
    {
        await Exec(ledger, "ALTER TABLE ledger_outbox ADD CONSTRAINT reject_test CHECK (false) NOT VALID");
        try
        {
            Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => Add("CREDIT", 1000))).SqlState);
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
        }
        finally { await Exec(ledger, "ALTER TABLE ledger_outbox DROP CONSTRAINT reject_test"); }

        var key = Guid.NewGuid();
        var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Add("CREDIT", 1000, key)));
        Assert.Equal(1, writes.Count(x => !x.Replay));
        Assert.Single(writes.Select(x => x.Entry.Id).Distinct());
        Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
        Assert.Equal(409, (await Assert.ThrowsAsync<RequestError>(() => Add("DEBIT", 1000, key))).Status);
    }

    [Fact(DisplayName = "Inbox atômica e agregação exata sob concorrência")]
    public async Task InboxAtomicaComSomaExata()
    {
        var eventId = Guid.NewGuid();
        var amount = 999_999_999_999_999L;
        Task Apply(Guid id) => Consolidation.Project(consolidator, id, merchant, day, "CREDIT", amount, ct);
        await Exec(consolidator, "ALTER TABLE daily_totals ADD CONSTRAINT reject_test CHECK (false) NOT VALID");
        try
        {
            Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => Apply(eventId))).SqlState);
            Assert.Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
        }
        finally { await Exec(consolidator, "ALTER TABLE daily_totals DROP CONSTRAINT reject_test"); }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Apply(eventId)));
        await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => Apply(Guid.NewGuid())));
        Assert.Equal(10L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Assert.Equal("9999999999999990", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
    }

    [Fact(DisplayName = "Resposta perdida após commit mantém o efeito único")]
    public async Task RespostaPerdidaMantemEfeitoUnico()
    {
        await Add("CREDIT", 699);
        var failed = await Relay.RunBatch(ledger, async (ev, cancel) =>
        {
            await Deliver(ev, cancel);
            throw new HttpRequestException("Resposta perdida.");
        }, 8, ct);
        Assert.Equal("UNREACHABLE", failed.Single());
        Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL"));
        await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at = now()");
        Assert.Equal("DELIVERED", (await Relay.RunBatch(ledger, Deliver, 8, ct)).Single());
        Assert.Equal(1L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Assert.Equal("699", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
    }

    [Fact(DisplayName = "Reservas concorrentes e retomada do evento")]
    public async Task ReservaConcorrenteERetomada()
    {
        for (var i = 0; i < 8; i++) await Add("CREDIT", 1);
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
        async Task<string> Collect(CashEvent ev, CancellationToken cancel)
        {
            Assert.True(calls.TryAdd(ev.EventId, 0));
            return await Deliver(ev, cancel);
        }
        var batches = await Task.WhenAll(Relay.RunBatch(ledger, Collect, 4, ct), Relay.RunBatch(ledger, Collect, 4, ct));
        Assert.Equal(8, batches.SelectMany(x => x).Count(x => x == "DELIVERED"));
        await Add("CREDIT", 1);
        await Exec(ledger, """
            UPDATE ledger_outbox SET lease_token = gen_random_uuid(), next_attempt_at = now() + interval '15 seconds'
            WHERE delivered_at IS NULL
            """);
        Assert.Empty(await Relay.RunBatch(ledger, Collect, 8, ct));
        await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at = now() WHERE delivered_at IS NULL");
        Assert.Equal("DELIVERED", (await Relay.RunBatch(ledger, Collect, 8, ct)).Single());
    }

    [Fact(DisplayName = "Projeção restaurada converge após reenvio")]
    public async Task RestauracaoDaProjecao()
    {
        var first = await Add("CREDIT", 1000);
        await Relay.RunBatch(ledger, Deliver, 8, ct);
        var second = await Add("DEBIT", 175);
        await Relay.RunBatch(ledger, Deliver, 8, ct);
        // Repõe o estado da projeção logo após o primeiro lançamento.
        await Exec(consolidator, "DELETE FROM projection_inbox WHERE event_id = $1", second.Entry.Id);
        await Exec(consolidator, "UPDATE daily_totals SET debit_minor = 0, entry_count = 1");
        Assert.Equal(first.Entry.Id, await Scalar<Guid>(consolidator, "SELECT event_id FROM projection_inbox"));
        Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL"));

        await Exec(ledger, """
            UPDATE ledger_outbox
            SET delivered_at = NULL, lease_token = NULL, next_attempt_at = now()
            WHERE delivered_at IS NOT NULL
            """);
        Assert.Equal(2, (await Relay.RunBatch(ledger, Deliver, 8, ct)).Count(x => x == "DELIVERED"));
        Assert.Equal(2L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox WHERE event_id IN ($1, $2)",
            first.Entry.Id, second.Entry.Id));
        Assert.Equal(2L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Assert.Equal("825", await Scalar<string>(consolidator, "SELECT (credit_minor - debit_minor)::text FROM daily_totals"));
    }

    [Fact(DisplayName = "Saldo vazio, débito e lançamento retroativo no relatório HTTP")]
    public async Task SaldoRetroativo()
    {
        var port = Port();
        var origin = $"http://127.0.0.1:{port}";
        using var process = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), port, origin);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await Wait(() => Ready(http, origin));
            await Exec(consolidator, "ALTER TABLE daily_totals RENAME TO daily_totals_test_hidden");
            try
            {
                using var unavailable = await http.GetAsync(origin + "/readyz");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
                using var error = JsonDocument.Parse(await unavailable.Content.ReadAsStringAsync());
                Assert.Equal("STORAGE_UNAVAILABLE", error.RootElement.GetProperty("code").GetString());
            }
            finally { await Exec(consolidator, "ALTER TABLE daily_totals_test_hidden RENAME TO daily_totals"); }
            Assert.True(await Ready(http, origin));

            async Task<JsonElement> Balance(string date)
            {
                using var res = await http.GetAsync(origin + $"/v1/merchants/{merchant}/daily-balances/{date}");
                res.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return json.RootElement.Clone();
            }

            var empty = await Balance("2026-11-30");
            Assert.Equal("0", empty.GetProperty("closingBalanceMinor").GetString());
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("lastProjectedAt").ValueKind);
            await Consolidation.Project(consolidator, Guid.NewGuid(), merchant, day.AddDays(1), "DEBIT", 300, ct);
            Assert.Equal("-300", (await Balance("2026-12-02")).GetProperty("closingBalanceMinor").GetString());
            await Consolidation.Project(consolidator, Guid.NewGuid(), merchant, day, "CREDIT", 1000, ct);
            var adjusted = await Balance("2026-12-02");
            Assert.Equal("1000", adjusted.GetProperty("openingBalanceMinor").GetString());
            Assert.Equal("700", adjusted.GetProperty("closingBalanceMinor").GetString());
            var carried = await Balance("2026-12-03");
            Assert.Equal("0", carried.GetProperty("entryCount").GetString());
            Assert.Equal("700", carried.GetProperty("closingBalanceMinor").GetString());

            using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/internal/v1/entries");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relayToken);
            request.Content = new StringContent($$"""
                {"eventId":"{{Guid.NewGuid()}}","merchantId":"loja-demo","businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"1","version":"1"}
                """, System.Text.Encoding.UTF8, "application/json");
            using var badVersion = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, badVersion.StatusCode);
        }
        finally { await Stop(process); }
    }

    [Fact(DisplayName = "Queda do processo de Consolidado com escrita e recuperação por HTTP")]
    public async Task QuedaERecuperacao()
    {
        var ledgerPort = Port();
        var consolidationPort = Port();
        while (consolidationPort == ledgerPort) consolidationPort = Port();
        var ledgerUrl = $"http://127.0.0.1:{ledgerPort}";
        var consolidatedUrl = $"http://127.0.0.1:{consolidationPort}";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, consolidatedUrl);
        using var relay = Start("relay", Env.Require("LEDGER_TEST_DB"), null, consolidatedUrl);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, consolidatedUrl);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await Wait(async () => await Ready(http, ledgerUrl) && await Ready(http, consolidatedUrl));
            await Stop(reader);
            await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(consolidatedUrl + "/readyz"));
            Assert.True(await Ready(http, ledgerUrl));
            using (var invalid = new HttpRequestMessage(HttpMethod.Post, ledgerUrl + $"/v1/merchants/{merchant}/entries"))
            {
                invalid.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                invalid.Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain");
                using var unsupported = await http.SendAsync(invalid);
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
            }
            using (var oversized = new HttpRequestMessage(HttpMethod.Post, ledgerUrl + $"/v1/merchants/{merchant}/entries"))
            {
                oversized.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                oversized.Content = new StringContent(new string(' ', 16_385), System.Text.Encoding.UTF8, "application/json");
                using var tooLarge = await http.SendAsync(oversized);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
            }
            using (var invalidCharset = new HttpRequestMessage(HttpMethod.Post, ledgerUrl + $"/v1/merchants/{merchant}/entries"))
            {
                invalidCharset.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
                invalidCharset.Content = new StringContent("""{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"1"}""", System.Text.Encoding.UTF8, "application/json");
                invalidCharset.Content.Headers.ContentType!.CharSet = "made-up";
                using var unsupported = await http.SendAsync(invalidCharset);
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
            }
            const string key = "9bea7d4f-50e9-4949-ad25-0c5e04d467c8";
            using var one = await Post(http, ledgerUrl, key.ToUpperInvariant(), "CREDIT", "1000");
            Assert.Equal(HttpStatusCode.Created, one.StatusCode);
            using var repeat = await Post(http, ledgerUrl, key, "CREDIT", "1000");
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            using var two = await Post(http, ledgerUrl, Guid.NewGuid().ToString("D"), "DEBIT", "175");
            Assert.Equal(HttpStatusCode.Created, two.StatusCode);
            await Wait(async () => await Scalar<int>(ledger, "SELECT COALESCE(min(attempts), 0) FROM ledger_outbox") > 0);

            using var restored = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, consolidatedUrl);
            try
            {
                await Wait(async () =>
                {
                    using var response = await http.GetAsync(consolidatedUrl + $"/v1/merchants/{merchant}/daily-balances/{businessDay}");
                    if (!response.IsSuccessStatusCode) return false;
                    using var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var body = report.RootElement;
                    return body.GetProperty("closingBalanceMinor").GetString() == "825" &&
                           body.GetProperty("entryCount").GetString() == "2";
                });
                await Wait(async () => await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL") == 0);
                Assert.Equal(2L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
            }
            finally { await Stop(restored); }
        }
        finally { await Task.WhenAll(Stop(writer), Stop(relay), Stop(reader)); }
    }

    [Fact(DisplayName = "Listagem por data e lojista, paginação e métricas HTTP")]
    public async Task ContratoDeConsulta()
    {
        var ledgerPort = Port();
        var consolidatedPort = Port();
        while (consolidatedPort == ledgerPort) consolidatedPort = Port();
        var ledgerUrl = $"http://127.0.0.1:{ledgerPort}";
        var consolidatedUrl = $"http://127.0.0.1:{consolidatedPort}";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, consolidatedUrl);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidatedPort, consolidatedUrl);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        async Task<HttpResponseMessage> Get(string url, string? credential)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (credential is not null) request.Headers.Authorization = new("Bearer", credential);
            return await http.SendAsync(request);
        }

        async Task<JsonElement> Page(string url, string credential)
        {
            using var response = await Get(url, credential);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.Clone();
        }

        static Guid Item(JsonElement page, string owner)
        {
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(owner, item.GetProperty("merchantId").GetString());
            Assert.Equal(businessDay, item.GetProperty("businessDate").GetString());
            return item.GetProperty("id").GetGuid();
        }

        try
        {
            await Wait(async () => await Ready(http, ledgerUrl) && await Ready(http, consolidatedUrl));
            var own = new[]
            {
                (await Add("CREDIT", 700)).Entry.Id,
                (await Add("DEBIT", 250)).Entry.Id
            };
            var otherEntry = await Ledger.Record(ledger, "outra-loja", Guid.NewGuid(), day, "CREDIT", 900, ct);
            await Ledger.Record(ledger, merchant, Guid.NewGuid(), day.AddDays(1), "CREDIT", 300, ct);

            var ownUrl = ledgerUrl + $"/v1/merchants/{merchant}/entries?date={businessDay}&limit=1";
            var balanceUrl = consolidatedUrl + $"/v1/merchants/{merchant}/daily-balances/{businessDay}";
            foreach (var url in new[] { ownUrl, balanceUrl })
            {
                using var missing = await Get(url, null);
                Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
                using var crossTenant = await Get(url, other);
                Assert.Equal(HttpStatusCode.Forbidden, crossTenant.StatusCode);
            }

            var first = await Page(ownUrl, token);
            var firstId = Item(first, merchant);
            Assert.Equal(firstId, first.GetProperty("nextAfter").GetGuid());
            var second = await Page(ownUrl + $"&after={firstId:D}", token);
            Assert.True(own.ToHashSet().SetEquals([firstId, Item(second, merchant)]));
            Assert.Equal(JsonValueKind.Null, second.GetProperty("nextAfter").ValueKind);

            var otherPage = await Page(ledgerUrl + $"/v1/merchants/outra-loja/entries?date={businessDay}", other);
            Assert.Equal(otherEntry.Entry.Id, Item(otherPage, "outra-loja"));
            Assert.Equal(JsonValueKind.Null, otherPage.GetProperty("nextAfter").ValueKind);

            using var balance = await Get(balanceUrl, token);
            Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
            using var metrics = await http.GetAsync(consolidatedUrl + "/metrics");
            Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
            var lines = (await metrics.Content.ReadAsStringAsync()).Split('\n');
            foreach (var metric in new[] { "http_requests_received_total", "http_request_duration_seconds_count" })
            {
                Assert.Contains(lines, line => line.StartsWith(metric + "{", StringComparison.Ordinal)
                    && line.Contains("code=\"200\"", StringComparison.Ordinal)
                    && line.Contains("method=\"GET\"", StringComparison.Ordinal)
                    && line.Contains("endpoint=\"/v1/merchants/{merchantId}/daily-balances/{date}\"", StringComparison.Ordinal));
            }
        }
        finally { await Task.WhenAll(Stop(writer), Stop(reader)); }
    }

    private static NpgsqlDataSource TestDataSource(string name)
    {
        var cs = new NpgsqlConnectionStringBuilder(Env.Require(name));
        if (cs.Database?.EndsWith("_test", StringComparison.Ordinal) is not true)
            throw new InvalidOperationException($"Use um banco descartável com nome terminado em _test para {name}.");
        return NpgsqlDataSource.Create(cs.ConnectionString);
    }

    private static async Task Exec(NpgsqlDataSource db, string sql, params object[] args)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var value in args) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(NpgsqlDataSource db, string sql, params object[] args)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var value in args) command.Parameters.AddWithValue(value);
        return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Consulta sem resultado."));
    }

    private static int Port()
    {
        var listener = TcpListener.Create(0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process Start(string mode, string connection, int? port, string consolidationUrl)
    {
        var sdk = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var appDll = typeof(EntryInput).Assembly.Location;
        var own = Path.Combine(AppContext.BaseDirectory, "FluxoCaixa.Tests");
        var info = new ProcessStartInfo(sdk) { UseShellExecute = false };
        foreach (var arg in new[] { "exec", "--runtimeconfig", own + ".runtimeconfig.json", "--depsfile",
            own + ".deps.json", appDll, mode }) info.ArgumentList.Add(arg);
        info.Environment["DATABASE_URL"] = connection;
        info.Environment["DEMO_AUTH"] = "1";
        info.Environment["LOG_LEVEL"] = "Warning";
        info.Environment["TOKEN_LOJA_DEMO"] = token;
        info.Environment["TOKEN_OUTRA_LOJA"] = other;
        info.Environment["RELAY_TOKEN"] = relayToken;
        info.Environment["CONSOLIDATOR_URL"] = consolidationUrl;
        info.Environment["HOST"] = "127.0.0.1";
        if (port.HasValue) info.Environment["PORT"] = port.Value.ToString(CultureInfo.InvariantCulture);
        return Process.Start(info) ?? throw new InvalidOperationException($"Falha ao iniciar {mode}.");
    }

    private static async Task Stop(Process p)
    {
        if (!p.HasExited) p.Kill(true);
        await p.WaitForExitAsync();
    }

    private static async Task<bool> Ready(HttpClient http, string url)
    {
        using var response = await http.GetAsync(url + "/readyz");
        return response.StatusCode == HttpStatusCode.OK;
    }

    private static async Task<HttpResponseMessage> Post(HttpClient http, string origin, string key, string direction, string amount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, origin + $"/v1/merchants/{merchant}/entries");
        request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(new EntryInput(businessDay, direction, amount));
        return await http.SendAsync(request);
    }

    private static async Task Wait(Func<Task<bool>> check)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            try { if (await check()) return; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException("Condição pendente após 10 s.");
    }
}
