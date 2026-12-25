using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>
/// Functions that give something else every time in Helm: passwords, keys, certificates. harness gives the same marked
/// placeholder every time, so that two renders can be compared and nobody takes the value for a real one.
/// </summary>
internal static partial class HelmFunctions
{
    private const string Mark = "PLACEHOLDER";

    private static void AddRandom(Dictionary<string, HelmFunction> table)
    {
        table.AddRandom("randAlphaNum", "i", (frame, given) => Filler(given.Int(0), Mark, frame));
        table.AddRandom("randAlpha", "i", (frame, given) => Filler(given.Int(0), Mark, frame));
        table.AddRandom("randAscii", "i", (frame, given) => Filler(given.Int(0), Mark, frame));
        table.AddRandom("randNumeric", "i", (frame, given) => Filler(given.Int(0), "0", frame));
        table.AddRandom(
            "randInt",
            "ii",
            (_, given) => given.Int(1) > given.Int(0) ? given[0] : throw Bad("invalid argument to Intn")
        );
        table.AddRandom(
            "randBytes",
            "i",
            (frame, given) =>
                given.Int(0) < 0
                    ? throw Bad("makeslice: len out of range")
                    : Encoded(Filler(given.Int(0), Mark, frame), frame.Budget)
        );
        table.AddRandom("shuffle", "s", (_, given) => given[0]);
        table.AddRandom("uuidv4", "", (_, _) => "00000000-0000-4000-8000-000000000000");
        table.AddRandom("bcrypt", "s", (_, _) => Hash());
        table.AddRandom(
            "htpasswd",
            "ss",
            (_, given) =>
                given.Str(0).Contains(':', StringComparison.Ordinal)
                    ? $"invalid username: {given.Str(0)}"
                    : $"{given.Str(0)}:{Hash()}"
        );
        table.AddRandom(
            "genPrivateKey",
            "s",
            (_, given) =>
                given[0] switch
                {
                    "" or "rsa" => Pem("RSA PRIVATE KEY"),
                    "dsa" => Pem("DSA PRIVATE KEY"),
                    "ecdsa" => Pem("EC PRIVATE KEY"),
                    "ed25519" => Pem("PRIVATE KEY"),
                    _ => "Unknown type " + given[0],
                }
        );
        table.AddRandom("genCA", "si", (_, _) => Certificate());
        table.AddRandom("genCAWithKey", "sis", (_, _) => Certificate());
        table.AddRandom("genSelfSignedCert", "saai", (_, _) => Certificate());
        table.AddRandom("genSelfSignedCertWithKey", "saais", (_, _) => Certificate());
        table.AddRandom("genSignedCert", "saaia", (_, given) => Signed(given[4]));
        table.AddRandom("genSignedCertWithKey", "saaias", (_, given) => Signed(given[4]));
    }

    private static void AddRandom(
        this Dictionary<string, HelmFunction> table,
        string name,
        string kinds,
        Func<TemplateRun.Frame, object?[], object?> body
    ) =>
        table.Add(
            name,
            kinds,
            (frame, given) =>
            {
                frame.Run.Placeholders.Add(name);
                return body(frame, given);
            }
        );

    /// <summary>As many letters as asked for; none for a count below one, as in Sprig.</summary>
    private static string Filler(long count, string text, TemplateRun.Frame frame)
    {
        if (count < 1)
        {
            return "";
        }

        frame.Budget.Charge(count);
        return new StringBuilder().Insert(0, text, (int)(count / text.Length) + 1).ToString(0, (int)count);
    }

    /// <summary>The length and beginning of a bcrypt hash.</summary>
    private static string Hash() => "$2a$10$" + (Mark + new string('.', 53))[..53];

    private static string Pem(string what) =>
        $"-----BEGIN {what}-----\n{Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Mark} BY HARNESS"))}\n-----END {what}-----\n";

    private static GoStruct Certificate() =>
        new(
            "sprig.certificate",
            [new("Cert", "Cert", Pem("CERTIFICATE"), false), new("Key", "Key", Pem("RSA PRIVATE KEY"), false)]
        );

    private static GoStruct Signed(object? authority) =>
        authority is GoStruct { TypeName: "sprig.certificate" }
            ? Certificate()
            : throw Bad("wrong type for value; expected sprig.certificate");
}
