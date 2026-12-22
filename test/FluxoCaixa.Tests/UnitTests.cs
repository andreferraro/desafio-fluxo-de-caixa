using FluxoCaixa;
using Xunit;

namespace FluxoCaixa.Tests;

[Trait("Category", "Unit")]
public sealed class UnitTests
{
    private const string merchant = "loja-demo";
    private const string businessDay = "2026-12-01";
    private static readonly DateOnly day = new DateOnly(2026, 12, 1);

    [Fact(DisplayName = "Datas civis e intervalo")]
    public void DatasCivis()
    {
        Assert.Equal(new DateOnly(2024, 2, 29), Contract.Date("2024-02-29"));
        foreach (var date in new[] { "2025-02-29", "2026-11-31", "1999-12-31", "2100-01-01", "2026-1-01" })
            Assert.Throws<RequestError>(() => Contract.Date(date));
    }

    [Fact(DisplayName = "Centavos, direção e identificadores")]
    public void ValoresEIdentificadores()
    {
        Assert.Equal((day, 999_999_999_999_999L), Contract.Entry(businessDay, "CREDIT", "999999999999999"));
        foreach (var amount in new[] { "0", "01", "1.25", "-1", "1000000000000000", "1\n" })
            Assert.Throws<RequestError>(() => Contract.Entry(businessDay, "DEBIT", amount));
        Assert.Throws<RequestError>(() => Contract.Entry(businessDay, "OTHER", "1"));
        Assert.Throws<RequestError>(() => Contract.Merchant("loja/com-barra"));
        Assert.Equal(merchant, Contract.Merchant(merchant));
        Assert.Throws<RequestError>(() => Contract.Id("1"));
    }

    [Fact(DisplayName = "Reentrega com variação e teto")]
    public void EsperaDeReentrega()
    {
        Assert.Equal(400, Relay.RetryDelay(1, 0));
        Assert.Equal(600, Relay.RetryDelay(1, 1));
        Assert.Equal(1000, Relay.RetryDelay(2, .5));
        Assert.Equal(30_000, Relay.RetryDelay(100, 1));
    }
}
