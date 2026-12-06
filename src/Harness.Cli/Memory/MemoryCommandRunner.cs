using System.Globalization;
using System.Text.Json;
using Harness.Core.Memory;
using Harness.Core.Serialization;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;

namespace Harness.Cli.Memory;

internal sealed class MemoryCommandRunner(ProjectLifecycle lifecycle, TextWriter output, CliErrorOutput error)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<int> MemoryAsync(string verb, MemoryIdSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var target = settings is MemoryPromoteSettings promotion ? PromotionTarget(promotion) : null;
            var location = await lifecycle.LocateAsync(settings.Project, cancellationToken: cancellationToken);
            using var database = Open(location, cancellationToken);
            var service = Service(database, location);
            // reads record no one: git is asked only for a write
            var human =
                settings is MemoryPromoteSettings or MemoryRetireSettings || verb is "share" or "withdraw"
                    ? await HumanActor.ForProjectAsync(location.Root, cancellationToken)
                    : "";
            if (settings is MemoryPromoteSettings promote)
            {
                return await PromoteAsync(service, promote, target!, human, cancellationToken);
            }

            if (verb is "share" or "withdraw")
            {
                return await ShareAsync(service, location.Root, verb, settings, human, cancellationToken);
            }

            var detail = settings is MemoryRetireSettings retire
                ? await service.RetireAsync(settings.Id, human, retire.Reason, cancellationToken)
                : await service.ReadCliAsync(settings.Id, cancellationToken);
            if (settings.Json)
            {
                await JsonAsync(MemoryViews.Detail(detail));
            }
            else
            {
                await PrintDetailAsync(detail);
            }

            return 0;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            await error.Writer.WriteLineAsync($"harness memory {verb}: {exception.Message}", CancellationToken.None);
            return 1;
        }
    }

    public async Task<int> ProposalAsync(string verb, InspectSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var location = await lifecycle.LocateAsync(settings.Project, cancellationToken: cancellationToken);
            using var database = Open(location, cancellationToken);
            var store = new MemoryStore(database);
            var code = await (
                verb switch
                {
                    "list" => ListProposalsAsync((ProposalListSettings)settings, store, cancellationToken),
                    "show" => ShowProposalAsync((MemoryIdSettings)settings, store, cancellationToken),
                    "approve" => ApproveProposalAsync(
                        (ProposalApproveSettings)settings,
                        store,
                        await HumanActor.ForProjectAsync(location.Root, cancellationToken),
                        cancellationToken
                    ),
                    _ => RejectProposalAsync(
                        (ProposalNoteSettings)settings,
                        store,
                        await HumanActor.ForProjectAsync(location.Root, cancellationToken),
                        cancellationToken
                    ),
                }
            );
            if (verb is "approve")
            {
                // an approval superseding a PROJECT memory rewrites its shared entry
                SharedKnowledgeSync.Publish(database, location.Root, cancellationToken);
            }

            return code;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            await error.Writer.WriteLineAsync($"harness proposals {verb}: {exception.Message}", CancellationToken.None);
            return 1;
        }
    }

    private async Task<int> ShareAsync(
        MemoryService service,
        string root,
        string verb,
        MemoryIdSettings settings,
        string human,
        CancellationToken cancellationToken
    )
    {
        var shared = verb is "share";
        var memory = shared
            ? await service.ShareAsync(settings.Id, human, cancellationToken)
            : await service.WithdrawAsync(settings.Id, human, cancellationToken);
        var rule = shared ? await SharedKnowledgeSync.IgnoreRuleAsync(root, cancellationToken) : "";
        if (settings.Json)
        {
            await JsonAsync(
                new JsonObjectMap
                {
                    ["memory"] = MemoryViews.Memory(memory),
                    ["shared"] = shared ? SharedState.Project : SharedState.Local,
                    ["file"] = ".harness/" + KnowledgeFile.FileName,
                    ["warning"] = rule.Length is 0 ? null : SharedKnowledgeSync.Ignored(rule),
                    ["fix"] = rule.Length is 0 ? null : SharedKnowledgeSync.IgnoreFix,
                }
            );
            return 0;
        }

        await output.WriteLineAsync(
            shared
                ? $"Shared {memory.Id} with the project in .harness/{KnowledgeFile.FileName}."
                : $"Withdrew {memory.Id} from project knowledge; it stays as a local memory.",
            CancellationToken.None
        );
        await output.WriteLineAsync(
            $"Commit .harness/{KnowledgeFile.FileName} to {(shared ? "share it with" : "withdraw it from")} the team.",
            CancellationToken.None
        );
        if (rule.Length is not 0)
        {
            await output.WriteLineAsync($"Warning: {SharedKnowledgeSync.Ignored(rule)}.", CancellationToken.None);
            await output.WriteLineAsync($"Fix: {SharedKnowledgeSync.IgnoreFix}.", CancellationToken.None);
        }

        return 0;
    }

    private static MemoryScope PromotionTarget(MemoryPromoteSettings settings)
    {
        MemoryScope target;
        try
        {
            target = MemoryScope.Parse(settings.To);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("--to must be workspace:<name> or user");
        }
        return target.Wider ? target : throw new ArgumentException("--to must be workspace:<name> or user");
    }

    private async Task<int> PromoteAsync(
        MemoryService service,
        MemoryPromoteSettings settings,
        MemoryScope target,
        string human,
        CancellationToken cancellationToken
    )
    {
        var result = await service.PromoteAsync(settings.Id, target, human, settings.Force, cancellationToken);
        if (result.Status is "needs_decision")
        {
            await error.Writer.WriteLineAsync(
                $"harness memory promote: {target} already holds similar memories:",
                CancellationToken.None
            );
            foreach (var similar in result.SimilarAtLevel)
            {
                await error.Writer.WriteLineAsync("  " + similar, CancellationToken.None);
            }

            await error.Writer.WriteLineAsync(
                "Nothing changed. Run again with --force if this is a different statement.",
                CancellationToken.None
            );
            return 1;
        }

        if (settings.Json)
        {
            await JsonAsync(
                new JsonObjectMap
                {
                    ["from"] = MemoryViews.Memory(result.From),
                    ["level"] = result.Level,
                    ["holds_in"] = result.HoldsIn.Select(MemoryViews.Found).ToArray(),
                    ["memory"] = MemoryViews.Memory(result.Memory!),
                    ["status"] = result.Status,
                    ["retired"] = result.Retired,
                }
            );
        }
        else
        {
            await output.WriteLineAsync(
                $"Promoted {settings.Id} to {target} as {result.Memory!.Id} (retired here).",
                CancellationToken.None
            );
            if (result.HoldsIn.Count is 0)
            {
                await output.WriteLineAsync("No other project records it yet.", CancellationToken.None);
            }
            else
            {
                await output.WriteLineAsync("It already holds in:", CancellationToken.None);
                foreach (var found in result.HoldsIn)
                {
                    await output.WriteLineAsync(
                        $"  {found.Project}  {found.Memory.Id}  {found.Memory.Content}",
                        CancellationToken.None
                    );
                }

                await output.WriteLineAsync(
                    "Those projects keep their own copies, which take precedence there; retire them with 'harness memory retire <id> --project <dir>' to rely on the wider one.",
                    CancellationToken.None
                );
            }
        }

        return 0;
    }

    private async Task<int> ListProposalsAsync(
        ProposalListSettings settings,
        MemoryStore store,
        CancellationToken cancellationToken
    )
    {
        var status = settings.Status;
        var proposals = store.Proposals(status, cancellationToken: cancellationToken);
        if (settings.Json)
        {
            await JsonAsync(proposals.Count is 0 ? null : proposals.Select(MemoryCliViews.Proposal).ToArray());
        }
        else if (proposals.Count is 0)
        {
            await output.WriteLineAsync($"No {status} proposals.", CancellationToken.None);
        }
        else
        {
            for (var index = 0; index < proposals.Count; index++)
            {
                if (index > 0)
                {
                    await output.WriteLineAsync(CancellationToken.None);
                }

                await PrintProposalAsync(proposals[index]);
            }

            if (status is "pending")
            {
                await output.WriteLineAsync(
                    $"\n{proposals.Count} pending. Review: harness proposals approve|reject <id> (show <id> for look-alike memories)",
                    CancellationToken.None
                );
            }
        }

        return 0;
    }

    private async Task<int> ShowProposalAsync(
        MemoryIdSettings settings,
        MemoryStore store,
        CancellationToken cancellationToken
    )
    {
        var id = settings.Id;
        var detail = store.GetProposal(id, cancellationToken);
        if (settings.Json)
        {
            await JsonAsync(
                new JsonObjectMap
                {
                    ["proposal"] = MemoryCliViews.Proposal(detail.Proposal),
                    ["related"] = MemoryCliViews.Similar(detail.Related),
                }
            );
        }
        else
        {
            await PrintProposalAsync(detail.Proposal);
            foreach (var related in detail.Related)
            {
                await FieldAsync(
                    "resembles",
                    $"{related.Memory.Id} ({Percent(related.Similarity)}%): {related.Memory.Content}"
                );
            }
        }

        return 0;
    }

    private async Task<int> ApproveProposalAsync(
        ProposalApproveSettings settings,
        MemoryStore store,
        string human,
        CancellationToken cancellationToken
    )
    {
        var id = settings.Id;
        var result = store.Approve(
            id,
            new MemoryApprovalInput
            {
                Content = settings.Content,
                Supersedes = settings.Supersede,
                KeepBoth = settings.KeepBoth,
                By = human,
                Note = settings.Note,
            },
            cancellationToken
        );
        if (settings.Json)
        {
            await JsonAsync(MemoryCliViews.Approval(result));
        }
        else if (result.Status is "needs_decision")
        {
            await output.WriteLineAsync($"Not stored: {id} resembles current memories:", CancellationToken.None);
            foreach (var similar in result.Similar)
            {
                await output.WriteLineAsync(
                    $"  {similar.Memory.Id} ({Percent(similar.Similarity)}%): {similar.Memory.Content}",
                    CancellationToken.None
                );
            }

            await output.WriteLineAsync(
                "Re-run with --supersede <id> if it replaces one, or --keep-both if it is separate.",
                CancellationToken.None
            );
        }
        else
        {
            await output.WriteLineAsync(
                $"Approved {id} -> {result.Memory!.Id} ({result.Status}): {result.Memory.Content}",
                CancellationToken.None
            );
        }

        if (result.Status is "needs_decision")
        {
            return 1;
        }

        return 0;
    }

    private async Task<int> RejectProposalAsync(
        ProposalNoteSettings settings,
        MemoryStore store,
        string human,
        CancellationToken cancellationToken
    )
    {
        var id = settings.Id;
        var rejected = store.Reject(id, human, settings.Note, cancellationToken);
        if (settings.Json)
        {
            await JsonAsync(MemoryCliViews.Proposal(rejected));
        }
        else
        {
            await output.WriteLineAsync($"Rejected {id}.", CancellationToken.None);
        }

        return 0;
    }

    private static HarnessDatabase Open(ProjectLocation location, CancellationToken cancellationToken)
    {
        if (!File.Exists(location.DatabasePath))
        {
            throw new IOException("project not initialized (run 'harness init'): " + location.DatabasePath);
        }

        var database = HarnessDatabase.Open(
            location.DatabasePath,
            new StorageOptions
            {
                BusyTimeout = TimeSpan.FromMilliseconds(location.Configuration.Value.Storage.BusyTimeoutMs),
            },
            cancellationToken
        );
        try
        {
            SharedKnowledgeSync.Refresh(database, location.Root, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { /* The knowledge merged last still answers; the next read or sync tries again. */
        }

        return database;
    }

    private MemoryService Service(HarnessDatabase database, ProjectLocation location) =>
        new(
            _ => Task.FromResult(database),
            new KnowledgeLevels(lifecycle.GlobalConfigurationPath, lifecycle.Registry),
            async token => location.Repository is null ? "" : (await location.Repository.ReadHeadAsync(token)).Branch,
            worktreeRoot: location.Root
        );

    private Task JsonAsync(object? value) => output.WriteLineAsync(HarnessJson.Serialize(value, JsonOptions));

    private async Task PrintDetailAsync(MemoryDetail detail)
    {
        var memory = detail.Memory;
        var state = memory.SupersededBy.Length > 0 ? "superseded by " + memory.SupersededBy : "current";
        if (memory.SupersededBy.Length is 0 && !detail.Current)
        {
            state = "not current (retired or expired " + (memory.ValidUntil?.ToRfc3339() ?? "") + ")";
        }

        await output.WriteLineAsync($"{memory.Id}  {memory.Type}  {state}");
        await output.WriteLineAsync("  " + memory.Content);
        await output.WriteLineAsync(
            $"  scope {memory.Scope} · source {memory.Source.Ref} ({memory.Source.Type}, {memory.Source.By}) · {memory.CreatedAt.ToRfc3339()}"
        );
        if (detail.History.Count > 1)
        {
            await output.WriteLineAsync("\nHistory (oldest first):");
            foreach (var item in detail.History)
            {
                await output.WriteLineAsync($"  {item.Id}  {item.Content}");
            }
        }

        if (detail.Events.Count is 0)
        {
            return;
        }

        await output.WriteLineAsync("\nAudit trail:");
        foreach (var item in detail.Events)
        {
            var line = $"  {item.At.ToRfc3339()}  {item.Event, -10} {item.Actor}";
            if (item.RelatedId.Length > 0)
            {
                line += " → " + item.RelatedId;
            }

            if (item.Detail.Length > 0)
            {
                line += ": " + item.Detail.Trim();
            }

            await output.WriteLineAsync(line);
        }
    }

    private async Task PrintProposalAsync(MemoryProposal proposal)
    {
        await output.WriteLineAsync(
            proposal.Id
                + "  "
                + proposal.Type
                + " · "
                + proposal.Status
                + (proposal.Scope == MemoryScope.Project ? "" : " · " + proposal.Scope)
        );
        foreach (var line in Wrap(proposal.Content, 76))
        {
            await output.WriteLineAsync("    " + line);
        }

        if (proposal.Rationale.Length > 0)
        {
            await FieldAsync("why", proposal.Rationale);
        }

        if (proposal.Supersedes.Length > 0)
        {
            await FieldAsync("replaces", proposal.Supersedes);
        }

        await FieldAsync("from", proposal.Source.Ref + " (" + proposal.Source.By + ")");
        if (proposal.DecidedBy.Length > 0)
        {
            await FieldAsync(
                "decided",
                proposal.DecidedBy + (proposal.DecisionNote.Length is 0 ? "" : ": " + proposal.DecisionNote)
            );
        }
    }

    private async Task FieldAsync(string label, string value)
    {
        var lines = Wrap(value, 66);
        for (var index = 0; index < lines.Count; index++)
        {
            await output.WriteLineAsync(
                "    " + (index is 0 ? label.PadRight(10) : new string(' ', 10)) + lines[index]
            );
        }
    }

    private static List<string> Wrap(string text, int width)
    {
        List<string> lines = [];
        var line = new System.Text.StringBuilder();
        var length = 0;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var wordLength = word.EnumerateRunes().Count();
            if (length > 0 && length + 1 + wordLength > width)
            {
                lines.Add(line.ToString());
                line.Clear();
                length = 0;
            }

            if (length > 0)
            {
                line.Append(' ');
                length++;
            }

            line.Append(word);
            length += wordLength;
        }

        if (line.Length > 0)
        {
            lines.Add(line.ToString());
        }

        return lines;
    }

    private static string Percent(double similarity) => (similarity * 100).ToString("F0", CultureInfo.InvariantCulture);

    private static bool IsExpected(Exception exception) =>
        exception
            is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidOperationException
                or JsonException
                or KeyNotFoundException
                or Microsoft.Data.Sqlite.SqliteException;
}
