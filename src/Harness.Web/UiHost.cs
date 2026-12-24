using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Harness.Web;

public static class UiHost
{
    public const string DefaultAddress = "127.0.0.1:17477";

    /// <summary>Overrides the default listener: a second installation, or tests beside a running harness ui.</summary>
    public const string AddressVariable = "HARNESS_UI_ADDR";

    /// <summary>The listener without --addr: <see cref="AddressVariable"/> when set, else the default.</summary>
    public static string ConfiguredAddress =>
        Environment.GetEnvironmentVariable(AddressVariable) is { Length: > 0 } address ? address : DefaultAddress;

    public static bool IsLoopback(string host) =>
        host is "localhost" || IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);

    public static (IPAddress Address, int Port) ParseAddress(string address)
    {
        if (
            !Uri.TryCreate("http://" + address, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || uri.AbsolutePath is not "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || !IsLoopback(uri.Host)
            || !address.Contains(':', StringComparison.Ordinal)
            || !int.TryParse(address[(address.LastIndexOf(':', StringComparison.Ordinal) + 1)..], out var port)
            || port is < 0 or > 65535
        )
        {
            throw new ArgumentException(
                "--addr must be a loopback host and port, e.g. " + DefaultAddress,
                nameof(address)
            );
        }
        return (uri.Host is "localhost" ? IPAddress.Loopback : IPAddress.Parse(uri.Host.Trim('[', ']')), port);
    }

    public static WebApplication Create(
        string address,
        Func<IServiceProvider, IUiReadApi> api,
        Func<IServiceProvider, IUiWriteApi>? writes = null,
        Func<IUiChangeSource>? changes = null,
        string? assetsDirectory = null,
        string version = "dev"
    )
    {
        ArgumentNullException.ThrowIfNull(api);
        var (ip, port) = ParseAddress(address);
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = typeof(UiHost).Assembly.GetName().Name,
            }
        );
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxRequestBodySize = 1 << 16;
            options.Listen(ip, port);
        });
        builder.Services.AddScoped(api);
        if (writes is not null)
        {
            builder.Services.AddScoped(writes);
        }
        if (changes is not null)
        {
            builder.Services.AddSingleton(_ => new UiLiveHub(changes));
        }
        var app = builder.Build();
        app.Use(
            async (context, next) =>
            {
                if (!IsLoopback(context.Request.Host.Host))
                {
                    await ErrorAsync(context, 403, "only loopback hosts are served");
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'";
                var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
                var path = raw.Split('?')[0];
                if (
                    path.Contains('%', StringComparison.Ordinal)
                    || path.Contains('\\', StringComparison.Ordinal)
                    || path.Split('/').Any(p => p is "." or "..")
                )
                {
                    await ErrorAsync(context, 400, "invalid request path");
                    return;
                }
                try
                {
                    await next(context);
                }
                catch (UiRequestException exception)
                {
                    await ErrorAsync(context, exception.Status, exception.Message);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                { /* The caller disconnected. */
                }
                catch (Exception exception)
                    when (exception
                            is IOException
                                or InvalidDataException
                                or UnauthorizedAccessException
                                or InvalidOperationException
                                or ArgumentException
                                or JsonException
                    )
                {
                    await ErrorAsync(context, 500, exception.Message);
                }
            }
        );
        foreach (var route in UiRoutes.Reads)
        {
            var endpoint = route;
            app.MapMethods(
                route,
                ["GET", "HEAD"],
                async (HttpContext context, IUiReadApi service) =>
                {
                    var request = new UiReadRequest(
                        endpoint,
                        context.Request.RouteValues.ToDictionary(
                            v => v.Key,
                            v => v.Value?.ToString() ?? "",
                            StringComparer.Ordinal
                        ),
                        context.Request.Query.ToDictionary(v => v.Key, v => v.Value.ToString(), StringComparer.Ordinal),
                        context.Request.Headers["X-Harness-UI"] is var value && value.Count is 1 && value[0] is "1"
                    );
                    var response = await service.ReadAsync(request, context.RequestAborted);
                    return Results.Text(response?.ToJsonString() ?? "null", "application/json; charset=utf-8");
                }
            );
        }
        // Asked by the desktop app to know harness ui, however busy it is: no service, project or provider behind it.
        var identity = new JsonObject { ["app"] = UiRoutes.App, ["version"] = version }.ToJsonString();
        app.MapMethods(
            UiRoutes.Version,
            ["GET", "HEAD"],
            () => Results.Text(identity, "application/json; charset=utf-8")
        );
        UiAssets.Map(app);
        UiBundleAssets.Map(app, assetsDirectory ?? Path.Combine(AppContext.BaseDirectory, UiBundleAssets.DirectoryName));
        if (writes is not null)
        {
            UiWrites.Map(app);
        }
        if (changes is not null)
        {
            app.MapGet("/api/events", (HttpContext context, UiLiveHub hub) => hub.ServeAsync(context));
        }
        app.MapMethods(
            "/api/{**rest}",
            ["GET", "HEAD"],
            (HttpContext context) => ErrorAsync(context, 404, "unknown endpoint")
        );
        app.MapFallback((HttpContext context) => ErrorAsync(context, 404, "404 page not found"));
        return app;
    }

    public static string Address(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single()
                .TrimEnd('/') + "/";
    }

    private static Task ErrorAsync(HttpContext context, int status, string message)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return Task.CompletedTask;
        }
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(
            new JsonObject { ["error"] = message }.ToJsonString(),
            context.RequestAborted
        );
    }
}
