using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.IdentityModel.Tokens;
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
    private const string issuer = "https://identity.test";
    private const string audience = "fluxo-caixa";
    private const string scopes = "entries:read entries:write balances:read";
    private static readonly byte[] signingKey = RandomNumberGenerator.GetBytes(64);
    private static readonly string token = Token(merchant);
    private static readonly string other = Token("outra-loja");
    private readonly Lazy<TestTls> tls = new(() => new TestTls());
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
        if (tls.IsValueCreated) tls.Value.Dispose();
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
        var internalPort = OtherPort(port);
        var origin = $"http://127.0.0.1:{port}";
        using var process = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), port, internalPort);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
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

            await Exec(consolidator, "ALTER TABLE projection_inbox RENAME COLUMN amount_minor TO amount_minor_test_hidden");
            try
            {
                using var oldSchema = await http.GetAsync(origin + "/readyz");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, oldSchema.StatusCode);
                using var error = JsonDocument.Parse(await oldSchema.Content.ReadAsStringAsync());
                Assert.Equal("STORAGE_UNAVAILABLE", error.RootElement.GetProperty("code").GetString());
            }
            finally { await Exec(consolidator, "ALTER TABLE projection_inbox RENAME COLUMN amount_minor_test_hidden TO amount_minor"); }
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

            using var privateHttp = tls.Value.CreateClient(tls.Value.ClientCertificate);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://localhost:{internalPort}/internal/v1/entries");
            request.Content = new StringContent($$"""
                {"eventId":"{{Guid.NewGuid()}}","merchantId":"loja-demo","businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"1","version":"1"}
                """, System.Text.Encoding.UTF8, "application/json");
            using var badVersion = await privateHttp.SendAsync(request);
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
        var internalPort = OtherPort(ledgerPort, consolidationPort);
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, internalPort);
        using var relay = Start("relay", Env.Require("LEDGER_TEST_DB"), null, internalPort);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, internalPort);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await Wait(async () => await Ready(http, ledgerUrl) && await Ready(http, consolidatedUrl));
            await Stop(reader, crash: true);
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
            var accepted = new HashSet<Guid> { await EntryId(one), await EntryId(two) };
            Assert.Equal(await EntryId(one), await EntryId(repeat));
            // Sustenta novas escritas simultâneas durante a queda, com IDs e valores conferidos.
            const int extra = 20;
            var extraWrites = await Task.WhenAll(Enumerable.Range(0, extra).Select(async i =>
            {
                using var result = await Post(http, ledgerUrl, Guid.NewGuid().ToString("D"),
                    i % 2 == 0 ? "CREDIT" : "DEBIT", i % 2 == 0 ? "50" : "25");
                Assert.Equal(HttpStatusCode.Created, result.StatusCode);
                return await EntryId(result);
            }));
            foreach (var id in extraWrites) Assert.True(accepted.Add(id));
            Assert.Equal(22, accepted.Count);
            Assert.Equal(22L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
            Assert.Equal(accepted.Order().ToArray(), (await Ids(ledger, "SELECT id FROM ledger_entries")).Order().ToArray());
            Assert.Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
            await Wait(async () => await Scalar<int>(ledger, "SELECT COALESCE(max(attempts), 0) FROM ledger_outbox") > 0);

            using var restored = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, internalPort);
            try
            {
                await Wait(async () =>
                {
                    using var response = await http.GetAsync(consolidatedUrl + $"/v1/merchants/{merchant}/daily-balances/{businessDay}");
                    if (!response.IsSuccessStatusCode) return false;
                    using var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var body = report.RootElement;
                    return body.GetProperty("closingBalanceMinor").GetString() == "1075" &&
                           body.GetProperty("entryCount").GetString() == "22" &&
                           body.GetProperty("creditsMinor").GetString() == "1500" &&
                           body.GetProperty("debitsMinor").GetString() == "425";
                });
                await Wait(async () => await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL") == 0);
                Assert.Equal(accepted.Order().ToArray(), (await Ids(consolidator, "SELECT event_id FROM projection_inbox")).Order().ToArray());
                Assert.Equal(22L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NOT NULL"));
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
        var internalPort = OtherPort(ledgerPort, consolidatedPort);
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, internalPort);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidatedPort, internalPort);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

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

            await Consolidation.Project(consolidator, own[0], merchant, day, "CREDIT", 700, ct);
            await Consolidation.Project(consolidator, own[1], merchant, day, "DEBIT", 250, ct);
            await Consolidation.Project(consolidator, otherEntry.Entry.Id, "outra-loja", day, "CREDIT", 900, ct);
            using var balance = await Get(balanceUrl, token);
            Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
            using var ownBalance = JsonDocument.Parse(await balance.Content.ReadAsStringAsync());
            Assert.Equal("450", ownBalance.RootElement.GetProperty("closingBalanceMinor").GetString());
            using var otherBalance = await Get(consolidatedUrl + $"/v1/merchants/outra-loja/daily-balances/{businessDay}", other);
            Assert.Equal(HttpStatusCode.OK, otherBalance.StatusCode);
            using var otherReport = JsonDocument.Parse(await otherBalance.Content.ReadAsStringAsync());
            Assert.Equal("900", otherReport.RootElement.GetProperty("closingBalanceMinor").GetString());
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


    [Fact(DisplayName = "Chave idempotente distingue lojistas e rejeita mudança de data, valor ou direção")]
    public async Task IdempotenciaPorLojistaEConteudo()
    {
        var key = Guid.NewGuid();
        var first = await Add("CREDIT", 300, key);
        var second = await Ledger.Record(ledger, "outra-loja", key, day, "CREDIT", 300, ct);
        Assert.NotEqual(first.Entry.Id, second.Entry.Id);
        Assert.False(second.Replay);
        Assert.Equal(first.Entry.Id, (await Add("CREDIT", 300, key)).Entry.Id);

        foreach (var attempt in new Func<Task>[]
        {
            () => Add("CREDIT", 301, key),
            () => Add("DEBIT", 300, key),
            () => Ledger.Record(ledger, merchant, key, day.AddDays(1), "CREDIT", 300, ct)
        })
            Assert.Equal(409, (await Assert.ThrowsAsync<RequestError>(attempt)).Status);
        Assert.Equal(2L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
        Assert.Equal(2L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
    }

    [Fact(DisplayName = "Evento repetido com conteúdo diferente é rejeitado, inclusive concorrente")]
    public async Task ConflitoNaInbox()
    {
        var id = Guid.NewGuid();
        await Consolidation.Project(consolidator, id, merchant, day, "CREDIT", 1200, ct);
        await Consolidation.Project(consolidator, id, merchant, day, "CREDIT", 1200, ct);
        foreach (var attempt in new Func<Task>[]
        {
            () => Consolidation.Project(consolidator, id, merchant, day, "CREDIT", 1201, ct),
            () => Consolidation.Project(consolidator, id, merchant, day, "DEBIT", 1200, ct),
            () => Consolidation.Project(consolidator, id, merchant, day.AddDays(1), "CREDIT", 1200, ct),
            () => Consolidation.Project(consolidator, id, "outra-loja", day, "CREDIT", 1200, ct)
        })
            Assert.Equal(409, (await Assert.ThrowsAsync<RequestError>(attempt)).Status);

        var concurrentId = Guid.NewGuid();
        async Task<(int Status, long Amount)> Concurrent(long amount)
        {
            try
            {
                await Consolidation.Project(consolidator, concurrentId, merchant, day, "CREDIT", amount, ct);
                return (204, amount);
            }
            catch (RequestError e) { return (e.Status, amount); }
        }
        var outcomes = await Task.WhenAll(Concurrent(200), Concurrent(300));
        var accepted = Assert.Single(outcomes, x => x.Status == 204);
        Assert.Single(outcomes, x => x.Status == 409);
        Assert.Equal(2L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
        Assert.Equal(2L, await Scalar<long>(consolidator, "SELECT sum(entry_count)::bigint FROM daily_totals"));
        Assert.Equal((1200 + accepted.Amount).ToString(CultureInfo.InvariantCulture),
            await Scalar<string>(consolidator, "SELECT sum(credit_minor)::text FROM daily_totals"));
        Assert.Equal("0", await Scalar<string>(consolidator, "SELECT sum(debit_minor)::text FROM daily_totals"));
        Assert.Equal(1L, await Scalar<long>(consolidator, "SELECT count(*) FROM daily_totals"));
    }

    [Fact(DisplayName = "Confirmação atrasada não altera reserva assumida por outro relay")]
    public async Task ConfirmacaoDeReservaExpirada()
    {
        var entry = await Add("CREDIT", 250);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Relay.RunBatch(ledger, async (ev, cancel) =>
        {
            claimed.TrySetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
            return await Deliver(ev, cancel);
        }, 1, ct);
        try
        {
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at=now() WHERE entry_id=$1", entry.Entry.Id);
            Assert.Equal("DELIVERED", (await Relay.RunBatch(ledger, Deliver, 1, ct)).Single());
        }
        finally { resume.TrySetResult(); }
        Assert.Equal("LEASE_EXPIRED", (await slow).Single());
        Assert.Equal(1L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
        Assert.Equal("250", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
        Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NOT NULL"));
    }

    [Fact(DisplayName = "Destino rejeita evento sem perder pendência; reprocessamento conclui")]
    public async Task RespostaNaoConfirmadaPreservaOutbox()
    {
        await Add("DEBIT", 125);
        Assert.Equal("HTTP_503", (await Relay.RunBatch(ledger, (_, _) => Task.FromResult("HTTP_503"), 1, ct)).Single());
        Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL AND attempts=1 AND lease_token IS NULL"));
        Assert.Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
        await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at=now() WHERE delivered_at IS NULL");
        Assert.Equal("DELIVERED", (await Relay.RunBatch(ledger, Deliver, 1, ct)).Single());
        Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NOT NULL AND attempts=2"));
        Assert.Equal("125", await Scalar<string>(consolidator, "SELECT debit_minor::text FROM daily_totals"));
    }

    [Fact(DisplayName = "JWT rejeita assinatura, emissor, audiência, expiração, tipo, escopo e lojista inválidos")]
    public async Task ValidacaoJwtEAutorizacao()
    {
        var ledgerPort = Port();
        var consolidationPort = OtherPort(ledgerPort);
        var privatePort = OtherPort(ledgerPort, consolidationPort);
        var ledgerOrigin = $"http://127.0.0.1:{ledgerPort}";
        var consolidatorOrigin = $"http://127.0.0.1:{consolidationPort}";
        var entries = ledgerOrigin + $"/v1/merchants/{merchant}/entries";
        var balances = consolidatorOrigin + $"/v1/merchants/{merchant}/daily-balances/{businessDay}";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, privatePort);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, privatePort);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        async Task<HttpStatusCode> Request(HttpMethod method, string url, string? bearer)
        {
            using var req = new HttpRequestMessage(method, url);
            if (bearer is not null) req.Headers.Authorization = new("Bearer", bearer);
            if (method == HttpMethod.Post)
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
                req.Content = JsonContent.Create(new EntryInput(businessDay, "CREDIT", "100"));
            }
            using var res = await http.SendAsync(req);
            return res.StatusCode;
        }

        try
        {
            await Wait(async () => await Ready(http, ledgerOrigin) && await Ready(http, consolidatorOrigin));
            foreach (var invalid in new string?[]
            {
                null,
                "invalid",
                Token(merchant, wrongKey: true),
                Token(merchant, tokenIssuer: "https://other-issuer.test"),
                Token(merchant, tokenAudience: "other-audience"),
                Token(merchant, expires: DateTime.UtcNow.AddMinutes(-10)),
                Token(merchant, notBefore: DateTime.UtcNow.AddMinutes(10)),
                Token(merchant, algorithm: SecurityAlgorithms.HmacSha512),
                Token(merchant, unsigned: true),
                Token(merchant, tokenUse: "id"),
                Token(merchant, tokenUse: null)
            })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await Request(HttpMethod.Post, entries, invalid));
                Assert.Equal(HttpStatusCode.Unauthorized, await Request(HttpMethod.Get, balances, invalid));
            }

            foreach (var forbidden in new[] { Token(merchant, scope: "entries:read"), Token(merchant, scope: null), other, Token(null) })
                Assert.Equal(HttpStatusCode.Forbidden, await Request(HttpMethod.Post, entries, forbidden));

            Assert.Equal(HttpStatusCode.Forbidden, await Request(HttpMethod.Get, entries + $"?date={businessDay}", Token(merchant, scope: "entries:write")));
            Assert.Equal(HttpStatusCode.Forbidden, await Request(HttpMethod.Get, balances, Token(merchant, scope: "entries:read")));
            Assert.Equal(HttpStatusCode.Forbidden, await Request(HttpMethod.Get, balances, other));

            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
            Assert.Equal(HttpStatusCode.Created, await Request(HttpMethod.Post, entries, Token(merchant, scope: "entries:write")));
            Assert.Equal(HttpStatusCode.OK, await Request(HttpMethod.Get, entries + $"?date={businessDay}", Token(merchant, scope: "entries:read")));
            Assert.Equal(HttpStatusCode.OK, await Request(HttpMethod.Get, balances, Token(merchant, scope: "balances:read")));
            Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
        }
        finally { await Task.WhenAll(Stop(writer), Stop(reader)); }
    }

    [Fact(DisplayName = "mTLS exige certificado da identidade relay; HTTP público não pode ingerir eventos")]
    public async Task IdentidadeDaIntegracaoInterna()
    {
        var port = Port();
        var privatePort = OtherPort(port);
        var publicOrigin = $"http://127.0.0.1:{port}";
        var privateOrigin = $"https://localhost:{privatePort}/internal/v1/entries";
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), port, privatePort);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        var id = Guid.NewGuid();
        var ev = new CashEvent(id, merchant, businessDay, "CREDIT", "550", 1);
        try
        {
            await Wait(() => Ready(http, publicOrigin));
            using (var forged = new HttpRequestMessage(HttpMethod.Post, publicOrigin + "/internal/v1/entries"))
            {
                forged.Headers.Add("X-Amzn-Mtls-Clientcert-Subject", "CN=relay");
                forged.Content = JsonContent.Create(ev);
                using var publicResponse = await http.SendAsync(forged);
                Assert.Equal(HttpStatusCode.Forbidden, publicResponse.StatusCode);
            }

            using (var noClient = tls.Value.CreateClient(null))
                await Assert.ThrowsAsync<HttpRequestException>(() => noClient.PostAsJsonAsync(privateOrigin, ev));
            using (var otherClient = tls.Value.CreateClient(tls.Value.OtherCertificate))
                await Assert.ThrowsAsync<HttpRequestException>(() => otherClient.PostAsJsonAsync(privateOrigin, ev));
            using (var untrusted = tls.Value.CreateClient(tls.Value.UntrustedCertificate))
                await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.PostAsJsonAsync(privateOrigin, ev));
            using (var expired = tls.Value.CreateClient(tls.Value.ExpiredCertificate))
                await Assert.ThrowsAsync<HttpRequestException>(() => expired.PostAsJsonAsync(privateOrigin, ev));
            Assert.Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));

            using var valid = tls.Value.CreateClient(tls.Value.ClientCertificate);
            using var accepted = await valid.PostAsJsonAsync(privateOrigin, ev);
            Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
            using var repeated = await valid.PostAsJsonAsync(privateOrigin, ev);
            Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
            using var conflict = await valid.PostAsJsonAsync(privateOrigin, ev with { AmountMinor = "551" });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal(1L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
            Assert.Equal("550", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
        }
        finally { await Stop(reader); }
    }


    [Fact(DisplayName = "Relay real recusa servidor com CA ou nome incorreto e preserva evento")]
    public async Task RelayVerificaIdentidadeDoServidor()
    {
        var publicPort = Port();
        var privatePort = OtherPort(publicPort);
        var origin = $"http://127.0.0.1:{publicPort}";
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), publicPort, privatePort);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        try
        {
            await Wait(() => Ready(http, origin));
            var accepted = await Add("CREDIT", 650);

            async Task AssertRejected(string? ca, string? url)
            {
                var attempts = await Scalar<int>(ledger, "SELECT attempts FROM ledger_outbox WHERE delivered_at IS NULL");
                using var relay = Start("relay", Env.Require("LEDGER_TEST_DB"), null, privatePort, ca, url);
                try
                {
                    await Wait(async () => await Scalar<long>(ledger,
                        "SELECT count(*) FROM ledger_outbox WHERE attempts > $1 AND lease_token IS NULL AND delivered_at IS NULL", attempts) == 1);
                }
                finally { await Stop(relay); }
                Assert.Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
                Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL"));
                await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at=now() WHERE delivered_at IS NULL");
            }

            await AssertRejected(tls.Value.UntrustedCaPath, null);
            // O certificado do servidor tem SAN localhost, não 127.0.0.1.
            await AssertRejected(null, $"https://127.0.0.1:{privatePort}");

            using var valid = Start("relay", Env.Require("LEDGER_TEST_DB"), null, privatePort);
            try
            {
                await Wait(async () => await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NOT NULL") == 1);
                Assert.Equal(accepted.Entry.Id, await Scalar<Guid>(consolidator, "SELECT event_id FROM projection_inbox"));
                Assert.Equal("650", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
            }
            finally { await Stop(valid); }
        }
        finally { await Stop(reader); }
    }

    [Fact(DisplayName = "Contrato HTTP rejeita JSON inesperado, chave, filtros e valores inválidos sem escrita")]
    public async Task ValidacaoDeEntradaHttp()
    {
        var port = Port();
        var origin = $"http://127.0.0.1:{port}";
        var entries = origin + $"/v1/merchants/{merchant}/entries";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), port, OtherPort(port));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            await Wait(() => Ready(http, origin));
            var valid = """{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"100"}""";
            foreach (var invalid in new[]
            {
                "{",
                """{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":100}""",
                """{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"0"}""",
                """{"businessDate":"2026-02-30","direction":"CREDIT","amountMinor":"100"}""",
                """{"businessDate":"2026-12-01","direction":"INVALID","amountMinor":"100"}""",
                """{"businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"100","extra":true}""",
                """{"businessDate":"2026-12-01","Direction":"CREDIT","amountMinor":"100"}""",
                """{"businessDate":"2026-12-01","direction":"DEBIT","direction":"CREDIT","amountMinor":"100"}"""
            })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, entries);
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
                request.Content = new StringContent(invalid, System.Text.Encoding.UTF8, "application/json");
                using var res = await http.SendAsync(request);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }

            foreach (var invalidKey in new string?[] { null, "not-a-uuid", Guid.NewGuid().ToString("N") })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, entries);
                if (invalidKey is not null) request.Headers.Add("Idempotency-Key", invalidKey);
                request.Content = new StringContent(valid, System.Text.Encoding.UTF8, "application/json");
                using var res = await http.SendAsync(request);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }

            foreach (var query in new[] {
                "", "?date=2026-02-30", $"?date={businessDay}&limit=0", $"?date={businessDay}&limit=101",
                $"?date={businessDay}&after=not-a-uuid", $"?date={businessDay}&unknown=x", $"?date={businessDay}&date={businessDay}"
            })
            {
                using var res = await http.GetAsync(entries + query);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
        }
        finally { await Stop(writer); }
    }


    [Fact(DisplayName = "Falha transitória de banco devolve 503 e permite repetir o lançamento sem duplicação")]
    public async Task LockNoBancoERepeticaoSegura()
    {
        var port = Port();
        var origin = $"http://127.0.0.1:{port}";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), port, OtherPort(port));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            await Wait(() => Ready(http, origin));
            var key = Guid.NewGuid().ToString("D");
            await using (var conn = await ledger.OpenConnectionAsync(ct))
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                await using var hold = new NpgsqlCommand("LOCK TABLE ledger_entries IN ACCESS EXCLUSIVE MODE", conn, tx);
                await hold.ExecuteNonQueryAsync(ct);
                using var blocked = await Post(http, origin, key, "CREDIT", "810");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
                using var error = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
                Assert.Equal("STORAGE_UNAVAILABLE", error.RootElement.GetProperty("code").GetString());
                await tx.RollbackAsync(ct);
            }
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
            Assert.Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
            using var retry = await Post(http, origin, key, "CREDIT", "810");
            Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
            Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
            Assert.Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
            using var unknown = await http.GetAsync(origin + "/unknown");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var notFound = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
            Assert.Equal("NOT_FOUND", notFound.RootElement.GetProperty("code").GetString());
        }
        finally { await Stop(writer); }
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

    private Process Start(string mode, string connection, int? port, int internalPort, string? caOverride = null,
        string? relayUrlOverride = null)
    {
        var sdk = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var appDll = typeof(EntryInput).Assembly.Location;
        var own = Path.Combine(AppContext.BaseDirectory, "FluxoCaixa.Tests");
        var info = new ProcessStartInfo(sdk) { UseShellExecute = false };
        foreach (var arg in new[] { "exec", "--runtimeconfig", own + ".runtimeconfig.json", "--depsfile",
            own + ".deps.json", appDll, mode }) info.ArgumentList.Add(arg);
        info.Environment["DATABASE_URL"] = connection;
        info.Environment["SECURITY_MODE"] = "local";
        info.Environment["LOG_LEVEL"] = "Warning";
        info.Environment["JWT_ISSUER"] = issuer;
        info.Environment["JWT_AUDIENCE"] = audience;
        info.Environment["JWT_SIGNING_KEY"] = Convert.ToBase64String(signingKey);
        info.Environment["INTERNAL_PORT"] = internalPort.ToString(CultureInfo.InvariantCulture);
        info.Environment["SERVER_CERT_PATH"] = tls.Value.ServerPath;
        info.Environment["SERVER_CERT_PASSWORD"] = TestTls.Password;
        info.Environment["CLIENT_CERT_PATH"] = tls.Value.ClientPath;
        info.Environment["CLIENT_CERT_PASSWORD"] = TestTls.Password;
        info.Environment["MTLS_CA_PATH"] = caOverride ?? tls.Value.CaPath;
        info.Environment["MTLS_CLIENT_ID"] = "relay";
        info.Environment["CONSOLIDATOR_URL"] = relayUrlOverride ?? $"https://localhost:{internalPort}";
        info.Environment["HOST"] = "127.0.0.1";
        if (port.HasValue) info.Environment["PORT"] = port.Value.ToString(CultureInfo.InvariantCulture);
        return Process.Start(info) ?? throw new InvalidOperationException($"Falha ao iniciar {mode}.");
    }

    private static async Task Stop(Process p, bool crash = false)
    {
        if (p.HasExited) return;
        // Finaliza normalmente para descarregar instrumentação de cobertura.
        // O teste de queda usa encerramento abrupto de propósito.
        if (!crash && !OperatingSystem.IsWindows())
        {
            using var signal = Process.Start(new ProcessStartInfo("kill", $"-TERM {p.Id}") { UseShellExecute = false });
            if (signal is not null)
            {
                await signal.WaitForExitAsync();
                try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); return; }
                catch (TimeoutException) { }
            }
        }
        if (!p.HasExited) p.Kill(true);
        await p.WaitForExitAsync();
    }

    private static int OtherPort(params int[] occupied)
    {
        int port;
        do { port = Port(); } while (occupied.Contains(port));
        return port;
    }

    private static async Task<Guid> EntryId(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<Guid[]> Ids(NpgsqlDataSource db, string sql)
    {
        await using var command = db.CreateCommand(sql);
        await using var result = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await result.ReadAsync(ct)) ids.Add(result.GetGuid(0));
        return ids.ToArray();
    }

    private static string Token(string? owner, string? scope = scopes, string? tokenUse = "access",
        string? tokenIssuer = null, string? tokenAudience = null, DateTime? expires = null, bool wrongKey = false,
        DateTime? notBefore = null, string algorithm = SecurityAlgorithms.HmacSha256, bool unsigned = false)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, owner ?? "unknown") };
        if (owner is not null) claims.Add(new Claim("merchant_id", owner));
        if (scope is not null) claims.Add(new Claim("scope", scope));
        if (tokenUse is not null) claims.Add(new Claim("token_use", tokenUse));
        var key = new SymmetricSecurityKey(wrongKey ? RandomNumberGenerator.GetBytes(32) : signingKey);
        var jwt = new JwtSecurityToken(tokenIssuer ?? issuer, tokenAudience ?? audience, claims,
            notBefore ?? DateTime.UtcNow.AddHours(-2), expires ?? DateTime.UtcNow.AddHours(1),
            unsigned ? null : new SigningCredentials(key, algorithm));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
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
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            try { if (await check()) return; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
            await Task.Delay(50);
        }
        throw new TimeoutException("Condição pendente após 30 s.");
    }
}
