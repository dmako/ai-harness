using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Harness.Infrastructure.Configuration;

/// <summary>
/// The CA certificates an npm configuration names with ca and cafile (TASK-0293), for one request beside the
/// system's trust store. They are kept as data and sorted by what they may do: only a self-signed CA certificate is a
/// trust anchor, another CA certificate only helps to build a chain, and a self-signed certificate that is no CA
/// stands for the server presenting exactly it. Any other certificate is not used.
/// </summary>
public sealed class NpmAuthorities
{
    /// <summary>The most a cafile may hold: the public CAs of an operating system take less than 1 MiB.</summary>
    private const int LargestFile = 4 * 1024 * 1024;

    private const string Begin = "-----BEGIN CERTIFICATE-----";

    private NpmAuthorities(
        IReadOnlyList<byte[]> roots,
        IReadOnlyList<byte[]> intermediates,
        IReadOnlyList<byte[]> servers
    )
    {
        Roots = roots;
        Intermediates = intermediates;
        Servers = servers;
        Key = Hash(
            string.Join(
                '\n',
                Hashes("root", roots).Concat(Hashes("ca", intermediates)).Concat(Hashes("server", servers))
            )
        );
    }

    /// <summary>What tells two sets apart: a hash of the certificates, so a changed file is another set.</summary>
    public string Key { get; }

    /// <summary>The self-signed CA certificates (DER): the trust anchors.</summary>
    internal IReadOnlyList<byte[]> Roots { get; }

    /// <summary>The CA certificates another CA issued (DER): never trusted by themselves.</summary>
    internal IReadOnlyList<byte[]> Intermediates { get; }

    /// <summary>The self-signed certificates that are no CA (DER): each trusted only as the server's own.</summary>
    internal IReadOnlyList<byte[]> Servers { get; }

    public override string ToString() =>
        $"{Roots.Count} root, {Intermediates.Count} intermediate and {Servers.Count} server certificates";

    /// <summary>
    /// The certificates of one source's settings, null when they give none. A setting that cannot be used is an error
    /// naming it, its origin and its file, and adds nothing: a file with one damaged certificate gives none of them.
    /// </summary>
    /// <param name="settings">ca (PEM text) and cafile (a PEM file) settings, scoped ones by their whole key.</param>
    /// <param name="folder">Where a relative cafile starts.</param>
    /// <param name="home">What ~/ stands for.</param>
    internal static NpmAuthorities? Read(
        IEnumerable<(string Key, string Value, string Origin)> settings,
        string folder,
        string home,
        List<string> errors
    )
    {
        List<byte[]> roots = [];
        List<byte[]> intermediates = [];
        List<byte[]> servers = [];
        foreach (var (key, value, origin) in settings)
        {
            // npm config set writes null for a setting taken back
            if (value.Trim() is "" or "null")
            {
                continue;
            }

            var named = $"{key} in {origin}";
            string? text;
            if (key is "ca")
            {
                // npm wants "\n" in a quoted value, which JSON reads as a line break; unquoted it is still written out
                text = value.Replace("\\n", "\n", StringComparison.Ordinal);
            }
            else
            {
                (text, named) = File(value.Trim(), named, folder, home);
            }

            var problem = text is null ? "" : Sort(text, roots, intermediates, servers);
            if (text is null || problem.Length > 0)
            {
                errors.Add(named + problem + "; it adds no trusted CA");
            }
        }

        return roots.Count + servers.Count > 0 ? new(roots, intermediates, servers) : null;
    }

    /// <summary>A cafile's text with how it is named in an error; no text, and why, when it cannot be read.</summary>
    private static (string? Text, string Named) File(string value, string named, string folder, string home)
    {
        try
        {
            var file =
                value.StartsWith("~/", StringComparison.Ordinal)
                || OperatingSystem.IsWindows() && value.StartsWith("~\\", StringComparison.Ordinal)
                    ? Path.GetFullPath(value[2..], home)
                    : Path.GetFullPath(value, folder);
            named += $" names {file}, which";
            using var stream = System.IO.File.OpenRead(file);

            // bounded: the file is whatever a repository's .npmrc names
            if (stream.Length > LargestFile)
            {
                return (null, named + " is larger than 4 MiB");
            }

            var bytes = new byte[stream.Length];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return (System.Text.Encoding.UTF8.GetString(bytes, 0, length), named);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, named + " does not exist");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, named + " cannot be read: " + error.Message);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return (null, named + " is not the path of a file");
        }
    }

    /// <summary>Adds a PEM text's certificates to the lists they belong to; else says what is wrong with it.</summary>
    private static string Sort(string text, List<byte[]> roots, List<byte[]> intermediates, List<byte[]> servers)
    {
        X509Certificate2Collection found = [];
        try
        {
            found.ImportFromPem(text);
            var written = text.Split(Begin).Length - 1;
            if (written is 0)
            {
                return " holds no certificate in PEM form";
            }

            if (found.Count < written)
            {
                return " holds a damaged certificate";
            }

            var sorted = found.Select(item => (item.RawData, Ca: IsAuthority(item), Own: IsSelfSigned(item))).ToArray();
            if (!Array.Exists(sorted, item => item.Own))
            {
                return " holds no root CA certificate (a self-signed one)";
            }

            roots.AddRange(sorted.Where(item => item is { Ca: true, Own: true }).Select(item => item.RawData));
            intermediates.AddRange(sorted.Where(item => item is { Ca: true, Own: false }).Select(item => item.RawData));
            servers.AddRange(sorted.Where(item => item is { Ca: false, Own: true }).Select(item => item.RawData));
            return "";
        }
        catch (CryptographicException)
        {
            return " holds a damaged certificate";
        }
        finally
        {
            foreach (var certificate in found)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// A certificate that says it is a CA's (basic constraints) and, when it lists what its key is for, may sign
    /// certificates. One that does not say so, as an X.509 v1 root, is no CA here.
    /// </summary>
    private static bool IsAuthority(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(item => item.CertificateAuthority)
        && certificate
            .Extensions.OfType<X509KeyUsageExtension>()
            .All(item => item.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign));

    private static bool IsSelfSigned(X509Certificate2 certificate) =>
        certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

    private static IEnumerable<string> Hashes(string kind, IEnumerable<byte[]> certificates) =>
        certificates
            .Select(item => kind + " " + Convert.ToHexString(SHA256.HashData(item)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}
