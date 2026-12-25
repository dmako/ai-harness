using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Harness.Infrastructure.Architecture.Helm.Download;

namespace Harness.Integration.Registries;

/// <summary>Small packed charts made for a test, and an index that offers one.</summary>
internal static class ChartFiles
{
    /// <summary>A chart whose template <c>name.at</c> gives its version.</summary>
    public static byte[] Pack(string name, string version)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            Add(tar, $"{name}/Chart.yaml", $"name: {name}\nversion: {version}\ntype: library\n");
            Add(tar, $"{name}/templates/_a.tpl", "{{ define \"" + name + ".at\" }}" + version + "{{ end }}");
        }

        return output.ToArray();
    }

    /// <summary>Puts a classic repository with one chart at a path of a server.</summary>
    public static void Repository(ChartServer server, string path, string name, string version)
    {
        var archive = Pack(name, version);
        server.Serve(
            path + "/index.yaml",
            $"entries:\n  {name}:\n  - version: {version}\n    digest: {HelmChartCache.DigestOf(archive)}\n    urls: [{name}-{version}.tgz]\n"
        );
        server.Serve($"{path}/{name}-{version}.tgz", archive);
    }

    private static void Add(TarWriter tar, string name, string text) =>
        tar.WriteEntry(
            new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
            }
        );
}
