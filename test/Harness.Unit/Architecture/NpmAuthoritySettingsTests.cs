using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// How ca and cafile are read from an npm configuration (TASK-0293): their precedence, variables, paths and spellings,
/// and which certificate of a PEM text may be trusted for what.
/// </summary>
public sealed class NpmAuthoritySettingsTests : IDisposable
{
    private static readonly Uri Registry = new("https://reg.test/npm/left-pad");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-cas-" + Guid.NewGuid().ToString("N"));
    private readonly string _a = Pem("A", authority: true);
    private readonly string _b = Pem("B", authority: true);

    public NpmAuthoritySettingsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Pem(string name, bool authority, X509KeyUsageFlags use = X509KeyUsageFlags.KeyCertSign)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(use, true));
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        return certificate.ExportCertificatePem();
    }

    private static string Quoted(string pem) => "\"" + pem.ReplaceLineEndings("\\n") + "\"";

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static Dictionary<string, string> Environment(params (string Name, string Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);

    /// <summary>The common names of the trust anchors for a URL.</summary>
    private static string[] Roots(NpmSettings settings, Uri? url = null) =>
        [
            .. (settings.AuthoritiesFor(url ?? Registry)?.Roots ?? []).Select(data =>
            {
                using var certificate = X509CertificateLoader.LoadCertificate(data);
                return certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            }),
        ];

    private NpmSettings Load(string project, string user, params (string Name, string Value)[] environment)
    {
        Write("app/package.json", "{}");
        Write("app/.npmrc", project);
        return NpmSettings.Load(Path.Combine(_root, "app"), Write("home/.npmrc", user), "", Environment(environment));
    }

    [Fact]
    public void TheSourceWithTheHighestPrecedenceDecidesForCaAndCafileTogether()
    {
        var a = Write("a.pem", _a);
        var b = Write("b.pem", _b);

        Roots(Load("", "cafile=" + a)).Should().Equal("A");
        Roots(Load("cafile=" + b, "cafile=" + a)).Should().Equal("B");
        Roots(Load("cafile=" + b, "ca=" + Quoted(_a))).Should().Equal("B");
        Roots(Load("ca=" + Quoted(_b), "cafile=" + a)).Should().Equal("B");
        Roots(Load("cafile=" + b, "", ("NPM_CONFIG_CAFILE", a))).Should().Equal("A");
        Roots(Load("cafile=" + b, "", ("npm_config_ca", _a))).Should().Equal("A");
        Roots(Load($"cafile={b}\nca={Quoted(_a)}", "")).Should().BeEquivalentTo("A", "B");

        // null and nothing take a setting of a lower precedence back
        Roots(Load("ca=null", "cafile=" + a)).Should().BeEmpty();
        Roots(Load("cafile=", "cafile=" + a)).Should().BeEmpty();
        Load("cafile=null", "").Errors.Should().BeEmpty();
    }

    [Fact]
    public void RepeatedCasAreJoinedAsNpmsReaderDoes()
    {
        Roots(Load($"ca[]={Quoted(_a)}\nca[]={Quoted(_b)}", "")).Should().Equal("A", "B");
        Roots(Load($"ca={Quoted(_a)}\nca[]={Quoted(_b)}", "")).Should().Equal("A", "B");
        Roots(Load($"ca[]={Quoted(_a)}\nca={Quoted(_b)}", "")).Should().Equal("A", "B");
        Roots(Load($"ca={Quoted(_a)}\nca={Quoted(_b)}", "")).Should().Equal("B");
        Roots(Load($"[section]\nca={Quoted(_a)}", "")).Should().BeEmpty();
    }

    [Fact]
    public void VariablesAndRelativeAndHomePathsAreResolved()
    {
        Write("app/certs/a.pem", _a);
        Write("home/b.pem", _b);
        var home = Path.Combine(_root, "home");

        Roots(Load("cafile=certs/a.pem", "")).Should().Equal("A");
        Roots(Load("cafile=${CERTS}/a.pem", "", ("CERTS", "certs"))).Should().Equal("A");
        Roots(Load("ca=${CORP_CA}", "", ("CORP_CA", _a))).Should().Equal("A");
        Roots(Load("cafile=~/b.pem", "", ("HOME", home), ("USERPROFILE", home))).Should().Equal("B");

        var unset = Load("cafile=${CERTS}/a.pem\n//reg.test/:cafile=${CERTS}/a.pem", "ca=" + Quoted(_b));
        Roots(unset).Should().BeEmpty();
        unset.Errors.Should().ContainSingle().Which.Should().Contain("CERTS is not set");
    }

    [Fact]
    public void AScopedCafileIsFoundByWalkingUpTheUrlOfAnHttpsRequest()
    {
        var a = Write("a.pem", _a);
        var b = Write("b.pem", _b);
        var settings = Load($"cafile={a}\n//REG.test/npm/:cafile={b}", "");

        settings.Errors.Should().BeEmpty();
        Roots(settings).Should().Equal("B");
        Roots(settings, new Uri("https://reg.test/npm/@s%2Fpkg/1.0.0")).Should().Equal("B");
        Roots(settings, new Uri("https://reg.test/npm/../other/x")).Should().Equal("A");
        Roots(settings, new Uri("https://reg.test:8443/npm/x")).Should().Equal("A");
        Roots(settings, new Uri("https://reg.test.evil.test/npm/x")).Should().Equal("A");
        settings.AuthoritiesFor(new Uri("http://reg.test/npm/x")).Should().BeNull("http has no certificate");
    }

    [Fact]
    public void OnlyACaIsATrustAnchorAndTheKeyTellsSetsApart()
    {
        var server = Pem("Server", authority: false);
        var signsNothing = Pem("SignsNothing", authority: true, X509KeyUsageFlags.DigitalSignature);
        var all = Load("cafile=" + Write("all.pem", _a + "\n" + server + "\n" + signsNothing), "");

        Roots(all).Should().Equal("A");
        all.AuthoritiesFor(Registry)!.Servers.Should().HaveCount(2);

        var ab = Load("cafile=" + Write("ab.pem", _a + "\n" + _b), "").AuthoritiesFor(Registry)!.Key;
        var ba = Load("cafile=" + Write("ba.pem", _b + "\n" + _a), "").AuthoritiesFor(Registry)!.Key;
        var a = Load("cafile=" + Write("ab.pem", _a), "").AuthoritiesFor(Registry)!.Key;
        ab.Should().Be(ba).And.NotBe(a);
    }

    [Fact]
    public void ACaThatCannotBeReadIsNamedWithItsOrigin()
    {
        var settings = Load("ca=\"no certificate\"", "");

        settings.AuthoritiesFor(Registry).Should().BeNull();
        settings
            .Errors.Should()
            .Equal(
                $"ca in {Path.Combine(_root, "app", ".npmrc")} holds no certificate in PEM form; it adds no trusted CA"
            );
    }

    [Fact]
    public void AFileTooLargeIsNotRead()
    {
        var file = Path.Combine(_root, "large.pem");
        using (var stream = File.Create(file))
        {
            stream.SetLength(5 * 1024 * 1024);
        }

        Load("cafile=" + file, "").Errors.Should().ContainSingle().Which.Should().Contain("larger than 4 MiB");
    }
}
