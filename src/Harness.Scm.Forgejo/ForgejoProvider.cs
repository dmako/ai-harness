using System.Globalization;

namespace Harness.Scm.Forgejo;

/// <summary>Forgejo (and Gitea-compatible servers), REST API v1, authenticated with an access token.</summary>
/// <param name="handler">The HTTP handler; the process-wide shared one when null (tests pass a fake).</param>
public sealed class ForgejoProvider(HttpMessageHandler? handler = null, ScmLimits? limits = null) : IScmProvider
{
    internal const string ReadUser = "read:user";
    internal const string ReadRepository = "read:repository";
    internal const string ReadIssue = "read:issue";
    internal const string WriteRepository = "write:repository";
    internal const string WriteIssue = "write:issue";

    private const string TokenPage = "user/settings/applications";

    public ScmKind Kind => ScmKind.Forgejo;

    public IScmClient Connect(ScmConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.Endpoint.Kind is ScmKind.Forgejo
            ? new ForgejoClient(connection, handler ?? ScmHttpClient.SharedHandler, limits ?? ScmLimits.Default)
            : throw new ArgumentException("The connection is not a Forgejo one.", nameof(connection));
    }

    /// <summary>
    /// The filled in form exists from Forgejo 15 (undocumented; <c>NewAccessTokenGetForm</c> of 17.0.2). The version is
    /// not asked for, as a server may refuse it without a token: older servers and Gitea need <c>Page</c> instead.
    /// </summary>
    public ScmNewToken NewToken(ScmEndpoint endpoint, ScmTokenLevel level)
    {
        string[] scopes =
            level is ScmTokenLevel.ReadOnly
                ? [ReadUser, ReadRepository, ReadIssue]
                : [ReadUser, WriteRepository, WriteIssue];
        return new ScmNewToken(
            ScmNewToken.Address(
                endpoint,
                TokenPage + "/tokens/new",
                [("name", ScmNewToken.TokenName), ("resource", "all"), .. scopes.Select(scope => ("scope", scope))]
            ),
            ScmNewToken.Address(endpoint, TokenPage),
            scopes,
            "Give it access to all repositories. Forgejo before 15 and Gitea have no form that harness can fill in: "
                + "use the token page there. Each token needs a name of its own."
        );
    }
}

/// <summary>
/// One Forgejo server and token. Projects are repositories named owner/repo; merge requests are pull requests by
/// index. Approvals and diff comments are pull request reviews.
/// </summary>
internal sealed class ForgejoClient(ScmConnection connection, HttpMessageHandler handler, ScmLimits limits) : IScmClient
{
    private const int MaxDiffText = 20 * 1024 * 1024;

    private readonly ScmHttpClient _http = new(connection, handler, limits, headers =>
        headers.TryAddWithoutValidation("Authorization", "token " + connection.Token)
    );

    private static ForgejoJsonContext Json => ForgejoJsonContext.Default;

    public ScmConnection Connection => _http.Connection;

    public async Task<ScmConnectionTest> TestConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var version = (
                await _http.GetAsync("api/v1/version", Json.FjVersion, cancellationToken).ConfigureAwait(false)
            ).Value;
            if (string.IsNullOrWhiteSpace(version.Version))
            {
                throw new ScmException(
                    ScmErrorKind.WrongServer,
                    $"{Connection.Endpoint.BaseUrl.Host} answered /api/v1/version without a Forgejo version."
                );
            }

            FjUser? user = null;
            try
            {
                user = (
                    await _http.GetAsync("api/v1/user", Json.FjUser, cancellationToken).ConfigureAwait(false)
                ).Value;
            }
            catch (ScmException exception) when (ScopeRefused(exception))
            { /* The missing read:user is reported with the other scopes. */
            }

