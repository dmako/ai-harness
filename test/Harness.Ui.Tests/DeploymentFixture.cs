using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Ui.Tests;

/// <summary>
/// A made-up shop's charts as the server answers them: "shop" with the environments default, dev, prod and preview (a
/// layer over dev), a library chart, and one generated with hundreds of resources.
/// </summary>
internal static class DeploymentFixture
{
    public const string Root = "/api/projects/prj_fixture";
    public const string Address = "#/p/prj_fixture/architecture/deployment";

    public const string Charts = """
        {"charts":[
          {"chart":{"path":"deploy/shop","name":"shop","version":"1.4.0","app_version":"1.4.0","description":"","library":false,"dependencies":[]},
           "environments":[
             {"id":"default","name":"default","kind":"defaults","value_files":[]},
             {"id":"dev","name":"dev","kind":"file","value_files":["deploy/shop/values-dev.yaml"]},
             {"id":"prod","name":"prod","kind":"folder","value_files":["deploy/shop/prod/base.yaml","deploy/shop/prod/web.yaml"]},
             {"id":"preview","name":"preview","kind":"layer","value_files":["deploy/shop/values-dev.yaml","deploy/shop/preview/base.yaml"],"over":"dev"}]},
          {"chart":{"path":"deploy/common","name":"common","version":"0.2.0","app_version":"","description":"","library":true,"dependencies":[]},
           "environments":[{"id":"default","name":"default","kind":"defaults","value_files":[]}]}]}
        """;

    /// <summary>The shop with one chart, so that no chart is chosen.</summary>
    public static string OneChart
    {
        get
        {
            var all = JsonNode.Parse(Charts)!;
            all["charts"]!.AsArray().RemoveAt(1);
            return all.ToJsonString();
        }
    }

    public const string Resources = """
        [
          {"id":"Ingress.networking.k8s.io/shop","kind":"Ingress","name":"shop","group":"entry","api_version":"networking.k8s.io/v1","origin":"declared","known":true,"file":"templates/ingress.yaml","path":"deploy/shop/templates/ingress.yaml","hosts":["shop.example.com","a-very-long-host-name-that-does-not-end.for-a-customer.region-one.shop.example.com"]},
          {"id":"Service/web","kind":"Service","name":"web","group":"service","api_version":"v1","origin":"declared","known":true,"file":"templates/service.yaml","path":"deploy/shop/templates/service.yaml","type":"ClusterIP","ports":[{"name":"http","port":"80","protocol":"TCP","target":"8080"}]},
          {"id":"Deployment.apps/web","kind":"Deployment","name":"web","group":"workload","api_version":"apps/v1","origin":"declared","known":true,"file":"templates/web.yaml","path":"deploy/shop/templates/web.yaml","replicas":"2","images":[{"container":"web","image":"registry.example.com/shop/web:1.4.0","init":false},{"container":"wait","image":"busybox:1.37","init":true}],"ports":[{"name":"http","port":"8080","protocol":"TCP","container":"web"}]},
          {"id":"ConfigMap/web","kind":"ConfigMap","name":"web","group":"configuration","api_version":"v1","origin":"declared","known":true,"file":"templates/web.yaml","path":"deploy/shop/templates/web.yaml","keys":["LOG_LEVEL","features.json"]},
          {"id":"Secret/login","kind":"Secret","name":"login","group":"configuration","api_version":"v1","origin":"declared","known":true,"file":"charts/auth/templates/secret.yaml","type":"Opaque","keys":["user","password"]},
          {"id":"Secret/tls","kind":"Secret","name":"tls","group":"configuration","api_version":"v1","origin":"external","known":true,"file":""},
          {"id":"PersistentVolumeClaim/files","kind":"PersistentVolumeClaim","name":"files","group":"storage","api_version":"v1","origin":"declared","known":true,"file":"templates/files.yaml","path":"deploy/shop/templates/files.yaml","storage":"10Gi"},
          {"id":"ServiceAccount/web","kind":"ServiceAccount","name":"web","group":"access","api_version":"v1","origin":"declared","known":true,"file":"templates/web.yaml","path":"deploy/shop/templates/web.yaml"},
          {"id":"Gadget.example.com/one","kind":"Gadget","name":"one","group":"other","api_version":"example.com/v1","origin":"declared","known":false,"file":"templates/gadget.yaml","path":"deploy/shop/templates/gadget.yaml"}
        ]
        """;

    private const string Links = """
        [
          {"from":"Ingress.networking.k8s.io/shop","to":"Service/web","kind":"routes"},
          {"from":"Ingress.networking.k8s.io/shop","to":"Secret/tls","kind":"uses"},
          {"from":"Service/web","to":"Deployment.apps/web","kind":"selects"},
          {"from":"Deployment.apps/web","to":"ConfigMap/web","kind":"uses"},
          {"from":"Deployment.apps/web","to":"Secret/login","kind":"uses","optional":true},
          {"from":"Deployment.apps/web","to":"PersistentVolumeClaim/files","kind":"uses"},
          {"from":"Deployment.apps/web","to":"ServiceAccount/web","kind":"uses"}
        ]
        """;

