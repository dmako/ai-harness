using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Harness.Integration.Registries;

/// <summary>
/// A CA made in memory for one test (TASK-0293), which no trust store ever holds, with the certificates it issues.
/// </summary>
internal sealed class TestAuthority : IDisposable
{
    public const string ServerUse = "1.3.6.1.5.5.7.3.1";
    public const string ClientUse = "1.3.6.1.5.5.7.3.2";

    private readonly X509Certificate2 _signing;

    /// <param name="name">Its common name: two CAs may share it, as an impostor's would.</param>
    public TestAuthority(string name = TlsPackageServer.Issuer)
    {
        using var key = RSA.Create(2048);
        _signing = Authority(name, key).CreateSelfSigned(Now.AddDays(-30), Now.AddDays(30));
        Certificate = X509CertificateLoader.LoadCertificate(_signing.Export(X509ContentType.Cert));
    }

    private TestAuthority(X509Certificate2 signing)
    {
        _signing = signing;
        Certificate = X509CertificateLoader.LoadCertificate(signing.Export(X509ContentType.Cert));
    }

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    /// <summary>The CA's certificate without its key.</summary>
    public X509Certificate2 Certificate { get; }

    public string Pem => Certificate.ExportCertificatePem();

    /// <summary>An intermediate CA this one issues.</summary>
    public TestAuthority Intermediate(string name = "Harness Test Issuing CA")
    {
        using var key = RSA.Create(2048);
        using var issued = Authority(name, key)
            .Create(_signing, Now.AddDays(-20), Now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        return new(issued.CopyWithPrivateKey(key));
    }

    /// <summary>A certificate for a server or client, with its key, as SChannel can use it.</summary>
    /// <param name="name">The host name it is for: null for the loopback address.</param>
    /// <param name="use">Its extended key usage.</param>
    public X509Certificate2 Issue(string? name = null, DateTimeOffset? until = null, string use = ServerUse)
    {
        using var key = RSA.Create(2048);
        using var issued = Leaf(name, key, use)
            .Create(_signing, Now.AddDays(-10), until ?? Now.AddDays(10), RandomNumberGenerator.GetBytes(8));
        return Usable(issued, key);
    }

    /// <summary>A server certificate that signed itself and says it is no CA.</summary>
    public static X509Certificate2 SelfSigned(string? name = null)
    {
        using var key = RSA.Create(2048);
        using var signed = Leaf(name, key, ServerUse).CreateSelfSigned(Now.AddDays(-10), Now.AddDays(10));
        return X509CertificateLoader.LoadPkcs12(
            signed.Export(X509ContentType.Pkcs12),
            null,
            X509KeyStorageFlags.Exportable
        );
    }

    /// <summary>A server certificate signed with the key of a certificate that is no CA.</summary>
    public static X509Certificate2 IssuedBy(X509Certificate2 noAuthority)
    {
        using var key = RSA.Create(2048);
        using var signer = noAuthority.GetRSAPrivateKey()!;
        using var issued = Leaf(null, key, ServerUse)
            .Create(
                noAuthority.SubjectName,
                X509SignatureGenerator.CreateForRSA(signer, RSASignaturePadding.Pkcs1),
                Now.AddDays(-1),
                Now.AddDays(1),
                RandomNumberGenerator.GetBytes(8)
            );
        return Usable(issued, key);
    }

    public void Dispose()
    {
        _signing.Dispose();
        Certificate.Dispose();
    }

    private static CertificateRequest Request(string name, RSA key) =>
        new("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private static CertificateRequest Authority(string name, RSA key)
    {
        var request = Request(name, key);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request;
    }

    private static CertificateRequest Leaf(string? name, RSA key, string use)
    {
        var request = Request(name ?? "loopback", key);
        var names = new SubjectAlternativeNameBuilder();
        if (name is null)
        {
            names.AddIpAddress(IPAddress.Loopback);
        }
        else
        {
            names.AddDnsName(name);
        }

        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(use)], false));
        return request;
    }

    /// <summary>SChannel cannot serve with an ephemeral key: the certificate is loaded as PKCS#12.</summary>
    private static X509Certificate2 Usable(X509Certificate2 issued, RSA key)
    {
        using var keyed = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(
            keyed.Export(X509ContentType.Pkcs12),
            null,
            X509KeyStorageFlags.Exportable
        );
    }
}