            var forgejo = IsForgejo(version.Version);
            return ScmConnectionTest.Checked(
                version.Version,
                user is null ? null : User(user),
                await AccessAsync(user is not null, forgejo, cancellationToken).ConfigureAwait(false),
                // its tokens have no expiry date (checked up to 17.0.2); another server's may
                forgejo ? ScmTokenExpiry.Never : null
            );
        }
        catch (ScmException exception)
        {
            return ScmConnectionTest.Failed(
                exception.Kind is ScmErrorKind.NotFound
                    ? new ScmException(
                        ScmErrorKind.WrongServer,
                        $"No Forgejo API v1 at {Connection.Endpoint.BaseUrl}: {exception.Message}",
                        exception.Status,
                        exception
                    )
                    : exception
            );
        }
    }

    /// <summary>
    /// What the token's scopes allow. Forgejo does not tell a token's scopes, but refuses a call that lacks one by name.
    /// Reading asks for one item of two lists. Writing posts an empty object to the pull requests and issues of the
    /// repository "-/-", which cannot exist ("-" is no valid user name and a reserved repository name): Forgejo checks the scope
    /// before it looks the repository up, so the answer is 403 without the scope and 404 with it, and nothing can be
    /// written either way.
    /// </summary>
    /// <param name="forgejo">
    /// Whether the server is known to check in that order; if not, its 404 says nothing about the scope.
    /// </param>
    private async Task<ScmTokenAccess> AccessAsync(bool user, bool forgejo, CancellationToken cancellationToken)
    {
        const string Nowhere = "api/v1/repos/-/-/";
        Task<ScmVerdict> ReadsAsync(string path) =>
            ProbeAsync(
                async () =>
                {
                    await _http.GetTextAsync(path, cancellationToken).ConfigureAwait(false);
                    return ScmVerdict.Yes;
                },
                ScmVerdict.NotVerified
            );
        Task<ScmVerdict> WritesAsync(string path) =>
            ProbeAsync(
                async () =>
                {
                    await _http
                        .SendAsync(
                            HttpMethod.Post,
                            Nowhere + path,
                            new FjPullEdit(null, null), // an empty object
                            Json.FjPullEdit,
                            Json.FjPullEdit,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    return ScmVerdict.NotVerified;
                },
                forgejo ? ScmVerdict.Yes : ScmVerdict.NotVerified
            );

        (string Scope, ScmVerdict Verdict)[] reads =
        [
            (ForgejoProvider.ReadUser, user ? ScmVerdict.Yes : ScmVerdict.No),
            (ForgejoProvider.ReadRepository, await ReadsAsync("api/v1/repos/search?limit=1").ConfigureAwait(false)),
            (ForgejoProvider.ReadIssue, await ReadsAsync("api/v1/repos/issues/search?limit=1").ConfigureAwait(false)),
        ];
        (string Scope, ScmVerdict Verdict)[] writes =
        [
            (ForgejoProvider.WriteRepository, await WritesAsync("pulls").ConfigureAwait(false)),
            (ForgejoProvider.WriteIssue, await WritesAsync("issues").ConfigureAwait(false)),
        ];
        return new ScmTokenAccess(
            Overall(reads),
            Overall(writes),
            Missing(reads),
            Missing(writes),
            "the server's answers do not tell whether the token has the scopes"
        )
        {
            WritesPartly = writes.Any(write => write.Verdict is ScmVerdict.Yes),
        };
    }

    /// <summary>A probe's verdict: No when the scope was refused, <paramref name="notFound" /> for a 404.</summary>
    private static async Task<ScmVerdict> ProbeAsync(Func<Task<ScmVerdict>> call, ScmVerdict notFound)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ScmException exception) when (ScopeRefused(exception))
        {
            return ScmVerdict.No;
        }
        catch (ScmException exception)
        {
            return exception.Kind is ScmErrorKind.NotFound ? notFound : ScmVerdict.NotVerified;
        }
    }

    private static ScmVerdict Overall((string Scope, ScmVerdict Verdict)[] scopes)
    {
        if (scopes.Any(scope => scope.Verdict is ScmVerdict.No))
        {
            return ScmVerdict.No;
        }

        return scopes.All(scope => scope.Verdict is ScmVerdict.Yes) ? ScmVerdict.Yes : ScmVerdict.NotVerified;
    }

    private static List<string> Missing((string Scope, ScmVerdict Verdict)[] scopes) =>
        [.. scopes.Where(scope => scope.Verdict is ScmVerdict.No).Select(scope => scope.Scope)];

    /// <summary>403 "token does not have at least one of required scope(s): …", not another refusal.</summary>
    private static bool ScopeRefused(ScmException exception) =>
        exception.Kind is ScmErrorKind.Forbidden
        && exception.Message.Contains("required scope(s)", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A Forgejo from 7 on, whose routes were checked (up to 17.0.2): its version ends in the Gitea API it is
    /// compatible with, "17.0.2+gitea-1.22.0"; Gitea's own is "1.24.0".
    /// </summary>
    private static bool IsForgejo(string version) =>
        version.Contains("+gitea-", StringComparison.Ordinal)
        && int.TryParse(version.Split('.', 2)[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
        && major >= 7;

    public async Task<IReadOnlyList<ScmProject>> ListProjectsAsync(
        string? search,
        ScmVisibility visibility,
        CancellationToken cancellationToken
    )
    {
        var query = string.IsNullOrWhiteSpace(search) ? "" : Uri.EscapeDataString(search.Trim());
        var found = await _http
            .GetPagesAsync(
                (page, size) =>
                    $"api/v1/repos/search?q={query}&private=true&sort=updated&order=desc&limit={size}&page={page}",
                Json.FjSearch,
                result => result.Data,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (query.Length is 0)
        {
            // the user's own and member repositories, which a search ranks below popular public ones
            found.AddRange(
                await _http
                    .GetPagesAsync(
                        (page, size) => $"api/v1/user/repos?limit={size}&page={page}",
                        Json.ListFjRepo,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        return found
            .DistinctBy(repo => repo.Id)
            .Select(Project)
            .Where(project => project.Visibility == visibility)
            .ToList();
    }

    public async Task<ScmProject> GetProjectAsync(string project, CancellationToken cancellationToken) =>
        Project((await _http.GetAsync(RepoPath(project), Json.FjRepo, cancellationToken).ConfigureAwait(false)).Value);

    public async Task<IReadOnlyList<MergeRequest>> ListMergeRequestsAsync(
        string project,
        MergeRequestState state,
        CancellationToken cancellationToken
    )
    {
        var forgejoState = state is MergeRequestState.Opened ? "open" : "closed";
        var pulls = await _http
            .GetPagesAsync(
                (page, size) =>
                    $"{RepoPath(project)}/pulls?state={forgejoState}&sort=recentupdate&limit={size}&page={page}",
                Json.ListFjPull,
                cancellationToken
            )
            .ConfigureAwait(false);
        return pulls.Select(pull => Request(pull, null)).Where(request => request.State == state).ToList();
    }

    public async Task<MergeRequest> GetMergeRequestAsync(
        string project,
        long number,
        CancellationToken cancellationToken
    )
    {
        var pull = await GetPullAsync(project, number, cancellationToken).ConfigureAwait(false);
        var reviews = await ReviewsAsync(project, number, cancellationToken).ConfigureAwait(false);
        return Request(pull, reviews);
    }

    public async Task<IReadOnlyList<ScmComment>> ListCommentsAsync(
        string project,
        long number,
        CancellationToken cancellationToken
    )
    {
        var issueComments = (
            await _http
                .GetAsync(IssuePath(project, number) + "/comments", Json.ListFjComment, cancellationToken)
                .ConfigureAwait(false)
        ).Value;
        List<ScmComment> comments = issueComments.Select(Comment).ToList();
        foreach (var review in await ReviewsAsync(project, number, cancellationToken).ConfigureAwait(false))
        {
            var thread = review.Id.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(review.Body))
            {
                comments.Add(
                    new ScmComment(
                        "review-" + thread,
                        $"[{review.State}] {review.Body}",
                        User(review.User),
                        review.SubmittedAt,
                        false,
                        null,
                        WebUrl(review.HtmlUrl),
                        thread
                    )
                );
            }

            if (review.CommentsCount > 0)
            {
                var inline = (
                    await _http
                        .GetAsync(
                            ReviewPath(project, number, review.Id) + "/comments",
                            Json.ListFjReviewComment,
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                ).Value;
                comments.AddRange(inline.Select(comment => DiffComment(comment, thread)));
            }
        }

        return comments.OrderBy(comment => comment.CreatedAt).ToList();
    }

    public async Task<ScmComment> AddCommentAsync(
        string project,
        long number,
        string body,
        CancellationToken cancellationToken
    ) =>
        Comment(
            await _http
                .SendAsync(
                    HttpMethod.Post,
                    IssuePath(project, number) + "/comments",
                    new FjCommentBody(body),
                    Json.FjCommentBody,
                    Json.FjComment,
                    cancellationToken
                )
                .ConfigureAwait(false)
        );

    public async Task<ScmComment> AddDiffCommentAsync(
        string project,
        long number,
        ScmDiffComment comment,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(comment);
        var pull = await GetPullAsync(project, number, cancellationToken).ConfigureAwait(false);
        var files = await FilesAsync(project, number, cancellationToken).ConfigureAwait(false);
        var file = files.FirstOrDefault(diff => diff.NewPath == comment.FilePath)
            ?? files.FirstOrDefault(diff => diff.OldPath == comment.FilePath)
            ?? throw new ScmException(
                ScmErrorKind.Invalid,
                $"'{comment.FilePath}' is not changed by pull request #{number}; comment on a file in its diff."
            );
        var line = UnifiedDiff.Locate(file.Diff, comment.Line, comment.LineType)
            ?? throw new ScmException(
                ScmErrorKind.Invalid,
                $"Line {comment.Line} ({ScmNames.Name(comment.LineType)}) of '{comment.FilePath}' is not in pull request "
                    + $"#{number}'s diff; comment on a changed line or a context line shown with it."
            );
        var path = comment.LineType is DiffLineType.Old ? file.OldPath ?? file.NewPath : file.NewPath;
        var review = await _http
            .SendAsync(
                HttpMethod.Post,
                RequestPath(project, number) + "/reviews",
                new FjReviewBody(
                    "COMMENT",
                    "",
                    pull.Head?.Sha,
                    [
                        new FjReviewCommentBody(
                            path,
                            comment.Body,
                            comment.LineType is DiffLineType.New ? line.NewLine : null,
                            comment.LineType is DiffLineType.Old ? line.OldLine : null
                        ),
                    ]
                ),
                Json.FjReviewBody,
                Json.FjReview,
                cancellationToken
            )
            .ConfigureAwait(false);
        var created = (
            await _http
                .GetAsync(
                    ReviewPath(project, number, review.Id) + "/comments",
                    Json.ListFjReviewComment,
                    cancellationToken
                )
                .ConfigureAwait(false)
        ).Value;
        var thread = review.Id.ToString(CultureInfo.InvariantCulture);
        return created.Count > 0
            ? DiffComment(created[^1], thread)
            : new ScmComment(
                "review-" + thread,
                comment.Body,
                User(review.User),
                review.SubmittedAt,
                false,
                new ScmDiffPosition(file.NewPath, file.OldPath, line.NewLine, line.OldLine),
                WebUrl(review.HtmlUrl),
                thread
            );
    }

    public async Task<ScmMergeRequestDiff> GetDiffAsync(
        string project,
        long number,
        int maxBytes,
        CancellationToken cancellationToken
    ) => ScmDiffBudget.Apply(await FilesAsync(project, number, cancellationToken).ConfigureAwait(false), maxBytes);

    public Task<MergeRequest> SetTitleAsync(
        string project,
        long number,
        string title,
        CancellationToken cancellationToken
    ) => EditAsync(project, number, new FjPullEdit(title, null), cancellationToken);

    public Task<MergeRequest> SetDescriptionAsync(
        string project,
        long number,
        string description,
        CancellationToken cancellationToken
    ) => EditAsync(project, number, new FjPullEdit(null, description), cancellationToken);

    public async Task<ScmApproval> ApproveAsync(string project, long number, CancellationToken cancellationToken)
    {
        var pull = await GetPullAsync(project, number, cancellationToken).ConfigureAwait(false);
        await _http
            .SendAsync(
                HttpMethod.Post,
                RequestPath(project, number) + "/reviews",
                new FjReviewBody("APPROVED", "", pull.Head?.Sha, null),
                Json.FjReviewBody,
                Json.FjReview,
                cancellationToken
            )
            .ConfigureAwait(false);
        var reviews = await ReviewsAsync(project, number, cancellationToken).ConfigureAwait(false);
        return new ScmApproval(null, ApprovedBy(reviews));
    }

    public async Task<ScmCreatedMergeRequest> CreateMergeRequestAsync(
        string project,
        ScmNewMergeRequest request,
        CancellationToken cancellationToken
    )
    {
        request = ScmMergeRequestCreation.Normalize(request);
        await KnownUsersAsync(request.Assignees.Concat(request.Reviewers), cancellationToken).ConfigureAwait(false);
        List<string> warnings = [];
        FjPull pull;
        try
        {
            pull = await CreatePullAsync(project, request, request.Assignees, cancellationToken).ConfigureAwait(false);
        }
        catch (ScmException failure)
        {
            var explained = await ScmMergeRequestCreation
                .ExplainAsync(
                    failure,
                    request,
                    "pull request #",
                    token => OpenPullAsync(project, request, token),
                    (branch, token) => BranchExistsAsync(project, branch, token),
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (
                !ReferenceEquals(explained, failure)
                || request.Assignees.Count is 0
                || failure.Kind is not ScmErrorKind.Invalid
            )
            {
                throw explained;
            }

            // Forgejo refuses the whole pull request when an assignee cannot be assigned: open it without them
            pull = await CreatePullAsync(project, request, [], cancellationToken).ConfigureAwait(false);
            warnings.Add(ScmMergeRequestCreation.Warning("assignee", request.Assignees, failure.Message));
        }

        var unassigned = ScmMergeRequestCreation.Missing(
            warnings.Count > 0 ? [] : request.Assignees,
            (pull.Assignees ?? []).Select(user => user.Login ?? "")
        );
        if (unassigned.Count > 0)
        {
            warnings.Add(ScmMergeRequestCreation.Warning("assignee", unassigned, "Forgejo did not assign them."));
        }

        if (request.Reviewers.Count > 0)
        {
            try
            {
                await _http
                    .SendAsync(
                        HttpMethod.Post,
                        RequestPath(project, pull.Number) + "/requested_reviewers",
                        new FjReviewersBody(request.Reviewers.ToList()),
                        Json.FjReviewersBody,
                        Json.ListFjReview,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                pull = await GetPullAsync(project, pull.Number, cancellationToken).ConfigureAwait(false);
            }
            catch (ScmException exception)
            {
                warnings.Add(ScmMergeRequestCreation.Warning("reviewer", request.Reviewers, exception.Message));
            }
        }

        return new ScmCreatedMergeRequest(Request(pull, null), warnings);
    }

    public void Dispose() => _http.Dispose();

    private async Task<MergeRequest> EditAsync(
        string project,
        long number,
        FjPullEdit edit,
        CancellationToken cancellationToken
    ) =>
        Request(
            await _http
                .SendAsync(
                    HttpMethod.Patch,
                    RequestPath(project, number),
                    edit,
                    Json.FjPullEdit,
                    Json.FjPull,
                    cancellationToken
                )
                .ConfigureAwait(false),
            null
        );

    private Task<FjPull> CreatePullAsync(
        string project,
        ScmNewMergeRequest request,
        IReadOnlyList<string> assignees,
        CancellationToken cancellationToken
    ) =>
        _http.SendAsync(
            HttpMethod.Post,
            RepoPath(project) + "/pulls",
            new FjPullCreate(
                request.SourceBranch,
                request.TargetBranch,
                request.Title,
                request.Description,
                assignees.Count > 0 ? assignees.ToList() : null
            ),
            Json.FjPullCreate,
            Json.FjPull,
            cancellationToken
        );

    /// <summary>Throws naming every username Forgejo does not know (GET /users/{username} answers 404).</summary>
    private async Task KnownUsersAsync(IEnumerable<string> usernames, CancellationToken cancellationToken)
    {
        List<string> unknown = [];
        foreach (var name in usernames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await _http
                    .GetAsync("api/v1/users/" + Uri.EscapeDataString(name), Json.FjUser, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ScmException exception) when (exception.Kind is ScmErrorKind.NotFound)
            {
                unknown.Add(name);
            }
        }

        if (unknown.Count > 0)
        {
            throw ScmMergeRequestCreation.UnknownUsers(unknown);
        }
    }

    private async Task<MergeRequest?> OpenPullAsync(
        string project,
        ScmNewMergeRequest request,
        CancellationToken cancellationToken
    ) =>
        (
            await ListMergeRequestsAsync(project, MergeRequestState.Opened, cancellationToken).ConfigureAwait(false)
        ).FirstOrDefault(open =>
            open.SourceBranch == request.SourceBranch && open.TargetBranch == request.TargetBranch
        );

    private async Task<bool?> BranchExistsAsync(string project, string branch, CancellationToken cancellationToken)
    {
        try
        {
            await _http
                .GetAsync(RepoPath(project) + "/branches/" + BranchPath(branch), Json.FjBranchInfo, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (ScmException exception) when (exception.Kind is ScmErrorKind.NotFound)
        {
            return false;
        }
    }

    /// <summary>A branch name in a URL path: each segment escaped, the slashes of feature/x kept.</summary>
    private static string BranchPath(string branch) => string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));

    private async Task<FjPull> GetPullAsync(string project, long number, CancellationToken cancellationToken) =>
        (
            await _http.GetAsync(RequestPath(project, number), Json.FjPull, cancellationToken).ConfigureAwait(false)
        ).Value;

    private Task<List<FjReview>> ReviewsAsync(string project, long number, CancellationToken cancellationToken) =>
        _http.GetPagesAsync(
            (page, size) => $"{RequestPath(project, number)}/reviews?limit={size}&page={page}",
            Json.ListFjReview,
            cancellationToken
        );

    /// <summary>The pull request's changed files, from its whole <c>.diff</c> split per file.</summary>
    private async Task<List<ScmFileDiff>> FilesAsync(string project, long number, CancellationToken cancellationToken)
    {
        var patch = await _http
            .GetTextAsync(RequestPath(project, number) + ".diff", cancellationToken)
            .ConfigureAwait(false);
        if (patch.Length > MaxDiffText)
        {
            patch = patch[..MaxDiffText];
        }

        return UnifiedDiff.SplitFiles(patch.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    private static (string Owner, string Repo) Split(string project)
    {
        var parts = (project ?? "").Trim().Trim('/').Split('/');
        return parts is [{ Length: > 0 } owner, { Length: > 0 } repo]
            ? (owner, repo)
            : throw new ScmException(ScmErrorKind.Invalid, $"A Forgejo project is owner/repo; got '{project}'.");
    }

    private static string RepoPath(string project)
    {
        var (owner, repo) = Split(project);
        return $"api/v1/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";
    }

    private static string RequestPath(string project, long number) =>
        RepoPath(project) + "/pulls/" + number.ToString(CultureInfo.InvariantCulture);

    private static string IssuePath(string project, long number) =>
        RepoPath(project) + "/issues/" + number.ToString(CultureInfo.InvariantCulture);

    private static string ReviewPath(string project, long number, long review) =>
        RequestPath(project, number) + "/reviews/" + review.ToString(CultureInfo.InvariantCulture);

    private static ScmUser? User(FjUser? user) =>
        user switch
        {
            null => null,
            { FullName: null or "" } => new ScmUser(user.Login ?? ""),
            _ => new ScmUser(user.Login ?? "", user.FullName),
        };

    private static Uri? WebUrl(string? text) => Uri.TryCreate(text, UriKind.Absolute, out var url) ? url : null;

    private static ScmProject Project(FjRepo repo) =>
        new(
            repo.Id.ToString(CultureInfo.InvariantCulture),
            repo.FullName ?? "",
            repo.Name ?? "",
            string.IsNullOrEmpty(repo.Description) ? null : repo.Description,
            (repo.Private, repo.Internal) switch
            {
                (true, _) => ScmVisibility.Private,
                (_, true) => ScmVisibility.Internal,
                _ => ScmVisibility.Public,
            },
            WebUrl(repo.HtmlUrl),
            repo.DefaultBranch
        );

    /// <summary>Users whose latest review approves and was neither dismissed nor made stale by new commits.</summary>
    private static List<ScmUser> ApprovedBy(IEnumerable<FjReview> reviews) =>
        reviews
            .Where(review => review.User is not null && review.State is "APPROVED" or "REQUEST_CHANGES")
            .GroupBy(review => review.User!.Id)
            .Select(group => group.OrderBy(review => review.SubmittedAt).Last())
            .Where(review => review.State is "APPROVED" && !review.Dismissed && !review.Stale)
            .Select(review => User(review.User)!)
            .ToList();

    private static MergeRequest Request(FjPull pull, IReadOnlyList<FjReview>? reviews) =>
        new(
            pull.Id,
            pull.Number,
            pull.Title ?? "",
            pull.Body ?? "",
            State(pull),
            User(pull.User),
            pull.Head?.Ref ?? "",
            pull.Base?.Ref ?? "",
            pull.Head?.Sha,
            pull.MergeBase ?? pull.Base?.Sha,
            null,
            WebUrl(pull.HtmlUrl),
            IsDraft(pull),
            pull.CreatedAt,
            pull.UpdatedAt,
            pull.MergedAt,
            null,
            reviews is null ? [] : ApprovedBy(reviews),
            (pull.RequestedReviewers ?? []).Select(User).OfType<ScmUser>().ToList(),
            LabelNames(pull),
            MergeStatus(pull.Mergeable)
        );

    // a merged pull request is also "closed", so the merged flag is asked first
    private static MergeRequestState State(FjPull pull) =>
        (pull.State, pull.Merged) switch
        {
            (_, true) => MergeRequestState.Merged,
            ("closed", _) => MergeRequestState.Closed,
            _ => MergeRequestState.Opened,
        };

    /// <summary>Flagged as a draft, or titled as work in progress.</summary>
    private static bool IsDraft(FjPull pull) =>
        pull.Draft
        || (pull.Title ?? "").StartsWith("WIP:", StringComparison.OrdinalIgnoreCase)
        || (pull.Title ?? "").StartsWith("[WIP]", StringComparison.OrdinalIgnoreCase);

    private static List<string> LabelNames(FjPull pull) =>
        (pull.Labels ?? []).Select(label => label.Name ?? "").Where(name => name.Length > 0).ToList();

    private static string? MergeStatus(bool? mergeable) =>
        mergeable switch
        {
            true => "mergeable",
            false => "conflict",
            null => null,
        };

    private static ScmComment Comment(FjComment comment) =>
        new(
            comment.Id.ToString(CultureInfo.InvariantCulture),
            comment.Body ?? "",
            User(comment.User),
            comment.CreatedAt,
            false,
            null,
            WebUrl(comment.HtmlUrl),
            null
        );

    private static ScmComment DiffComment(FjReviewComment comment, string thread)
    {
        // a comment on the new side has a position; one on a removed line only an original position
        int? newLine = comment.Position > 0 ? (int)comment.Position : null;
        int? oldLine = newLine is null && comment.OriginalPosition > 0 ? (int)comment.OriginalPosition : null;
        return new(
            comment.Id.ToString(CultureInfo.InvariantCulture),
            comment.Body ?? "",
            User(comment.User),
            comment.CreatedAt,
            false,
            new ScmDiffPosition(comment.Path, comment.Path, newLine, oldLine),
            WebUrl(comment.HtmlUrl),
            thread
        );
    }
}
