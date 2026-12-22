using Npgsql;
using System.Globalization;

namespace FluxoCaixa;

internal static class Ledger
{
    private const string Columns =
        "id, merchant_id, to_char(business_date, 'YYYY-MM-DD'), direction, amount_minor::text, created_at";
    internal static void Map(WebApplication app, NpgsqlDataSource db, Security auth)
    {
        const string path = "/v1/merchants/{merchantId}/entries";
        app.MapPost(path, async (HttpContext ctx, string merchantId, CancellationToken ct) =>
        {
            auth.Merchant(ctx, Contract.Merchant(merchantId));
            var key = Contract.Id(ctx.Request.Headers["Idempotency-Key"].ToString());
            var input = await HttpSupport.Body<EntryInput>(ctx);
            var (date, amount) = Contract.Entry(input.BusinessDate, input.Direction, input.AmountMinor);
            var (entry, replay) = await Record(db, merchantId, key, date, input.Direction, amount, ct);
            if (replay) ctx.Response.Headers["Idempotent-Replay"] = "true";
            return Results.Json(entry, statusCode: replay ? 200 : 201);
        }).RequireAuthorization(Security.WriteEntries);

        app.MapGet(path, async (HttpContext ctx, string merchantId, CancellationToken ct) =>
        {
            auth.Merchant(ctx, Contract.Merchant(merchantId));
            var query = ctx.Request.Query;
            if (query.Any(x => x.Key is not ("date" or "limit" or "after") || x.Value.Count != 1))
                throw RequestError.Invalid();
            var date = Contract.Date(query["date"].ToString());
            var after = query.ContainsKey("after") ? Contract.Id(query["after"].ToString()) : (Guid?)null;
            var limit = 25;
            if (query.ContainsKey("limit")
                && (!int.TryParse(query["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > 100 || query["limit"] != limit.ToString(CultureInfo.InvariantCulture)))
                throw RequestError.Invalid();

            var baseSql = $"SELECT {Columns} FROM ledger_entries WHERE merchant_id = $1 AND business_date = $2";
            await using var cmd = db.CreateCommand(baseSql + (after is null
                ? " ORDER BY id LIMIT $3" : " AND id > $3 ORDER BY id LIMIT $4"));
            cmd.Parameters.AddWithValue(merchantId);
            cmd.Parameters.AddWithValue(date);
            if (after is Guid cursor) cmd.Parameters.AddWithValue(cursor);
            cmd.Parameters.AddWithValue(limit + 1);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            var items = new List<EntryView>();
            while (await rows.ReadAsync(ct)) items.Add(Read(rows));
            var more = items.Count > limit;
            if (more) items.RemoveAt(limit);
            return Results.Json(new { items, nextAfter = more ? items[^1].Id : (Guid?)null });
        }).RequireAuthorization(Security.ReadEntries);
    }

    internal static async Task<(EntryView Entry, bool Replay)> Record(
        NpgsqlDataSource db, string merchant, Guid key, DateOnly date, string direction, long amount, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var write = new NpgsqlCommand(
            "INSERT INTO ledger_entries (id, merchant_id, idempotency_key, business_date, direction, amount_minor) "
            + "VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (merchant_id, idempotency_key) DO NOTHING RETURNING " + Columns, conn, tx);
        write.Parameters.AddWithValue(Guid.NewGuid());
        write.Parameters.AddWithValue(merchant);
        write.Parameters.AddWithValue(key);
        write.Parameters.AddWithValue(date);
        write.Parameters.AddWithValue(direction);
        write.Parameters.AddWithValue(amount);

        EntryView? row = null;
        await using (var data = await write.ExecuteReaderAsync(ct))
            if (await data.ReadAsync(ct)) row = Read(data);
        var replay = row is null;
        if (row is not null)
        {
            await using var pending = new NpgsqlCommand("INSERT INTO ledger_outbox (entry_id) VALUES ($1)", conn, tx);
            pending.Parameters.AddWithValue(row.Id);
            await pending.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var existing = new NpgsqlCommand(
                $"SELECT {Columns} FROM ledger_entries WHERE merchant_id = $1 AND idempotency_key = $2", conn, tx);
            existing.Parameters.AddWithValue(merchant);
            existing.Parameters.AddWithValue(key);
            await using var data = await existing.ExecuteReaderAsync(ct);
            if (!await data.ReadAsync(ct)) throw new InvalidOperationException("Registro idempotente ausente.");
            row = Read(data);
            if (row.Direction != direction || row.AmountMinor != amount.ToString(CultureInfo.InvariantCulture)
                || row.BusinessDate != date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                throw new RequestError(409, "IDEMPOTENCY_CONFLICT", "Chave já usada para outro lançamento.");
        }

        await tx.CommitAsync(ct);
        return (row, replay);
    }

    private static EntryView Read(NpgsqlDataReader row) =>
        new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetDateTime(5));
}
