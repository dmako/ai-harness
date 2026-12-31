using System.ComponentModel;
using System.Text.Json.Nodes;
using Harness.Core.Memory;
using Harness.Core.Serialization;
using Harness.Core.Tasks;
using Harness.Core.Web;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;
using Harness.Infrastructure.Workspaces;
using Microsoft.Data.Sqlite;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService : IUiWriteApi
{
    public async Task<JsonNode?> WriteAsync(UiWriteRequest request, CancellationToken token)
    {
        try
        {
            var endpoint = request.Route.Endpoint;
            if (endpoint.StartsWith("/api/projects/{id}/", StringComparison.Ordinal))
            {
                return await WriteProjectAsync(request, token);
            }
            if (endpoint.StartsWith("/api/knowledge/", StringComparison.Ordinal))
            {
                return await WriteKnowledgeAsync(request, token);
            }
            if (endpoint is "/api/board-defaults")
            {
                return await SetBoardDefaultsAsync(request.Body, token);
            }
            if (endpoint is "/api/sidebar")
            {
                return await SetSidebarOrderAsync(request.Body, token);
            }
            if (endpoint is "/api/telemetry")
            {
                return await SetTelemetryAsync(request.Body, token);
            }
            if (endpoint is "/api/update/apply")
            {
                return await ApplyUpdateAsync(token);
            }
            if (endpoint.StartsWith("/api/scm", StringComparison.Ordinal))
            {
                return await WriteScmAsync(request, token);
            }
            if (endpoint is "/api/tools/{name}/setup")
            {
                return await SetUpToolAsync(request, token);
            }
            if (endpoint is "/api/tools/{name}/enabled")
            {
                return await SwitchToolAsync(request, token);
            }
            if (endpoint is "/api/tools/{name}/update")
            {
                return await UpdateToolAsync(request, token);
            }
            if (endpoint is "/api/tools/{name}/restart")
            {
                return await RestartToolAsync(request, token);
            }
            if (endpoint is "/api/shared-servers/{action}")
            {
                return await WriteSharedServerAsync(request, token);
            }
            return await WriteWorkspaceAsync(request, token);
        }
        catch (UiRequestException)
        {
            throw;
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException
            )
        {
            throw new UiRequestException(400, exception.Message);
        }
        catch (Exception exception) when (exception is SqliteException or TimeoutException or Win32Exception)
        {
            throw new UiRequestException(500, exception.Message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiRequestException(500, "operation timed out");
        }
        finally
        {
            catalog.Forget();
        }
    }

    private async Task<JsonNode?> WriteProjectAsync(UiWriteRequest request, CancellationToken token)
    {
        var route = request.Route;
        var endpoint = route.Endpoint["/api/projects/{id}/".Length..];
        if (endpoint is "rename")
        {
            return await RenameProjectAsync(request, token);
        }
        var project = await catalog.FindAsync(route.Value("id"), token);
        return endpoint switch
        {
            "board" => await SetBoardAsync(route.Value("id"), request.Body, token),
            "fix" => await FixAsync(project, request.Body, token),
            "measuring" => await MeasuringAsync(project, request.Body, token),
            "helm/download" => await HelmDownloadAsync(project, request, token),
            "tasks/{tid}/agents" => await StartAgentAsync(project, request, token),
            "agents/{key}/{action}" => await AgentCommandAsync(project, request, token),
            "scm/choice" or "scm/test" => await WriteProjectScmAsync(project, request, token),
            _ => await WriteProjectDatabaseAsync(project, endpoint, request, token),
        };
    }

    private async Task<JsonNode?> RenameProjectAsync(UiWriteRequest request, CancellationToken token)
    {
        var fields = new UiWriteBody(request.Body, "name", "title");
        if (fields.Optional("name") is null && fields.Optional("title") is null)
        {
            throw new UiRequestException(400, "give a name or a title");
        }
        var renamed = await lifecycle.Registry.RenameAsync(
            request.Route.Value("id"),
            fields.Optional("name"),
            fields.Optional("title"),
            token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["project_id"] = request.Route.Value("id"),
                ["name"] = WorkspaceStore.ShortName(renamed),
                ["title"] = UiProjectCatalog.Text(renamed, "title"),
            }
        );
    }

    // The writes to the project's database: knowledge, tasks, blueprints and findings.
    private async Task<JsonNode?> WriteProjectDatabaseAsync(
        JsonObject project,
        string endpoint,
        UiWriteRequest request,
        CancellationToken token
    )
    {
        using var database = Open(project, tasks: true);
        var root = UiProjectCatalog.Text(project, "root");
        var human = await HumanActor.ForProjectAsync(root, token);
        var memoryWrite =
            endpoint.StartsWith("memories", StringComparison.Ordinal)
            || endpoint.StartsWith("proposals/", StringComparison.Ordinal);
        var written = memoryWrite
            ? await WriteProjectMemoryAsync(project, database, root, endpoint, request, human, token)
            : await WriteProjectPlanAsync(project, database, endpoint, request, human, token);
        if (
            endpoint
            is "memories/{mid}/supersede"
                or "memories/{mid}/retire"
                or "memories/{mid}/promote"
                or "proposals/{pid}/approve"
        )
        {
            PublishSharedKnowledge(database, root, token);
        }

        return written;
    }

    // a correction or retirement of a PROJECT memory rewrites or removes its shared entry
    private static void PublishSharedKnowledge(HarnessDatabase database, string root, CancellationToken token)
    {
        try
        {
            SharedKnowledgeSync.Publish(database, root, token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { /* The next knowledge write or sync tries again. */
        }
    }

    private async Task<JsonNode?> WriteProjectMemoryAsync(
        JsonObject project,
        HarnessDatabase database,
        string root,
        string endpoint,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var store = new MemoryStore(database);
        return endpoint switch
        {
            "memories" => AddMemory(store, request.Body, human, token),
            "memories/{mid}/share" or "memories/{mid}/withdraw" => await ShareMemoryAsync(
                database,
                root,
                request,
                human,
                token
            ),
            "memories/{mid}/keep" => KeepMemory(store, request, human, token),
            "memories/{mid}/supersede" => CorrectMemory(
                store,
                request.Route.Value("mid"),
                request.Body,
                null,
                human,
                token
            ),
            "memories/{mid}/retire" => RetireMemory(
                store,
                request.Route.Value("mid"),
                request.Body,
                null,
                human,
                token
            ),
            "memories/{mid}/promote" => await PromoteAsync(project, database, request, human, token),
            "proposals/{pid}/approve" => ApproveMemory(store, request.Route.Value("pid"), request.Body, human, token),
            "proposals/{pid}/reject" => RejectMemory(store, request.Route.Value("pid"), request.Body, human, token),
            _ => throw new UiRequestException(404, "unknown endpoint"),
        };
    }

    private async Task<JsonNode?> WriteProjectPlanAsync(
        JsonObject project,
        HarnessDatabase database,
        string endpoint,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var route = request.Route;
        return endpoint switch
        {
            "tasks/{tid}/delete" => DeleteTask(database, request, token),
            "tasks/{tid}/defer" => DeferTask(database, request, human, token),
            "tasks/{tid}/resume" => ResumeTask(database, request, human, token),
            "tasks/{tid}/blueprint" => UiJson.Node(
                new JsonObjectMap
                {
                    ["task"] = TaskViews.Task(
                        new TaskStore(database).MoveToBlueprint(
                            route.Value("tid"),
                            new UiWriteBody(request.Body, "blueprint").Text("blueprint"),
                            human,
                            token
                        )
                    ),
                }
            ),
            "tasks" => CreateTask(database, request.Body, human, token),
            "tasks/{tid}/edit" => EditTask(database, request, human, token),
            "blueprints" => SaveBlueprint(database, null, request.Body, token),
            "blueprints/{bid}/edit" => SaveBlueprint(database, route.Value("bid"), request.Body, token),
            "blueprints/{bid}/remove" => RemoveBlueprint(database, request, human, token),
            "blueprints-order" => UiJson.Node(
                new JsonObjectMap
                {
                    ["blueprints"] = new TaskStore(database)
                        .ReorderBlueprints(new UiWriteBody(request.Body, "order").List("order"), token)
                        .Select(TaskViews.Blueprint),
                }
            ),
            "blueprint-proposals/{pid}/approve" => ApproveBlueprint(database, request, human, token),
            "blueprint-proposals/{pid}/reject" => UiJson.Node(
                new JsonObjectMap
                {
                    ["proposal"] = TaskViews.BlueprintProposal(
                        new TaskStore(database).RejectBlueprint(
                            route.Value("pid"),
                            new UiWriteBody(request.Body, "note").Text("note"),
                            human,
                            token
                        )
                    ),
                }
            ),
            "task-proposals/{pid}/approve" => ApproveTask(database, request, human, token),
            "task-proposals/{pid}/reject" => RejectTask(database, request, human, token),
            "findings/{action}" => await TriageProjectAsync(project, database, request, human, token),
            "packages/task" => await PackageTaskAsync(project, database, request, human, token),
            "arch-proposals/{pid}/approve" => await ApproveFindingAsync(project, database, request, human, token),
            "arch-proposals/{pid}/reject" => UiJson.Node(
                new JsonObjectMap
                {
                    ["proposal"] = new FindingStore(database).Decide(
                        route.Value("pid"),
                        "rejected",
                        human,
                        new UiWriteBody(request.Body, "note").Text("note"),
                        token: token
                    ),
                }
            ),
            _ => throw new UiRequestException(404, "unknown endpoint"),
        };
    }

    // A memory a Git change removed from project knowledge stays as a local one; the body is empty.
    private static JsonNode? KeepMemory(
        MemoryStore store,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        _ = new UiWriteBody(request.Body);
        var memory = store.KeepLocal(request.Route.Value("mid"), human, token);
        return UiJson.Node(new JsonObjectMap { ["memory"] = MemoryViews.Memory(memory) });
    }

    // Sharing writes .harness/knowledge.toml at once; committing it stays with Git. The body is empty.
    private static async Task<JsonNode?> ShareMemoryAsync(
        HarnessDatabase database,
        string root,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        _ = new UiWriteBody(request.Body);
        var id = request.Route.Value("mid");
        var shared = request.Route.Endpoint.EndsWith("/share", StringComparison.Ordinal);
        var memory = shared
            ? SharedKnowledgeSync.Share(database, root, id, human, token)
            : SharedKnowledgeSync.Withdraw(database, root, id, human, token);
        // a rule ignoring the file keeps it from the team: say so where the author shared it
        var rule = shared ? await SharedKnowledgeSync.IgnoreRuleAsync(root, token) : "";
        return UiJson.Node(
            new JsonObjectMap
            {
                ["memory"] = MemoryViews.Memory(memory),
                ["shared"] = shared ? SharedState.Project : SharedState.Local,
                ["warning"] = rule.Length is 0 ? null : SharedKnowledgeSync.Ignored(rule),
                ["fix"] = rule.Length is 0 ? null : SharedKnowledgeSync.IgnoreFix,
            }
        );
    }

    // Deleting a task is harness ui's only; the body is empty.
    private static JsonNode? DeleteTask(HarnessDatabase database, UiWriteRequest request, CancellationToken token)
    {
        _ = new UiWriteBody(request.Body);
        new TaskStore(database).DeleteTask(request.Route.Value("tid"), token);
        return UiJson.Node(new JsonObjectMap { ["deleted"] = request.Route.Value("tid") });
    }

    // Deferring and bringing back are the store's own steps behind 'harness tasks defer' and 'ready', made by the same
    // actor, so the status is checked in their transaction and the audit trail reads the same.
    private static JsonNode? DeferTask(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    ) =>
        ChangedTask(
            new TaskStore(database).Defer(
                request.Route.Value("tid"),
                new TaskActor(human, Privileged: true),
                new UiWriteBody(request.Body, "reason").Text("reason"),
                token
            )
        );

    private static JsonNode? ResumeTask(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        _ = new UiWriteBody(request.Body);
        return ChangedTask(
            new TaskStore(database).Resume(request.Route.Value("tid"), new TaskActor(human, Privileged: true), token)
        );
    }

    private static JsonNode? ChangedTask(TaskRecord task) =>
        UiJson.Node(new JsonObjectMap { ["task"] = TaskViews.Task(task) });

    private static JsonNode? CorrectMemory(
        MemoryStore store,
        string id,
        JsonObject body,
        MemoryScope? scope,
        string human,
        CancellationToken token
    )
    {
        var fields = scope is null
            ? new UiWriteBody(body, "content", "reason")
            : new UiWriteBody(body, "level", "content", "reason");
        if (string.IsNullOrWhiteSpace(fields.Text("content")) || string.IsNullOrWhiteSpace(fields.Text("reason")))
        {
            throw new UiRequestException(400, "a correction needs the new content and a reason");
        }
        var result = store.Supersede(
            id,
            new()
            {
                Content = fields.Text("content"),
                SupersedeReason = fields.Text("reason"),
                Source = new("user", "harness ui correction", human),
            },
            token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["status"] = result.Status,
                ["memory"] = MemoryViews.Memory(result.Memory! with { Scope = scope ?? result.Memory.Scope }),
            }
        );
    }

    private static JsonNode? RetireMemory(
        MemoryStore store,
        string id,
        JsonObject body,
        MemoryScope? scope,
        string human,
        CancellationToken token
    )
    {
        var fields = scope is null
            ? new UiWriteBody(body, "reason")
            : new UiWriteBody(body, "level", "content", "reason");
        var memory = store.Retire(id, human, fields.Text("reason"), token);
        return UiJson.Node(
            new JsonObjectMap { ["memory"] = MemoryViews.Memory(memory with { Scope = scope ?? memory.Scope }) }
        );
    }

    private static JsonObject? ApproveMemory(
        MemoryStore store,
        string id,
        JsonObject body,
        string human,
        CancellationToken token
    )
    {
        var fields = new UiWriteBody(body, "content", "supersedes", "keep_both", "note");
        var result = store.Approve(
            id,
            new()
            {
                Content = fields.Text("content"),
                Supersedes = fields.List("supersedes"),
                KeepBoth = fields.Flag("keep_both"),
                Note = fields.Text("note"),
                By = human,
            },
            token
        );
        var view = UiJson
            .Node(
                new JsonObjectMap
                {
                    ["status"] = result.Status,
                    ["proposal"] = MemoryViews.Proposal(result.Proposal),
                    ["similar"] = result.Similar.Count is 0
                        ? null
                        : result.Similar.Select(MemoryViews.Similar).ToArray(),
                }
            )!
            .AsObject();
        if (result.Memory is not null)
        {
            view["memory"] = UiJson.Node(MemoryViews.Memory(result.Memory));
        }
        return view;
    }

    private static JsonNode? RejectMemory(
        MemoryStore store,
        string id,
        JsonObject body,
        string human,
        CancellationToken token
    ) =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["proposal"] = MemoryViews.Proposal(
                    store.Reject(id, human, new UiWriteBody(body, "note").Text("note"), token)
                ),
            }
        );

    private static TaskDefinition TaskForm(JsonObject body)
    {
        var fields = new UiWriteBody(
            body,
            "id",
            "prefix",
            "title",
            "goal",
            "type",
            "priority",
            "blueprint",
            "depends_on",
            "acceptance",
            "scope"
        );
        return new()
        {
            Id = fields.Text("id"),
            Title = fields.Text("title"),
            Goal = fields.Text("goal").Trim(),
            Type = fields.Text("type").Trim(),
            Priority = fields.Text("priority").Trim(),
            Blueprint = fields.Text("blueprint").Trim(),
            DependsOn = fields
                .List("depends_on")
                .Select(TaskWorkflow.NormalizeDependency)
                .Where(s => s.Length > 0)
                .ToArray(),
            Acceptance = Clean(fields.List("acceptance")),
            Scope = Clean(fields.List("scope")),
        };
    }

    private static string Prefix(JsonObject body) =>
        body.FirstOrDefault(p => p.Key.Equals("prefix", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>()
        ?? "";

    private static string[] Clean(IEnumerable<string> strings) =>
        strings.Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

    private static JsonNode? CreateTask(
        HarnessDatabase database,
        JsonObject body,
        string human,
        CancellationToken token
    ) =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["task"] = TaskViews.Task(
                    new TaskStore(database).Create(
                        TaskForm(body),
                        Prefix(body),
                        new(human, "ui", "added in harness ui"),
                        token
                    )
                ),
            }
        );

    private static JsonNode? EditTask(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    ) =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["task"] = TaskViews.Task(
                    new TaskStore(database).Edit(request.Route.Value("tid"), TaskForm(request.Body), human, token)
                ),
            }
        );

    // A new blueprint (id null) gives its id; an edited one keeps it.
    private static JsonNode? SaveBlueprint(
        HarnessDatabase database,
        string? id,
        JsonObject body,
        CancellationToken token
    )
    {
        var fields = id is null
            ? new UiWriteBody(body, "id", "title", "goal", "exit", "notes", "color")
            : new UiWriteBody(body, "title", "goal", "exit", "notes", "color");
        BlueprintDefinition definition = new(
            id ?? fields.Text("id"),
            fields.Text("title"),
            fields.Text("goal"),
            Clean(fields.List("exit")),
            fields.Text("notes"),
            fields.Text("color")
        );
        var store = new TaskStore(database);
        var saved = id is null
            ? store.CreateBlueprint(definition, "ui", token)
            : store.EditBlueprint(id, definition, "ui", token);
        return UiJson.Node(new JsonObjectMap { ["blueprint"] = saved.Id });
    }

    // The proposed blueprint as proposed, or as the author restated it ("edit": id for a new one, title, goal,
    // exit, notes).
    private static JsonNode? ApproveBlueprint(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var body = new UiWriteBody(request.Body, "edit", "same_name");
        var edit = body.Object("edit");
        BlueprintDefinition? definition = null;
        if (edit is not null)
        {
            var fields = new UiWriteBody(edit, "id", "title", "goal", "exit", "notes", "color");
            definition = new(
                fields.Text("id"),
                fields.Text("title"),
                fields.Text("goal"),
                Clean(fields.List("exit")),
                fields.Text("notes"),
                fields.Text("color")
            );
        }

        // same_name: merge into the blueprint already titled so, or create a separate one (the author chooses)
        var approved = new TaskStore(database).ApproveBlueprint(
            request.Route.Value("pid"),
            definition,
            human,
            body.Text("same_name"),
            token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["proposal"] = TaskViews.BlueprintProposal(approved.Proposal),
                ["blueprint"] = approved.Blueprint.Id,
            }
        );
    }

    private static JsonNode? RemoveBlueprint(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var fields = new UiWriteBody(request.Body, "tasks", "move_to");
        var tasks = fields.Text("tasks") switch
        {
            "" => BlueprintTasks.Keep,
            "move" => BlueprintTasks.Move,
            "delete" => BlueprintTasks.Delete,
            var other => throw new UiRequestException(400, "tasks must be move or delete, not " + other),
        };
        var removed = new TaskStore(database).RemoveBlueprint(
            request.Route.Value("bid"),
            tasks,
            fields.Text("move_to"),
            human,
            token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["blueprint"] = removed.Id,
                ["moved"] = removed.Moved,
                ["deleted"] = removed.Deleted,
                ["unlinked"] = removed.Unlinked,
            }
        );
    }

    private static JsonNode? ApproveTask(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var edit = new UiWriteBody(request.Body, "task").Object("task");
        var result = new TaskStore(database).Approve(
            request.Route.Value("pid"),
            edit is null ? null : TaskForm(edit),
            edit is null ? "" : Prefix(edit),
            human,
            token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["proposal"] = TaskViews.Proposal(result.Proposal),
                ["task"] = TaskViews.Task(result.Task),
            }
        );
    }

    private static JsonNode? RejectTask(
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    ) =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["proposal"] = TaskViews.Proposal(
                    new TaskStore(database).Reject(
                        request.Route.Value("pid"),
                        new UiWriteBody(request.Body, "note").Text("note"),
                        human,
                        token
                    )
                ),
            }
        );

    private async Task<JsonNode?> WriteKnowledgeAsync(UiWriteRequest request, CancellationToken token)
    {
        var adding = request.Route.Endpoint is "/api/knowledge/memories";
        var fields = adding
            ? new UiWriteBody(request.Body, "level", "type", "content", "source_ref", "SourceRef")
            : new UiWriteBody(request.Body, "level", "content", "reason");
        var scope = Wider(fields.Text("level"));
        var type = adding ? MemoryText.ParseType(fields.Text("type")) : "";
        var path = Levels.KnowledgePath(Levels.Load(), scope);
        if (!adding && !File.Exists(path))
        {
            throw new UiRequestException(400, "nothing is recorded at " + scope);
        }
        var human = await HumanAtAsync(scope, token);
        using var database = Levels.OpenLevel(Levels.Load(), scope, "", token);
        var store = new MemoryStore(database);
        if (!adding)
        {
            return request.Route.Endpoint.EndsWith("/retire", StringComparison.Ordinal)
                ? RetireMemory(store, request.Route.Value("mid"), request.Body, scope, human, token)
                : CorrectMemory(store, request.Route.Value("mid"), request.Body, scope, human, token);
        }
        // source_ref as every other write names it (SourceRef as this endpoint first took it)
        var given = fields.Text("source_ref") is { Length: > 0 } snake ? snake : fields.Text("SourceRef");
        var reference = string.IsNullOrWhiteSpace(given) ? "harness ui" : given;
        var result = store.Put(
            new()
            {
                Type = type,
                Content = fields.Text("content"),
                Source = new("user", reference, human),
            },
            token
        );
        JsonObject view = new()
        {
            ["status"] = result.Status,
            ["similar"] = result.Similar.Count is 0
                ? null
                : UiJson.Node(
                    result.Similar.Select(s => MemoryViews.Memory(s.Memory with { Scope = scope })).ToArray()
                ),
        };
        if (result.Memory is not null)
        {
            view["memory"] = UiJson.Node(MemoryViews.Memory(result.Memory with { Scope = scope }));
        }
        return view;
    }

    /// <summary>
    /// The human writing at a wider level: a workspace's as in its first member in git, the user level's as the
    /// operating system knows them (TASK-0233).
    /// </summary>
    private async Task<string> HumanAtAsync(MemoryScope scope, CancellationToken token)
    {
        if (scope.Kind is not "workspace")
        {
            return HumanActor.Current();
        }

        IReadOnlyList<string> roots;
        try
        {
            roots = Workspaces.Resolve(Workspaces.Find(scope.Value).Members).Select(member => member.Root).ToArray();
        }
        catch (InvalidOperationException)
        {
            roots = []; // a level left by a removed workspace
        }

        return await HumanActor.ForWorkspaceAsync(roots, token);
    }

    private static MemoryScope Wider(string level)
    {
        var scope = MemoryScope.Parse(level);
        return scope.Wider ? scope : throw new UiRequestException(400, "level must be user or workspace:<name>");
    }

    private async Task<JsonNode?> PromoteAsync(
        JsonObject project,
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var fields = new UiWriteBody(request.Body, "to", "dry_run", "force");
        var scope = Wider(fields.Text("to"));
        MemoryPromotion result;
        if (fields.Flag("dry_run"))
        {
            var memory = new MemoryStore(database).Get(request.Route.Value("mid"), token);
            if (!memory.Current(new(DateTimeOffset.UtcNow)))
            {
                throw new UiRequestException(400, memory.Id + " is not current (superseded or retired)");
            }
            if (memory.Scope != MemoryScope.Project)
            {
                throw new UiRequestException(
                    400,
                    memory.Id + " applies to " + memory.Scope + " only; promote project-wide memories"
                );
            }
            _ = Levels.KnowledgePath(Levels.Load(), scope);
            var holds = KnowledgeLevels.Across(
                Levels.OtherProjects(
                    UiProjectCatalog.Text(project, "id"),
                    scope.Kind is "workspace" ? scope.Value : null
                ),
                s => s.Similar(memory.Type, memory.Content, token).Select(m => m.Memory).ToArray(),
                token
            );
            result = new(memory, scope.ToString(), holds, "would_create");
        }
        else
        {
            var service = new MemoryService(_ => Task.FromResult(database), Levels, _ => Task.FromResult(""));
            result = await service.PromoteAsync(request.Route.Value("mid"), scope, human, fields.Flag("force"), token);
        }
        var view = UiJson
            .Node(
                new JsonObjectMap
                {
                    ["from"] = MemoryViews.Memory(result.From),
                    ["level"] = result.Level,
                    ["holds_in"] = result.HoldsIn.Select(MemoryViews.Found).ToArray(),
                    ["status"] = result.Status,
                    ["retired"] = result.Retired,
                }
            )!
            .AsObject();
        if (result.Memory is not null)
        {
            view["memory"] = UiJson.Node(MemoryViews.Memory(result.Memory));
        }
        if (result.SimilarAtLevel.Count > 0)
        {
            view["similar_at_level"] = UiJson.Node(result.SimilarAtLevel);
        }
        return view;
    }
}
