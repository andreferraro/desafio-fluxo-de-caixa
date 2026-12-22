using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FluxoCaixa.Tests;

internal sealed class TestTls : IDisposable
{
    internal const string Password = "local-test";
    private readonly string directory = Directory.CreateTempSubdirectory("fluxo-caixa-tls-").FullName;
    private readonly X509Certificate2 ca;
    private readonly X509Certificate2 untrustedCa;
    private readonly X509Certificate2 server;
    internal readonly X509Certificate2 ClientCertificate;
    internal readonly X509Certificate2 OtherCertificate;
    internal readonly X509Certificate2 UntrustedCertificate;
    internal readonly X509Certificate2 ExpiredCertificate;

    internal string CaPath => Path.Combine(directory, "ca.pem");
    internal string UntrustedCaPath => Path.Combine(directory, "other-ca.pem");
    internal string ServerPath => Path.Combine(directory, "server.pfx");
    internal string ClientPath => Path.Combine(directory, "relay.pfx");

    internal TestTls()
    {
        ca = CreateCa("Fluxo Caixa test CA");
        untrustedCa = CreateCa("Outra CA de teste");
        server = Issue(ca, "localhost", client: false);
        ClientCertificate = Issue(ca, "relay", client: true);
        OtherCertificate = Issue(ca, "outro-servico", client: true);
        UntrustedCertificate = Issue(untrustedCa, "relay", client: true);
        ExpiredCertificate = Issue(ca, "relay", client: true, expired: true);
        File.WriteAllText(CaPath, ca.ExportCertificatePem());
        File.WriteAllText(UntrustedCaPath, untrustedCa.ExportCertificatePem());
        File.WriteAllBytes(ServerPath, server.Export(X509ContentType.Pkcs12, Password));
        File.WriteAllBytes(ClientPath, ClientCertificate.Export(X509ContentType.Pkcs12, Password));
    }

    internal HttpClient CreateClient(X509Certificate2? certificate)
    {
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, remote, _, errors) =>
            {
                if (remote is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                return chain.Build(remote);
            }
        };
        if (certificate is not null) handler.ClientCertificates.Add(certificate);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    private static X509Certificate2 CreateCa(string name)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
    }

    private static X509Certificate2 Issue(X509Certificate2 issuer, string cn, bool client, bool expired = false)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature |
            (client ? X509KeyUsageFlags.None : X509KeyUsageFlags.KeyEncipherment), true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1")
        }, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        if (!client)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            req.CertificateExtensions.Add(san.Build());
        }
        using var certificate = req.Create(issuer, DateTimeOffset.UtcNow.AddHours(-2),
            expired ? DateTimeOffset.UtcNow.AddHours(-1) : DateTimeOffset.UtcNow.AddHours(12),
            RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    public void Dispose()
    {
        server.Dispose();
        ClientCertificate.Dispose();
        OtherCertificate.Dispose();
        UntrustedCertificate.Dispose();
        ExpiredCertificate.Dispose();
        ca.Dispose();
        untrustedCa.Dispose();
        Directory.Delete(directory, recursive: true);
    }
}
