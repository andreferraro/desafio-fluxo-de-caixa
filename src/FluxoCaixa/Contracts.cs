using System.Globalization;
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
