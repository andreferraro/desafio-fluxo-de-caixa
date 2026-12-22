using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.JsonWebTokens;

namespace FluxoCaixa;

internal sealed class Security : IDisposable
{
    internal const string ReadEntries = "entries:read";
    internal const string WriteEntries = "entries:write";
    internal const string ReadBalances = "balances:read";

    private const string TlsClientAuth = "1.3.6.1.5.5.7.3.2";
    private const string TlsServerAuth = "1.3.6.1.5.5.7.3.1";
    private readonly bool local;
    private readonly int publicPort;
    private readonly int? internalPort;
    private readonly Dictionary<string, string> subjects;
    private readonly X509Certificate2? server;
    private readonly X509Certificate2? ca;
    private readonly string? clientName;
    private readonly string? clientSubject;

    internal static bool IsLocal() => Env.Require("SECURITY_MODE") switch
    {
        "local" => true,
        "aws" => false,
        _ => throw new InvalidOperationException("SECURITY_MODE deve ser local ou aws.")
    };

    internal Security(bool local, int publicPort, int? internalPort)
    {
        this.local = local;
        this.publicPort = publicPort;
        this.internalPort = internalPort;
        if (internalPort == publicPort) throw new InvalidOperationException("Separe as portas pública e interna.");

        subjects = local ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(
            Env.Require("JWT_SUBJECT_MERCHANTS")) ?? throw new InvalidOperationException("Mapeamento de lojistas ausente.");
        foreach (var (subject, merchant) in subjects)
        {
            if (string.IsNullOrWhiteSpace(subject)) throw new InvalidOperationException("Identidade de lojista inválida.");
            Contract.Merchant(merchant);
        }

        if (internalPort.HasValue && local)
        {
            server = ReadPfx("SERVER_CERT");
            ca = X509CertificateLoader.LoadCertificateFromFile(Env.Require("MTLS_CA_PATH"));
            clientName = Environment.GetEnvironmentVariable("MTLS_CLIENT_ID") ?? "relay";
        }
        else if (internalPort.HasValue)
            clientSubject = Environment.GetEnvironmentVariable("MTLS_CLIENT_SUBJECT") ?? "CN=relay";
    }