    /// <summary>What the shop deploys in <paramref name="environment"/>.</summary>
    public static string Deployment(
        string environment,
        string resources = Resources,
        string links = Links,
        string more = ""
    )
    {
        var known = JsonNode.Parse(Charts)!["charts"]!
            .AsArray()
            .SelectMany(chart => chart!["environments"]!.AsArray())
            .First(one => one!["id"]!.GetValue<string>() == environment);
        return $$"""
            {"chart":"deploy/shop","environment":{{known!.ToJsonString()}},"release":"shop","namespace":"default",
             "resources":{{resources}},"links":{{links}},"cut":false{{more}}}
            """;
    }

    /// <summary>A missing chart that can be downloaded, one that cannot, and files that failed for each reason.</summary>
    public const string Troubles = """
        ,"dependencies":[
          {"name":"cache","range":"^18.0.0","repository":"https://charts.example.com/stable","state":"missing","parent":"","locked":false,"tags":[],"host":"charts.example.com"},
          {"name":"auth","range":"1.x","repository":"file://../auth","state":"vendored","version":"1.2.0","parent":"","locked":false,"tags":[]},
          {"name":"base","range":"2.x","repository":"@internal","state":"missing","parent":"auth","locked":false,"tags":[],"problem":{"kind":"repository","reason":"@internal is a name of helm's own configuration.","fix":"Write the repository's address in Chart.yaml."}}],
         "downloads":[{"host":"charts.example.com","charts":["cache ^18.0.0"]}],
         "failures":[
          {"file":"templates/worker.yaml","kind":"unsupported","reason":"the function getHostByName is not supported"},
          {"file":"templates/queue.yaml","kind":"chart","reason":"queue.url is required"},
          {"file":"templates/cache.yaml","kind":"dependency","reason":"no template common.labels"}],
         "notes":["templates/NOTES.txt is not shown."]
        """;

    public const string Yaml = """
        {"resource":{"id":"Deployment.apps/web","kind":"Deployment","name":"web","group":"workload","api_version":"apps/v1","origin":"declared","known":true,"file":"templates/web.yaml"},
         "yaml":"apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: web\nspec:\n  replicas: 2\n","cut":false}
        """;

    public const string Comparison = """
        {"chart":"deploy/shop","from":"dev","to":"prod","same":5,"incomplete":true,"secrets":["Secret/login"],
         "changes":[
           {"state":"changed","kind":"Deployment","name":"web","group":"workload","from_id":"Deployment.apps/web","to_id":"Deployment.apps/web",
            "fields":[{"path":"spec.replicas","from":"1","to":"2"},{"path":"spec.template.spec.containers[web].resources.limits.memory","to":"512Mi"}]},
           {"state":"added","kind":"ServiceAccount","name":"web","group":"access","to_id":"ServiceAccount/web","fields":[]},
           {"state":"removed","kind":"CronJob","name":"seed","group":"workload","from_id":"CronJob.batch/seed","fields":[]}]}
        """;

    /// <summary>The project's API with the shop: its structure says that there is a chart, and whether there is code.</summary>
    public static FixtureApi ShopApi(bool? code = true, string? deployment = "helm")
    {
        var api = new FixtureApi();
        api.Answers[Root + "/structure"] = Structure(code, deployment);
        api.Answers[Root + "/helm"] = Charts;
        foreach (var environment in new[] { "default", "dev", "prod", "preview" })
        {
            api.Answers[$"{Root}/helm/deployment?environment={environment}"] = Deployment(environment);
        }
        api.Answers[Root + "/helm/resource"] = Yaml;
        api.Answers[Root + "/helm/compare"] = Comparison;
        return api;
    }

    public static string Structure(bool? code, string? deployment)
    {
        var file = Path.Combine(Fixtures.Folder, "api", "projects", "{id}", "structure.json");
        var data = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (code is false)
        {
            data = new()
            {
                ["known"] = false,
                ["language"] = "",
                ["has_csharp"] = false,
            };
        }
        data["has_code"] = code;
        data["deployment"] = deployment;
        if (code is null)
        {
            data.Remove("has_code");
        }
        if (deployment is null)
        {
            data.Remove("deployment");
        }
        return data.ToJsonString();
    }

    /// <summary>A chart of <paramref name="services"/> services, five resources each: route, service, workload, settings.</summary>
    public static string Large(int services)
    {
        JsonArray resources = [];
        JsonArray links = [];
        for (var i = 0; i < services; i++)
        {
            var name = "part-" + i.ToString("D3", CultureInfo.InvariantCulture);
            (string Kind, string Group)[] parts =
            [
                ("Ingress", "entry"),
                ("Service", "service"),
                ("Deployment", "workload"),
                ("ConfigMap", "configuration"),
                ("PersistentVolumeClaim", "storage"),
            ];
            foreach (var (kind, group) in parts)
            {
                resources.Add(
                    new JsonObject
                    {
                        ["id"] = $"{kind}/{name}",
                        ["kind"] = kind,
                        ["name"] = name,
                        ["group"] = group,
                        ["origin"] = "declared",
                        ["known"] = true,
                        ["file"] = "templates/all.yaml",
                    }
                );
            }
            foreach (var (from, to) in new[] { (0, 1), (1, 2), (2, 3), (2, 4) })
            {
                links.Add(
                    new JsonObject
                    {
                        ["from"] = $"{parts[from].Kind}/{name}",
                        ["to"] = $"{parts[to].Kind}/{name}",
                        ["kind"] = "uses",
                    }
                );
            }
        }
        return Deployment("default", resources.ToJsonString(), links.ToJsonString());
    }

    /// <summary>JSON text of a string, for a fixture written by hand.</summary>
    public static string Quote(string text) => JsonSerializer.Serialize(text);
}
