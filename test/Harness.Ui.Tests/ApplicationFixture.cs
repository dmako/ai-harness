using System.Text.Json.Nodes;

namespace Harness.Ui.Tests;

/// <summary>
/// A made-up repository of Argo CD applications as the server answers it: seven of them, a chart of its own and folders
/// of manifests. Beside <see cref="DeploymentFixture"/>, whose resources they deploy.
/// </summary>
internal static class ApplicationFixture
{
    public const string Folder = "platform/ingress-config";

    /// <summary>In the order the server gives: by wave, then by name.</summary>
    public static readonly string[] Names = ["certs", "ingress", "vault", "argo", "monitoring", "shop", "tenants"];

    public const string Applications = """
        [
          {"id":"certs","kind":"Application","name":"certs","file":"apps/certs.yaml","project":"default","wave":-1,"cluster":"https://kubernetes.default.svc","namespace":"certs","automated":true,"prune":true,"self_heal":true,
           "sources":[{"kind":"chart","repository":"https://charts.example.com/stable","chart":"certs","revision":"1.17.2","value_files":[],"inline":true}],"generators":[],"deploys":[]},
          {"id":"ingress","kind":"Application","name":"ingress","file":"apps/ingress.yaml","project":"default","wave":-1,"cluster":"https://kubernetes.default.svc","namespace":"ingress","automated":true,"prune":true,"self_heal":false,
           "sources":[{"kind":"chart","repository":"registry.example.com/charts","chart":"ingress","revision":"33.*","value_files":["$here/platform/ingress-config/values.yaml"]},
                      {"kind":"values","repository":"https://git.example.com/shop/platform.git","revision":"main","ref":"here","value_files":[]},
                      {"kind":"local","repository":"https://git.example.com/shop/platform.git","revision":"main","path":"platform/ingress-config","holds":"manifests","value_files":[]}],"generators":[],"deploys":[]},
          {"id":"vault","kind":"Application","name":"vault","file":"apps/vault.yaml","project":"default","wave":-1,"cluster":"","namespace":"vault","automated":false,"prune":false,"self_heal":false,
           "sources":[{"kind":"local","repository":"https://git.example.com/shop/mirror.git","revision":"HEAD","path":"platform/vault","holds":"kustomize","assumed":true,"value_files":[]}],"generators":[],"deploys":[]},
          {"id":"argo","kind":"Application","name":"argo","file":"apps/argo.yaml","project":"default","wave":0,"cluster":"https://kubernetes.default.svc","namespace":"argo","automated":true,"prune":true,"self_heal":true,
           "sources":[{"kind":"local","repository":"https://git.example.com/shop/platform.git","revision":"main","path":"platform/argo","holds":"chart","value_files":["values.yaml"]}],"generators":[],"deploys":[]},
          {"id":"monitoring","kind":"Application","name":"monitoring","file":"apps/monitoring.yaml","project":"operations","wave":0,"cluster":"production-north","namespace":"","automated":true,"prune":false,"self_heal":false,
           "sources":[{"kind":"external","repository":"https://git.example.org/tools/monitoring.git","revision":"v2.1.0","path":"deploy/overlays/north","value_files":[],"note":"it is another Git repository, which harness does not fetch"}],"generators":[],"deploys":[]},
          {"id":"shop","kind":"Application","name":"shop","file":"apps/shop.yaml","project":"default","wave":0,"cluster":"https://kubernetes.default.svc","namespace":"shop","automated":true,"prune":true,"self_heal":true,
           "sources":[{"kind":"chart","repository":"https://charts.example.com/stable","chart":"web-shop","revision":"1.4.0","value_files":[]}],"generators":[],"deploys":[]},
          {"id":"tenants","kind":"ApplicationSet","name":"tenants","file":"apps/tenants.yaml","project":"default","wave":5,"cluster":"","namespace":"","automated":false,"prune":false,"self_heal":false,
           "sources":[{"kind":"chart","repository":"https://charts.example.com/stable","chart":"tenant","revision":"0.3.0","value_files":[]}],"generators":["list","git"],"deploys":[]}
        ]
        """;

