namespace Harness.Ui.Api;

/// <summary>The architecture area: structure, stack, complexity, change coupling, package marks and findings' triage.</summary>
public sealed partial class HarnessApi
{
    public Task<StructureAnswer> StructureAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "structure"), UiJsonContext.Default.StructureAnswer, token);

    public Task<StackAnswer> StackAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "stack"), UiJsonContext.Default.StackAnswer, token);

    public Task<ComplexityAnswer> ComplexityAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "complexity"), UiJsonContext.Default.ComplexityAnswer, token);

    /// <summary>A page of one language's functions, most complex first: <paramref name="limit"/> from <paramref name="offset"/>.</summary>
    public Task<ComplexityAnswer> ComplexityAsync(
        string projectId,
        string language,
        int offset,
        int limit,
        CancellationToken token
    ) =>
        GetAsync(
            Project(
                projectId,
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"complexity?language={Uri.EscapeDataString(language)}&offset={offset}&limit={limit}"
                )
            ),
            UiJsonContext.Default.ComplexityAnswer,
            token
        );

    /// <summary>
    /// A page of the C# members that change state, highest level first: <paramref name="limit"/> from
    /// <paramref name="offset"/>, only those with <paramref name="scope"/> when given.
    /// </summary>
    public Task<SideEffectsAnswer> SideEffectsAsync(
        string projectId,
        int offset,
        int limit,
        string? scope,
        CancellationToken token
    ) =>
        GetAsync(
            Project(
                projectId,
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"side-effects?offset={offset}&limit={limit}"
                ) + (scope is { Length: > 0 } ? "&scope=" + Uri.EscapeDataString(scope) : "")
            ),
            UiJsonContext.Default.SideEffectsAnswer,
            token
        );

    /// <summary>Change coupling, asked from harness ui's own page: the partners may start providers.</summary>
    public async Task<CouplingAnswer> CouplingAsync(string projectId, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Project(projectId, "coupling"));
        request.Headers.Add("X-Harness-UI", "1");
        using var response = await SendAsync(request, token);
        await EnsureAsync(response, token);
        return System.Text.Json.JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(token),
            UiJsonContext.Default.CouplingAnswer
        ) ?? throw new HarnessApiException("coupling: empty answer");
    }

    /// <summary>
    /// Newer stable versions, deprecations and known vulnerabilities of these packages: name@version (NuGet) or
    /// npm:name@version (npm), pub:name@version (pub) each. With <paramref name="refresh"/> (Check now) their sources
    /// are asked again whatever harness has kept, which the server does only for harness ui's own page.
    /// </summary>
    public Task<PackageMarks> PackageMarksAsync(
        string projectId,
        IEnumerable<string> packages,
        CancellationToken token,
        bool refresh = false
    ) =>
        GetAsync(
            Project(
                projectId,
                (refresh ? "packages?refresh=1&packages=" : "packages?packages=")
                    + Uri.EscapeDataString(string.Join(',', packages))
            ),
            UiJsonContext.Default.PackageMarks,
            token,
            ownPage: refresh
        );

    /// <summary>One task to update the outdated or vulnerable ones of these packages, linked to them.</summary>
    public async Task<PackageTaskAnswer> PackageTaskAsync(
        string projectId,
        IReadOnlyList<string> packages,
        CancellationToken token
    )
    {
        var answer = await PostAsync(
            Project(projectId, "packages/task"),
            new PackageTaskRequest { Packages = packages },
            UiJsonContext.Default.PackageTaskRequest,
            token
        );
        return answer.ValueKind is System.Text.Json.JsonValueKind.Object
            ? System.Text.Json.JsonSerializer.Deserialize(answer, UiJsonContext.Default.PackageTaskAnswer)
                ?? throw new HarnessApiException("packages/task: empty answer")
            : throw new HarnessApiException("packages/task: empty answer");
    }

    /// <summary>
    /// Has the project's C# files that wait measured in the background (<paramref name="start"/>), or stops that.
    /// </summary>
    public Task MeasureAsync(string projectId, bool start, CancellationToken token) =>
        PostAsync(
            Project(projectId, "measuring"),
            new MeasuringRequest { Action = start ? "start" : "stop" },
            UiJsonContext.Default.MeasuringRequest,
            token
        );

    /// <summary>A finding's triage: mark (by design, with a reason), task (in a member), or unmark.</summary>
    public Task FindingAsync(string projectId, string action, FindingAction body, CancellationToken token) =>
        PostAsync(Project(projectId, "findings/" + action), body, UiJsonContext.Default.FindingAction, token);
}
