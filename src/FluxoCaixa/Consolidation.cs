using Npgsql;

namespace FluxoCaixa;

internal static class Consolidation
{
    internal static void Map(WebApplication app, NpgsqlDataSource db, Security auth)
    {
        app.MapPost("/internal/v1/entries", async (HttpContext ctx, CancellationToken ct) =>
        {
            auth.Relay(ctx);
            var ev = await HttpSupport.Body<CashEvent>(ctx);
            if (ev.EventId == Guid.Empty || ev.Version != 1) throw RequestError.Invalid();
            Contract.Merchant(ev.MerchantId);
            var (date, amount) = Contract.Entry(ev.BusinessDate, ev.Direction, ev.AmountMinor);
            await Project(db, ev.EventId, ev.MerchantId, date, ev.Direction, amount, ct);
            return Results.NoContent();
        });

        app.MapGet("/v1/merchants/{merchantId}/daily-balances/{date}", async
            (HttpContext ctx, string merchantId, string date, CancellationToken ct) =>
        {
            auth.Merchant(ctx, Contract.Merchant(merchantId));
            var businessDate = Contract.Date(date);
            await using var cmd = db.CreateCommand("""
                SELECT COALESCE(SUM(credit_minor) FILTER (WHERE business_date = $2), 0)::text,
                       COALESCE(SUM(debit_minor) FILTER (WHERE business_date = $2), 0)::text,
                       COALESCE(SUM(credit_minor - debit_minor) FILTER (WHERE business_date = $2), 0)::text,
                       COALESCE(SUM(credit_minor - debit_minor) FILTER (WHERE business_date < $2), 0)::text,
                       COALESCE(SUM(credit_minor - debit_minor), 0)::text,
                       COALESCE(SUM(entry_count) FILTER (WHERE business_date = $2), 0)::text,
                       MAX(updated_at)
                FROM daily_totals WHERE merchant_id = $1 AND business_date <= $2
                """);
            cmd.Parameters.AddWithValue(merchantId);
            cmd.Parameters.AddWithValue(businessDate);
            await using var data = await cmd.ExecuteReaderAsync(ct);
            if (!await data.ReadAsync(ct)) throw new InvalidOperationException("Saldo ausente.");
            return Results.Json(new
            {
                merchantId, businessDate = date, currency = "BRL", consistency = "EVENTUAL",
                creditsMinor = data.GetString(0), debitsMinor = data.GetString(1), netMinor = data.GetString(2),
                openingBalanceMinor = data.GetString(3), closingBalanceMinor = data.GetString(4),
                entryCount = data.GetString(5), lastProjectedAt = data.IsDBNull(6) ? (DateTime?)null : data.GetDateTime(6)
            });
        }).RequireAuthorization(Security.ReadBalances);
    }

    internal static async Task Project(NpgsqlDataSource db, Guid id, string merchant, DateOnly date,
        string direction, long amount, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var inbox = new NpgsqlCommand(
            "INSERT INTO projection_inbox (event_id, merchant_id, business_date, direction, amount_minor) "
            + "VALUES ($1, $2, $3, $4, $5) ON CONFLICT (event_id) DO NOTHING", conn, tx);
        inbox.Parameters.AddWithValue(id);
        inbox.Parameters.AddWithValue(merchant);
        inbox.Parameters.AddWithValue(date);
        inbox.Parameters.AddWithValue(direction);
        inbox.Parameters.AddWithValue(amount);
        if (await inbox.ExecuteNonQueryAsync(ct) == 1)
        {
            await using var totals = new NpgsqlCommand("""
                INSERT INTO daily_totals (merchant_id, business_date, credit_minor, debit_minor, entry_count)
                VALUES ($1, $2, $3, $4, 1)
                ON CONFLICT (merchant_id, business_date) DO UPDATE SET
                credit_minor = daily_totals.credit_minor + EXCLUDED.credit_minor,
                debit_minor = daily_totals.debit_minor + EXCLUDED.debit_minor,
                entry_count = daily_totals.entry_count + 1, updated_at = clock_timestamp()
                """, conn, tx);
            totals.Parameters.AddWithValue(merchant);
            totals.Parameters.AddWithValue(date);
            totals.Parameters.AddWithValue(direction == "CREDIT" ? amount : 0L);
            totals.Parameters.AddWithValue(direction == "DEBIT" ? amount : 0L);
            await totals.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var existing = new NpgsqlCommand("""
                SELECT merchant_id = $2 AND business_date = $3 AND direction = $4 AND amount_minor = $5
                FROM projection_inbox WHERE event_id = $1
                """, conn, tx);
            existing.Parameters.AddWithValue(id);
            existing.Parameters.AddWithValue(merchant);
            existing.Parameters.AddWithValue(date);
            existing.Parameters.AddWithValue(direction);
            existing.Parameters.AddWithValue(amount);
            if (await existing.ExecuteScalarAsync(ct) is not true)
                throw new RequestError(409, "EVENT_CONFLICT", "Identificador de evento associado a outro lançamento.");
        }
        await tx.CommitAsync(ct);
    }
}
