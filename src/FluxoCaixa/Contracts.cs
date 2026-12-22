using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FluxoCaixa;

public sealed record EntryInput(string BusinessDate, string Direction, string AmountMinor);
public sealed record CashEvent(Guid EventId, string MerchantId, string BusinessDate, string Direction, string AmountMinor, int Version);
public sealed record EntryView(Guid Id, string MerchantId, string BusinessDate, string Direction, string AmountMinor, DateTime CreatedAt)
{
    public string Currency => "BRL";
}

internal sealed class RequestError(int status, string code, string message) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public static RequestError Invalid() => new(400, "INVALID_REQUEST", "Confira o contrato da requisição.");
}

public static partial class Contract
{
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,39}\z")]
    private static partial Regex MerchantPattern();
    [GeneratedRegex(@"\A[1-9][0-9]{0,14}\z")]
    private static partial Regex AmountPattern();

    public static string Merchant(string? merchant) =>
        merchant is not null && MerchantPattern().IsMatch(merchant) ? merchant : throw RequestError.Invalid();

    public static DateOnly Date(string? date)
    {
        if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var valid)
            && valid.Year is >= 2000 and <= 2099) return valid;
        throw new RequestError(400, "INVALID_DATE", "Informe uma data civil entre 2000 e 2099 no formato AAAA-MM-DD.");
    }

    public static (DateOnly Date, long Amount) Entry(string? date, string? direction, string? amount)
    {
        if (direction is not ("CREDIT" or "DEBIT") || amount is null || !AmountPattern().IsMatch(amount))
            throw RequestError.Invalid();
        return (Date(date), long.Parse(amount, CultureInfo.InvariantCulture));
    }

    public static Guid Id(string? id) =>
        Guid.TryParseExact(id, "D", out var parsed)
            ? parsed : throw RequestError.Invalid();
}

internal static class Env
{
    public static string Require(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Defina {key}.");
    public static int Int(string key, int fallback, int min, int max)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (value is null) return fallback;
        if (int.TryParse(value, out var parsed) && parsed >= min && parsed <= max) return parsed;
        throw new InvalidOperationException($"Valor inválido para {key}.");
    }
}

internal sealed partial class DemoAuth(string first, string second, string? relay)
{
    [GeneratedRegex(@"\ABearer ([A-Za-z0-9_-]{16,256})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{16,256}\z")]
    private static partial Regex TokenPattern();

    private readonly byte[] a = Hash(first);
    private readonly byte[] b = Hash(second);
    private readonly byte[]? internalHash = relay is null ? null : Hash(relay);

    internal static DemoAuth FromEnvironment(bool withRelay)
    {
        if (Env.Require("DEMO_AUTH") != "1") throw new InvalidOperationException("A execução local exige DEMO_AUTH=1.");
        var a = Env.Require("TOKEN_LOJA_DEMO");
        var b = Env.Require("TOKEN_OUTRA_LOJA");
        var r = withRelay ? Env.Require("RELAY_TOKEN") : null;
        if (!TokenPattern().IsMatch(a) || !TokenPattern().IsMatch(b) || a == b
            || r is not null && (!TokenPattern().IsMatch(r) || r == a || r == b))
            throw new InvalidOperationException("Configure credenciais locais distintas e válidas.");
        return new DemoAuth(a, b, r);
    }

    internal void Merchant(HttpContext context, string merchant)
    {
        var token = Read(context);
        var firstMatch = CryptographicOperations.FixedTimeEquals(a, token);
        var secondMatch = CryptographicOperations.FixedTimeEquals(b, token);
        var owner = firstMatch ? "loja-demo" : secondMatch ? "outra-loja" : throw Unauthorized();
        if (owner != merchant) throw new RequestError(403, "FORBIDDEN", "Acesso fora do lojista autenticado.");
    }

    internal void Relay(HttpContext context)
    {
        if (internalHash is null || !CryptographicOperations.FixedTimeEquals(internalHash, Read(context)))
            throw Unauthorized();
    }

    private static byte[] Read(HttpContext context)
    {
        var header = BearerPattern().Match(context.Request.Headers.Authorization.ToString());
        return header.Success ? Hash(header.Groups[1].Value) : throw Unauthorized();
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    private static RequestError Unauthorized() => new(401, "UNAUTHENTICATED", "Credencial ausente ou inválida.");
}