    internal void ConfigureJwt(IServiceCollection services)
    {
        var audience = Env.Require("JWT_AUDIENCE");
        var issuer = local ? Env.Require("JWT_ISSUER") : Env.Require("JWT_AUTHORITY").TrimEnd('/');
        var resourceAudience = local ? null : Environment.GetEnvironmentVariable("JWT_RESOURCE_AUDIENCE");
        var prefix = local ? "" : Environment.GetEnvironmentVariable("JWT_SCOPE_PREFIX") ?? "";
        var localKey = local ? LocalSigningKey() : null;
        if (!local && (!Uri.TryCreate(issuer, UriKind.Absolute, out var authority) || authority.Scheme != "https"))
            throw new InvalidOperationException("Configure a autoridade Cognito HTTPS.");

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = issuer,
                ValidateAudience = local, ValidAudience = local ? audience : null,
                ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.Zero,
                RequireSignedTokens = true, ValidateIssuerSigningKey = true,
                ValidAlgorithms = [local ? SecurityAlgorithms.HmacSha256 : SecurityAlgorithms.RsaSha256]
            };
            if (local)
                options.TokenValidationParameters.IssuerSigningKey = localKey;
            else
            {
                options.Authority = issuer;
                options.RequireHttpsMetadata = true;
            }

            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    var principal = context.Principal!;
                    if (SingleClaim(principal, "token_use") != "access")
                        context.Fail("Use um access token.");
                    else if (!local && SingleClaim(principal, "client_id") != audience)
                        context.Fail("Cliente Cognito incorreto.");
                    else if (resourceAudience is not null && !principal.FindAll("aud").Any(x => x.Value == resourceAudience))
                        context.Fail("Recurso incorreto.");
                    return Task.CompletedTask;
                },
                OnChallenge = async context =>
                {
                    context.HandleResponse();
                    context.Response.StatusCode = 401;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        code = "UNAUTHENTICATED", message = "Credencial ausente ou inválida.",
                        requestId = context.HttpContext.TraceIdentifier
                    });
                },
                OnForbidden = context => context.Response.WriteAsJsonAsync(new
                {
                    code = "FORBIDDEN", message = "Escopo insuficiente.",
                    requestId = context.HttpContext.TraceIdentifier
                })
            };
        });
        services.AddAuthorization(options =>
        {
            foreach (var scope in new[] { ReadEntries, WriteEntries, ReadBalances })
                options.AddPolicy(scope, policy => policy.RequireAuthenticatedUser().RequireAssertion(ctx =>
                    ctx.User.FindAll("scope").SelectMany(c =>
                        c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(prefix + scope)));
        });
    }

    internal void ConfigureTls(HttpsConnectionAdapterOptions https)
    {
        https.ServerCertificate = server ?? throw new InvalidOperationException("Certificado interno ausente.");
        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
        https.ClientCertificateValidation = (certificate, _, _) =>
            certificate.SubjectName.Name == "CN=" + clientName
            && ValidateChain(certificate, ca!, TlsClientAuth);
    }

    internal void Merchant(HttpContext context, string merchant)
    {
        if (context.Connection.LocalPort != publicPort) throw Forbidden();
        var owner = local ? SingleClaim(context.User, "merchant_id") :
            subjects.GetValueOrDefault(SingleClaim(context.User, "sub") ?? "");
        if (owner != merchant) throw Forbidden();
    }

    // The ALB route is accepted only on the private target port. The AWS task SG permits
    // that port from the dedicated ALB only; the public listener never routes /internal.
    internal void Relay(HttpContext context)
    {
        if (context.Connection.LocalPort != internalPort) throw Forbidden();
        if (local)
        {
            if (!context.Request.IsHttps || context.Connection.ClientCertificate is null)
                throw Forbidden();
        }
        else
        {
            var subject = context.Request.Headers["X-Amzn-Mtls-Clientcert-Subject"];
            if (subject.Count != 1 || subject[0] != clientSubject) throw Forbidden();
        }
    }

    private static SymmetricSecurityKey LocalSigningKey()
    {
        var keyFile = Environment.GetEnvironmentVariable("JWT_SIGNING_KEY_FILE");
        var encoded = keyFile is not null ? File.ReadAllText(keyFile).Trim() : Env.Require("JWT_SIGNING_KEY");
        var key = Convert.FromBase64String(encoded);
        if (key.Length < 32)
            throw new InvalidOperationException("A chave JWT local deve ter pelo menos 256 bits.");
        return new SymmetricSecurityKey(key);
    }

    internal static string MintLocalToken(string merchant, string[] scopes)
    {
        if (!IsLocal()) throw new InvalidOperationException("Emissão de tokens apenas em modo local.");
        Contract.Merchant(merchant);
        if (scopes.Length == 0) scopes = [ReadEntries, WriteEntries, ReadBalances];
        if (scopes.Any(scope => scope is not (ReadEntries or WriteEntries or ReadBalances)))
            throw new InvalidOperationException("Escopo local inválido.");
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Env.Require("JWT_ISSUER"), Audience = Env.Require("JWT_AUDIENCE"),
            SigningCredentials = new SigningCredentials(LocalSigningKey(), SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity([
                new Claim("sub", merchant), new Claim("merchant_id", merchant), new Claim("token_use", "access"),
                new Claim("scope", string.Join(' ', scopes))
            ]),
            IssuedAt = now, NotBefore = now, Expires = now.AddHours(1)
        });
    }

    internal static X509Certificate2 ReadPfx(string prefix)
    {
        var password = Environment.GetEnvironmentVariable(prefix + "_PASSWORD") ?? "";
        var encoded = Environment.GetEnvironmentVariable(prefix + "_PFX_B64");
        return encoded is not null
            ? X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(encoded), password, X509KeyStorageFlags.EphemeralKeySet)
            : X509CertificateLoader.LoadPkcs12FromFile(Env.Require(prefix + "_PATH"), password, X509KeyStorageFlags.EphemeralKeySet);
    }

    internal static SocketsHttpHandler RelayHandler(X509Certificate2 client, X509Certificate2? trustedServerCa)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { client };
        if (trustedServerCa is not null)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                certificate is X509Certificate2 cert &&
                (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) == 0 &&
                ValidateChain(cert, trustedServerCa, TlsServerAuth);
        return handler;
    }

    // A short-lived generated development CA has no CRL. Production client revocation
    // is governed by the ALB trust store and the server uses platform TLS validation.
    private static bool ValidateChain(X509Certificate2 certificate, X509Certificate2 trustedCa, string usage)
    {
        if (!certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension =>
            extension.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == usage)))
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(certificate);
    }

    private static string? SingleClaim(ClaimsPrincipal principal, string type)
    {
        var claims = principal.FindAll(type).Take(2).ToArray();
        return claims.Length == 1 ? claims[0].Value : null;
    }

    private static RequestError Forbidden() => new(403, "FORBIDDEN", "Acesso fora do recurso autorizado.");

    public void Dispose()
    {
        server?.Dispose();
        ca?.Dispose();
    }
}
