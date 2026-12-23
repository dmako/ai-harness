using System.Globalization;
using System.Security.Authentication;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>The system a fix is written for: where a CA certificate is added differs.</summary>
internal enum TrustStoreSystem
{
    Windows,
    Linux,
    MacOS,
}

/// <summary>What is wrong with a server's certificate.</summary>
internal enum CertificateFault
{
    Missing,
    Untrusted,
    OtherName,
    Expired,
    NotYetValid,
    Revoked,
    Other,
}

/// <summary>One reason the platform refused a server's certificate (TASK-0292), with its wording and fix.</summary>
/// <param name="Host">The host the connection was for; empty when the handshake does not name it (an IP address).</param>
internal sealed record CertificateRefusal(CertificateFault Fault, string Host)
{
    /// <summary>The issuer (Untrusted), the names it is for (OtherName), the CA it is about, or the chain's status.</summary>
    public string Name { get; init; } = "";

    public bool SelfSigned { get; init; }

    /// <summary>The chain ends before a root: the CA is unknown here, or the server left out an intermediate one.</summary>
    public bool Incomplete { get; init; }

    /// <summary>When it expired or becomes valid.</summary>
    public DateTime Date { get; init; }

    /// <summary>The reason; <paramref name="requested"/> is the request's host, used when the handshake named none.</summary>
    public string Reason(string requested)
    {
        var host = Of(requested);
        var whose = Name.Length > 0 ? $"the CA certificate \"{Name}\" of {host}" : $"the certificate of {host}";
        var date = Date.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var issuer = Name.Length > 0 ? $"\"{Name}\"" : "a CA";
        return Fault switch
        {
            CertificateFault.Untrusted => "the certificate's issuer is not trusted: "
                + host
                + (SelfSigned ? " presents a self-signed certificate" : " presents a certificate issued by " + issuer)
                + ", which is not in this computer's trust store",
            CertificateFault.OtherName =>
                $"the certificate is for {(Name.Length > 0 ? Name : "no name")}, not for {host}",
            CertificateFault.Expired => $"{whose} expired on {date}",
            CertificateFault.NotYetValid => $"{whose} is not valid before {date}",
            CertificateFault.Revoked => $"the certificate of {host} was revoked",
            CertificateFault.Missing => $"{host} presented no certificate",
            _ => $"the certificate of {host} was refused ({Name})",
        };
    }

    public string Fix(string requested) => Fix(requested, ThisSystem);

    internal string Fix(string requested, TrustStoreSystem system)
    {
        var host = Of(requested);
        return Fault switch
        {
            CertificateFault.Untrusted => TrustFix(system)
                + (Incomplete ? $"; when it is already there, {host} may leave out an intermediate certificate" : ""),
            CertificateFault.OtherName =>
                "use the host name the certificate is for in the source's URL, or ask whoever "
                    + $"runs {host} for a certificate that names it",
            CertificateFault.Expired =>
                $"ask whoever runs {host} to renew the certificate, and check this computer's clock",
            CertificateFault.NotYetValid => $"check this computer's clock, or ask whoever runs {host} for a valid "
                + "certificate",
            _ => $"ask whoever runs {host} for a valid certificate",
        };
    }

    private string Of(string requested) => Host.Length > 0 ? Host : requested;

    /// <summary>How a CA certificate is added to the system's trust store.</summary>
    private static string TrustFix(TrustStoreSystem system) =>
        "if that is your organization's CA, or one you trust, add its root certificate to "
        + system switch
        {
            TrustStoreSystem.Windows =>
                "the Windows trust store: in a terminal run as administrator, certutil -addstore Root <ca.crt> "
                    + "(for your user alone: certutil -user -addstore Root <ca.crt>)",
            TrustStoreSystem.MacOS => "the macOS trust store (the System keychain): sudo security add-trusted-cert -d "
                + "-r trustRoot -k /Library/Keychains/System.keychain <ca.crt>",
            _ => "the system trust store: on Debian or Ubuntu copy it as a .crt file in PEM form to "
                + "/usr/local/share/ca-certificates and run sudo update-ca-certificates; on Fedora or RHEL copy it to "
                + "/etc/pki/ca-trust/source/anchors and run sudo update-ca-trust",
        };

    /// <summary>The system harness runs on.</summary>
    private static TrustStoreSystem ThisSystem
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return TrustStoreSystem.Windows;
            }

            return OperatingSystem.IsMacOS() ? TrustStoreSystem.MacOS : TrustStoreSystem.Linux;
        }
    }
}

/// <summary>
/// A server's certificate the platform's validation refused: thrown out of the validation callback, so the request
/// that asked for the connection ends with the reasons.
/// </summary>
internal sealed class CertificateRefusedException : AuthenticationException
{
    public CertificateRefusedException()
        : this("the server's certificate was refused") { }

    public CertificateRefusedException(string message)
        : base(message) { }

    public CertificateRefusedException(string message, Exception innerException)
        : base(message, innerException) { }

    public CertificateRefusedException(IReadOnlyList<CertificateRefusal> refusals)
        : this() => Refusals = refusals;

    public IReadOnlyList<CertificateRefusal> Refusals { get; } = [];
}
