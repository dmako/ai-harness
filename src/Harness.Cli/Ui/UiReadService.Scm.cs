using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Cli.Scm;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Scm;
using Harness.Scm;

namespace Harness.Cli.Ui;

/// <summary>
/// Machine › SCM: the machine's SCM connections (scm.toml) with their aliases, their edits and connection tests. Tokens go in but never
/// come back: entries show them masked, and a test of unsaved values may reuse a saved entry's token by name.
/// </summary>
internal sealed partial class UiReadService
{
    /// <summary>The last test of each saved SCM, by name, while harness ui runs.</summary>
    private static readonly ConcurrentDictionary<string, Dictionary<string, object?>> ScmTests = new(
        StringComparer.OrdinalIgnoreCase
    );

    private ScmConfigurationFile ScmStore => ScmConfigurationFile.ForGlobal(lifecycle.GlobalConfigurationPath);

    private JsonNode? Scm()
    {
        var store = ScmStore;
        IReadOnlyList<ScmEntry> entries;
        try
        {
            entries = store.List();
        }
        catch (ScmConfigurationException exception)
        {
            throw new UiRequestException(500, exception.Message);
        }

        return UiJson.Node(
            new JsonObjectMap
            {
                ["file"] = store.FilePath,
                ["types"] = ScmKinds.Names,
                ["scm"] = entries.Select(ScmEntryWire).ToList(),
            }
        );
    }

    /// <summary>
    /// GET /api/scm/new-token?type=&amp;url=: how to create a token there for each level, for the SCM dialog. No levels
    /// for a type without such a link; 400 while the type or URL is not valid.
    /// </summary>
    private static JsonNode? NewScmToken(UiReadRequest request)
    {
        try
        {
            var endpoint = new ScmEndpoint(
                "new",
                ScmEntryRules.Kind(request.Parameter("type")),
                ScmEntryRules.BaseUrl(request.Parameter("url"))
            );
            return UiJson.Node(new JsonObjectMap { ["levels"] = ScmProviders.NewTokens(endpoint) });
        }
        catch (ScmConfigurationException exception)
        {
            throw new UiRequestException(400, exception.Message);
        }
    }

    private static JsonObjectMap ScmEntryWire(ScmEntry entry)
    {
        var wire = ScmCommandRunner.Wire(entry);
        wire["last_test"] = ScmTests.GetValueOrDefault(entry.Name);
        // the expiry date Renew starts with; null when Renew is not offered
        wire["renew_until"] = ScmRenewals.Offered(entry)
            ? ScmRenewals.DefaultDate(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        return wire;
    }

    private async Task<JsonNode?> WriteScmAsync(UiWriteRequest request, CancellationToken token)
    {
        try
        {
            return request.Route.Endpoint switch
            {
                "/api/scm" => await AddScmAsync(request.Body, token),
                "/api/scm/test" => await TestScmAsync(request.Body, token),
                "/api/scm/{name}/edit" => await EditScmAsync(request.Route.Value("name"), request.Body, token),
                "/api/scm/{name}/remove" => await RemoveScmAsync(request.Route.Value("name"), token),
                "/api/scm/{name}/renew" => await RenewScmAsync(request.Route.Value("name"), request.Body, token),
                _ => throw new UiRequestException(404, "unknown endpoint"),
            };
        }
        catch (ScmConfigurationException exception)
        {
            throw new UiRequestException(400, exception.Message);
        }
    }

    private async Task<JsonNode?> AddScmAsync(JsonObject body, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "name", "type", "url", "token", "aliases");
        var entry = await ScmStore
            .AddAsync(
                new ScmEntryInput(
                    fields.Text("name").Trim(),
                    fields.Text("type"),
                    fields.Text("url"),
                    Empty(fields.Text("token")),
                    null,
                    Aliases(fields)
                ),
                token
            )
            .ConfigureAwait(false);
        return UiJson.Node(new JsonObjectMap { ["scm"] = ScmEntryWire(entry) });
    }