    public const string Manifests = """
        [{"path":"platform/ingress-config","files":3,"resources":4},{"path":"platform/vault","files":1,"resources":1},{"path":"","files":1,"resources":1}]
        """;

    private const string Chart = """
        [{"chart":{"path":"platform/argo","name":"argo","version":"0.1.0","app_version":"","description":"","library":false,"dependencies":[]},
          "environments":[{"id":"default","name":"default","kind":"defaults","value_files":[]}]}]
        """;

    /// <summary>The application's document as the server answers it, its own values hidden there.</summary>
    public const string Document = """
        {"resource":{"id":"Application.argoproj.io/certs","kind":"Application","name":"certs","group":"other","api_version":"argoproj.io/v1alpha1","origin":"declared","known":false,"file":"apps/certs.yaml"},
         "yaml":"apiVersion: argoproj.io/v1alpha1\nkind: Application\nmetadata:\n  name: certs\nspec:\n  source:\n    helm:\n      valuesObject: (hidden)\n","cut":false}
        """;

    /// <summary>A registry's chart that is not on this machine yet.</summary>
    public const string MissingChart = """
        ,"dependencies":[{"name":"certs","range":"1.17.2","repository":"https://charts.example.com/stable","state":"missing","parent":"","locked":false,"tags":[],"host":"charts.example.com"}],
         "downloads":[{"host":"charts.example.com","charts":["certs 1.17.2"]}]
        """;

    public const string Links = """
        {"links":[{"application":"shop","source":0,"project":"prj_shop","name":"web-shop","chart":"deploy/web-shop"}]}
        """;

    /// <summary>The platform's applications, its chart and its manifests.</summary>
    public static FixtureApi PlatformApi(string deployment = "helm", bool charts = true, bool applications = true)
    {
        var api = DeploymentFixture.ShopApi(code: false, deployment);
        const string Api = DeploymentFixture.Root;
        api.Answers[Api + "/helm"] =
            $$"""{"charts":{{(charts ? Chart : "[]")}},"applications":{{(applications ? Applications : "[]")}},"manifests":{{Manifests}}}""";
        api.Answers[Api + "/helm/links"] = Links;
        foreach (var name in Names)
        {
            api.Answers[$"{Api}/helm/deployment?application={name}"] = Deployed("application", name);
        }
        api.Answers[Api + "/helm/deployment?application=certs"] = Deployed(
            "application",
            "certs",
            "[]",
            "[]",
            MissingChart
        );
        api.Answers[Api + "/helm/deployment?application=monitoring"] = Deployed(
            "application",
            "monitoring",
            "[]",
            "[]",
            ""","notes":["its source, https://git.example.org/tools/monitoring.git deploy/overlays/north, is not in this repository and is not drawn"]"""
        );
        foreach (var folder in new[] { Folder, "platform/vault", "." })
        {
            api.Answers[$"{Api}/helm/deployment?manifests={Uri.EscapeDataString(folder)}"] = Deployed(
                "manifests",
                folder
            );
        }
        api.Answers[Api + "/helm/resource?application=certs"] = Document;
        return api;
    }

    /// <summary>What an application or a folder deploys: no chart and no environment, as the server says it.</summary>
    public static string Deployed(
        string key,
        string id,
        string resources = DeploymentFixture.Resources,
        string? links = null,
        string more = ""
    )
    {
        var answer = links is null
            ? DeploymentFixture.Deployment("default", resources, more: more)
            : DeploymentFixture.Deployment("default", resources, links, more);
        var node = JsonNode.Parse(answer)!;
        node["chart"] = "";
        node[key] = id is "." ? "" : id;
        node["namespace"] = id;
        return node.ToJsonString();
    }
}
