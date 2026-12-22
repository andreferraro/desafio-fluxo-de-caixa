using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Prometheus;

namespace FluxoCaixa;

internal static class HttpSupport
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false
    };

    internal static async Task<T> Body<T>(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
            throw new RequestError(415, "INVALID_REQUEST", "Envie JSON no corpo da requisição.");
        var mediaType = context.Request.GetTypedHeaders().ContentType!;
        if (mediaType.Charset.HasValue)
        {
            var unquoted = HeaderUtilities.RemoveQuotes(mediaType.Charset);
            try { mediaType.Charset = Encoding.GetEncoding(unquoted.Value!).WebName; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                throw new RequestError(415, "INVALID_REQUEST", "Envie JSON com codificação de texto válida.");
            }
            context.Request.ContentType = mediaType.ToString();
        }
        return await context.Request.ReadFromJsonAsync<T>(Json, context.RequestAborted) ?? throw RequestError.Invalid();
    }

    internal static void Map(WebApplication app, string service, NpgsqlDataSource db, string readinessSql)
    {
        Metrics.SuppressDefaultMetrics();
        app.UseRouting();
        app.UseHttpMetrics();
        app.Use(async (ctx, next) =>
        {
            var watch = Stopwatch.StartNew();
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            ctx.Response.Headers.CacheControl = "no-store";
            try
            {
                await next(ctx);
                if (ctx.Response.StatusCode == 404 && !ctx.Response.HasStarted)
                    await Error(ctx, 404, "NOT_FOUND", "Recurso inexistente.");
            }
            catch (RequestError e) { await Error(ctx, e.Status, e.Code, e.Message); }
            catch (JsonException) { await Error(ctx, 400, "INVALID_REQUEST", "Confira o contrato da requisição."); }
            catch (BadHttpRequestException e) { await Error(ctx, e.StatusCode, "INVALID_REQUEST", "Confira o contrato da requisição."); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (NpgsqlException e) when (e.IsTransient || Temporary(e.SqlState))
            {
                app.Logger.LogWarning("request_failed id={RequestId} code={Code}", ctx.TraceIdentifier, e.SqlState);
                await Error(ctx, 503, "STORAGE_UNAVAILABLE", "Armazenamento temporariamente indisponível.");
            }
            catch (Exception e)
            {
                app.Logger.LogError("request_failed id={RequestId} type={Type}", ctx.TraceIdentifier, e.GetType().Name);
                await Error(ctx, 500, "INTERNAL_ERROR", "Falha interna.");
            }
            finally
            {
                if (route is not ("/livez" or "/readyz" or "/metrics"))
                {
                    var seconds = watch.Elapsed.TotalSeconds;
                    var status = ctx.RequestAborted.IsCancellationRequested ? 499 : ctx.Response.StatusCode;
                    app.Logger.LogInformation("request_complete id={RequestId} route={Route} status={Status} seconds={Elapsed}",
                        ctx.TraceIdentifier, route, status, seconds);
                }
            }
        });

        app.MapGet("/livez", () => new { status = "up", service });
        app.MapGet("/readyz", async (CancellationToken ct) =>
        {
            await using var command = db.CreateCommand(readinessSql);
            try { await command.ExecuteNonQueryAsync(ct); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InsufficientPrivilege)
            {
                app.Logger.LogWarning("readiness_failed code={Code}", e.SqlState);
                throw new RequestError(503, "STORAGE_UNAVAILABLE", "Armazenamento temporariamente indisponível.");
            }
            return new { status = "ready", service };
        });
        app.MapMetrics();
    }

    private static bool Temporary(string? code) => code is "55P03" or "40P01" or "40001" or "57014"
        || code is not null && (code.StartsWith("08") || code.StartsWith("53") || code.StartsWith("57P0"));

    private static Task Error(HttpContext ctx, int status, string code, string message)
    {
        if (ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) return Task.CompletedTask;
        ctx.Response.StatusCode = status;
        if (status == 401) ctx.Response.Headers.WWWAuthenticate = "Bearer";
        return ctx.Response.WriteAsJsonAsync(new { code, message, requestId = ctx.TraceIdentifier }, ctx.RequestAborted);
    }
}