    private async Task<JsonNode?> EditScmAsync(string name, JsonObject body, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "name", "type", "url", "token", "aliases");
        var rename = fields.Text("name").Trim();
        var entry = await ScmStore
            .UpdateAsync(
                name,
                new ScmEntryChange(
                    Empty(fields.Text("type")),
                    Empty(fields.Text("url")),
                    Empty(fields.Text("token")),
                    null,
                    rename.Length > 0 && !string.Equals(rename, name, StringComparison.Ordinal) ? rename : null,
                    body.ContainsKey("aliases") ? Aliases(fields) : null
                ),
                token
            )
            .ConfigureAwait(false);
        ScmTests.TryRemove(name, out _);
        ScmTests.TryRemove(entry.Name, out _);
        return UiJson.Node(new JsonObjectMap { ["scm"] = ScmEntryWire(entry) });
    }

    private async Task<JsonNode?> RemoveScmAsync(string name, CancellationToken token)
    {
        if (!await ScmStore.RemoveAsync(name, token).ConfigureAwait(false))
        {
            throw new UiRequestException(404, $"No SCM is named '{name}'.");
        }

        ScmTests.TryRemove(name, out _);
        return UiJson.Node(new JsonObjectMap { ["removed"] = name });
    }

    /// <summary>
    /// POST /api/scm/{name}/renew: replaces a GitLab token. However it ends the answer says it in words: renewed (then
    /// tested), refused with nothing changed, or token_lost, when the connection needs a new token. A page that closes
    /// meanwhile stops it only before GitLab was asked for the new token.
    /// </summary>
    private async Task<JsonNode?> RenewScmAsync(string name, JsonObject body, CancellationToken token)
    {
        var expires = ScmRenewals.Date(new UiWriteBody(body, "expires_at").Text("expires_at"), DateTimeOffset.UtcNow);
        var renewal = await ScmRenewals.RenewAsync(ScmStore, name, expires, null, token).ConfigureAwait(false);
        if (renewal.State is not ScmRenewalState.Refused)
        {
            ScmTests.TryRemove(name, out _);
        }

        if (renewal.Entry is { } renewed && !token.IsCancellationRequested)
        {
            ScmTests[renewed.Name] = ScmProviders.Wire(
                await ScmProviders
                    .TestAsync(ScmStore, ScmStore.Resolve(renewed.Name), CancellationToken.None)
                    .ConfigureAwait(false),
                DateTimeOffset.UtcNow
            );
        }

        return UiJson.Node(
            new JsonObjectMap
            {
                ["state"] = renewal.State switch
                {
                    ScmRenewalState.Renewed => "renewed",
                    ScmRenewalState.Refused => "refused",
                    _ => "token_lost",
                },
                ["message"] = renewal.Message,
                ["page"] = renewal.Page?.AbsoluteUri,
            }
        );
    }

    /// <summary>
    /// Tests a saved SCM by name, or the form's unsaved type, URL and token; an empty token with a saved name uses that
    /// entry's token, so an edit can be tested without typing it again. The token's expiry date is kept when what was
    /// tested is a saved SCM; harness ui tests an SCM it just saved, so its date is known from then on.
    /// </summary>
    private async Task<JsonNode?> TestScmAsync(JsonObject body, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "name", "type", "url", "token");
        var name = fields.Text("name").Trim();
        var typed = fields.Text("type").Length > 0 || fields.Text("url").Length > 0 || fields.Text("token").Length > 0;
        ScmConnection connection;
        if (!typed)
        {
            connection =
                name.Length > 0
                    ? ScmStore.Resolve(name)
                    : throw new UiRequestException(400, "give a saved SCM's name, or its type, URL and token");
        }
        else
        {
            var secret = fields.Text("token").Trim();
            if (secret.Length is 0)
            {
                secret =
                    name.Length > 0 && ScmStore.Find(name) is not null
                        ? ScmStore.Resolve(name).Token
                        : throw new UiRequestException(400, "give the token to test with");
            }

            connection = new ScmConnection(
                new ScmEndpoint(
                    name.Length > 0 ? name : "test",
                    ScmEntryRules.Kind(fields.Text("type")),
                    ScmEntryRules.BaseUrl(fields.Text("url"))
                ),
                ScmEntryRules.Token(secret)
            );
        }

        var result = ScmProviders.Wire(
            await ScmProviders.TestAsync(ScmStore, connection, token).ConfigureAwait(false),
            DateTimeOffset.UtcNow
        );
        if (!typed)
        {
            ScmTests[name] = result;
        }

        return UiJson.Node(new JsonObjectMap { ["test"] = result });
    }

    /// <summary>The form's aliases as typed, blank rows left out; the store validates and normalises them.</summary>
    private static string[] Aliases(UiWriteBody fields) =>
        [.. fields.List("aliases").Where(alias => !string.IsNullOrWhiteSpace(alias))];

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
