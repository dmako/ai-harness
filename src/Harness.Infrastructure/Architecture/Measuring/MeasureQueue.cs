using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>What the background measurer does about a project now.</summary>
public enum MeasureState
{
    /// <summary>Nothing: the project is not asked for, or no measurer runs.</summary>
    None,

    /// <summary>The project waits for its turn.</summary>
    Queued,

    /// <summary>The project's files are being asked.</summary>
    Asking,
}

/// <summary>A project whose files wait to be measured.</summary>
public sealed record MeasureRequest(string ProjectId, string Root);

/// <summary>
/// The projects waiting for the machine's background measurer (TASK-0301), a file each in &lt;global config
/// dir&gt;/measuring: &lt;project id&gt;.request, so that any number of syncs of a project ask for it once, becomes
/// &lt;project id&gt;.taken while it is measured, and &lt;project id&gt;.cancel asks to stop that. The files outlive the
/// measurer: what a crash, an update or a restart of the computer cut short is taken up by the next one.
/// </summary>
public sealed class MeasureQueue(string directory)
{
    private const string Request = ".request";
    private const string Taken = ".taken";
    private const string Cancel = ".cancel";

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>The measurer's own files: its lock, record and log.</summary>
    public BackgroundServerFiles Measurer => new(Directory, "measure");

    public static MeasureQueue For(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "measuring"));

    public void Add(MeasureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        SharedServerFiles.WriteAtomically(
            PathOf(request.ProjectId, Request),
            new JsonObject { ["project"] = request.ProjectId, ["root"] = request.Root }.ToJsonString()
        );
    }

    /// <summary>Whether a project waits.</summary>
    public bool Any() => Requests().Length > 0;

    /// <summary>The project that waits longest, now taken; null when none does.</summary>
    public MeasureRequest? Take()
    {
        foreach (var file in Requests())
        {
            var id = Path.GetFileNameWithoutExtension(file.Name);
            try
            {
                BackgroundServerFiles.Delete(PathOf(id, Cancel));
                File.Move(file.FullName, PathOf(id, Taken), overwrite: true);
                var root = (JsonNode.Parse(StorageFiles.ReadText(PathOf(id, Taken)) ?? "") as JsonObject)?[
                    "root"
                ]?.GetValue<string>();
                if (!string.IsNullOrEmpty(root))
                {
                    return new(id, root);
                }
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                // taken back meanwhile, or not a request
            }

            Done(id);
        }

        return null;
    }

    /// <summary>The taken project is finished with; one asked for meanwhile stays.</summary>
    public void Done(string projectId)
    {
        BackgroundServerFiles.Delete(PathOf(projectId, Taken));
        BackgroundServerFiles.Delete(PathOf(projectId, Cancel));
    }

    /// <summary>Every project a measurer took and did not finish waits again. Only while none runs, or by it.</summary>
    public void Recover()
    {
        foreach (var file in Files(Taken))
        {
            var request = Path.ChangeExtension(file.FullName, Request);
            try
            {
                if (File.Exists(request))
                {
                    file.Delete();
                }
                else
                {
                    file.MoveTo(request);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // the next measurer tries again
            }
        }
    }

    /// <summary>Asks for a project no more: it leaves the queue, or its measuring ends.</summary>
    public void Withdraw(string projectId)
    {
        BackgroundServerFiles.Delete(PathOf(projectId, Request));
        if (File.Exists(PathOf(projectId, Taken)))
        {
            SharedServerFiles.WriteAtomically(PathOf(projectId, Cancel), "");
        }
    }

    /// <summary>Whether the taken project is asked for no more.</summary>
    public bool Withdrawn(string projectId) => File.Exists(PathOf(projectId, Cancel));

    public MeasureState State(string projectId)
    {
        var taken = File.Exists(PathOf(projectId, Taken)) && !Withdrawn(projectId);
        if (!taken && !File.Exists(PathOf(projectId, Request)) || !Measurer.IsRunning())
        {
            return MeasureState.None;
        }

        return taken ? MeasureState.Asking : MeasureState.Queued;
    }

    /// <summary>The files that change when a project is asked for, taken or finished with.</summary>
    public IReadOnlyList<string> Watched(string projectId) => [PathOf(projectId, Request), PathOf(projectId, Taken)];

    private FileInfo[] Requests() => [.. Files(Request).OrderBy(file => file.LastWriteTimeUtc)];

    private FileInfo[] Files(string extension) =>
        System.IO.Directory.Exists(Directory) ? new DirectoryInfo(Directory).GetFiles("*" + extension) : [];

    private string PathOf(string projectId, string extension) =>
        projectId.Length > 0 && projectId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? Path.Combine(Directory, projectId + extension)
            : throw new ArgumentException("not a project id: " + projectId, nameof(projectId));
}
