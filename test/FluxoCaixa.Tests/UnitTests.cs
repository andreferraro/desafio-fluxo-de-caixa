using System.Security.Claims;
using FluxoCaixa;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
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

    [Fact(DisplayName = "Modo AWS valida vínculo por sub e identidade encaminhada no listener privado")]
    public void AutorizacaoDoModoAws()
    {
        const string mapping = "JWT_SUBJECT_MERCHANTS";
        const string subject = "MTLS_CLIENT_SUBJECT";
        const string header = "X-Amzn-Mtls-Clientcert-Subject";
        var previousMapping = Environment.GetEnvironmentVariable(mapping);
        var previousSubject = Environment.GetEnvironmentVariable(subject);
        try
        {
            Environment.SetEnvironmentVariable(mapping, """{"user-123":"loja-demo"}""");
            Environment.SetEnvironmentVariable(subject, "CN=relay");
            using var security = new Security(false, 8082, 8443);
            var context = new DefaultHttpContext();
            context.Connection.LocalPort = 8082;
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("sub", "user-123"),
                new Claim("merchant_id", "outra-loja")
            }, "test"));
            security.Merchant(context, merchant);
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Merchant(context, "outra-loja")).Status);
            context.Request.Headers[header] = "CN=relay";
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Relay(context)).Status);

            context.Connection.LocalPort = 8443;
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Merchant(context, merchant)).Status);
            context.Request.Headers.Remove(header);
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Relay(context)).Status);
            context.Request.Headers[header] = "CN=other";
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Relay(context)).Status);
            context.Request.Headers[header] = new StringValues(new[] { "CN=relay", "CN=relay" });
            Assert.Equal(403, Assert.Throws<RequestError>(() => security.Relay(context)).Status);
            context.Request.Headers[header] = "CN=relay";
            security.Relay(context);
        }
        finally
        {
            Environment.SetEnvironmentVariable(mapping, previousMapping);
            Environment.SetEnvironmentVariable(subject, previousSubject);
        }
    }
}
