# Rendering Helm charts

Source: [`src/Harness.Infrastructure/Architecture/Helm`](../../src/Harness.Infrastructure/Architecture/Helm).

`IHelmRenderer` finds a repository's charts and renders one with chosen value
files, without `helm`, a cluster, another process or the network. `HelmRenderer`
is harness's own evaluator of Go templates; it follows **Helm 3.22.2** (Go 1.26,
Sprig 3.3.0). HelmSharp 2.3.0 was tried first and rejected (TASK-0303): most of a
set of one-line templates gave another result than helm without saying so, a
render could not be stopped, and it brought Native AOT warnings. No package was
added; the projects whose behaviour the code follows are in
[the third-party notices](../third-party-notices).

## What a render gives

- `HelmRenderResult.Manifests`: each document with its template file.
- `Failures`: each template that failed, with its file, a reason and a kind. The
  others are still returned.
- `Dependencies`: every declared dependency and whether it is vendored (in
  `charts/`), cached (given in `HelmRenderRequest.Archives`), missing, disabled
  or of a wrong version. One in a `charts/` folder Git ignores counts as missing.
- `Notes`: what the reader should know, such as placeholders.

| Kind | Meaning |
|---|---|
| `chart` | the chart's own error: `required`, `fail`, a template that is not defined, a value under nothing |
| `unsupported` | valid Helm that harness does not evaluate; the reason names it |
| `dependency` | it needs a dependency that is not there |
| `limit` | a limit on time, output, memory or recursion |
| `unknown` | it cannot be told whose fault it is, such as rendered text that is not YAML |

Only `chart` blames the chart. Rendered text can hold secrets: it is never logged
or cached, and a manifest does not print its text. Reasons do not quote values that
may be secret.

## Untrusted input

A chart is data. Every loop turn, value and character is counted in `HelmBudget`
before the memory is taken, so a limit or a cancelled token ends the work itself;
the render has a thread of its own that ends with the task. One template may take
half of the time and work left, so the others still get their turn. Regular
expressions run on .NET's non-backtracking engine with the time left as timeout.
`.Files` holds only listed files of the chart, links out of it excluded.

## Downloaded dependencies

[`Helm/Download`](../../src/Harness.Infrastructure/Architecture/Helm/Download)
keeps reading and downloading apart:

- `HelmDependencyReader` tells the states and gives a render its cached charts
  (`Supply`). It has no HTTP client, so nothing that uses it can send a request.
- `HelmChartDownloader` is the only code that does, called by `POST
  helm/download` alone. It takes the hosts the user agreed to, checks every chart in
  memory as a render would unpack it, and writes the cache at the very end.
- `HelmChartCache` is keyed by repository, name, version and digest. The digest is
  in the file's name and checked on every read.

`Chart.yaml`, an index, a registry's answers and redirects all name addresses, and
all are untrusted. `HelmSource` turns a repository into a URL without a login or
into a reason. `HelmHttp` checks every further address: http(s) only, no login, no
step from https to http, and none more internal than the repository
(public < private network < this computer < link-local). It looks the name up
itself before the request, so a DNS server that changes its answer in between is
not caught. Behind a proxy that resolves names, only literal addresses and names
this computer knows are checked.

Only the chart's own dependencies are downloaded, as helm does; one that a
dependency lacks stays missing.

## Environments, resources and links

- `HelmEnvironments` finds the environments from the files beside a chart; the
  reference's *Helm charts: environments, resources and links* has the rules.
- `HelmDeploymentReader` is the way in: it finds the environment by its id, takes
  the cached dependencies, renders and reads the result. `UiReadService.Helm`
  answers from it.
- [`Architecture/Kubernetes`](../../src/Harness.Infrastructure/Architecture/Kubernetes)
  turns YAML documents into resources (`KubernetesReader`), links (`KubernetesLinker`)
  and a comparison (`KubernetesComparer`). It takes a file's name and a text and knows
  nothing of charts, so that plain manifests can use it.
- `ViewCache.HelmAsync` keeps the last 12 results, at most 64 MB, in memory. The key is
  the repository's HEAD and working tree, the chart, the environment and
  `HelmChartCache.State()`. Requests for the same one share a render, which is
  cancelled when the last of them is closed (`SharedResults`).

**Secrets.** `KubernetesSecrets.Clean` copies a document without the values of
Secrets before anything else sees it. Facts, links and the YAML answered are made
from that copy: the YAML is written anew, so comments are gone too, keys are sorted and
numbers look as `toYaml` writes them. `HelmReasons` keeps values that may be secret
out of the failures of a render: values under names such as `password`, those of
rendered Secrets and, for a template that mentions a Secret, any value. Text that
is also in the templates is the chart's own and stays. A message about YAML never
quotes it.

To support another kind, add it to `KubernetesKinds` with its group; for its
references add a case to `KubernetesLinker` and one to `KubernetesReaderTests.References`.

## Applications and manifests

A repository's Argo CD applications and plain manifests use the same reader, links,
page and findings (TASK-0308).

- `ManifestIndex` (in `Architecture/Kubernetes`) tells which files hold manifests or
  applications by the bytes `apiVersion` and `kind` at the start of a line, without parsing
  YAML. `AnalysisRepository.Manifests` makes it once per opened repository, as every
  structure answer needs it: about 40 ms for 58,000 files, 326 of them YAML. A file of another
  tool that has both fields goes into its lists (`Other`, `Tools`).
- [`Architecture/Argo`](../../src/Harness.Infrastructure/Architecture/Argo): `ArgoReader` reads
  the applications and decides what each source is, `ArgoFolder` which files Argo CD would
  take from a folder, `ArgoDeployment` makes one set of resources from all sources of an application.
  It names what it leaves out in the notes and has no HTTP client.
- A chart of a registry becomes a `HelmRenderRequest` with `Remote` (what to download) and
  `Layers` (value files, values and parameters in order). `HelmDependencyReader` and
  `HelmChartDownloader` treat that chart as one more dependency, so hosts, checks and
  the cache are the same. The page sends an application's id, never an address.
- `ProjectCharts` matches charts with registered projects; the reference has the rule.
  `GET helm/links` is a request of its own, as it reads the charts of all projects.
- `ArgoSecrets` removes the values an application gives and logins in addresses, called by
  `KubernetesSecrets.Clean`. `SecretLines` does the same by lines for a piece of a file that is
  shown as somebody wrote it (`EvidenceSnippets`), and rather hides too much.
- `ChartProblems.Manifests.cs` has the rules for a missing target in manifests: it stays silent
  whenever the target may come from elsewhere.

## Problems as findings

A sync turns what is wrong with the charts into architecture findings
(`FindingSets.Charts.cs`, source tool `internal/charts`).

- `KubernetesProblems` has the rules about resources (references, requests and
  limits, probes, images). It knows no chart, so plain manifests can use it. Its
  details name kinds, names and images only: the other text of a document (`env`,
  `args`, ConfigMaps, annotations) can hold a credential.
- `ChartProblems` has the rules about a chart (failed templates, dependencies,
  `.helmignore`, credentials), decides what is only unknown, and merges
  environments. Only the failure kind `chart` becomes a finding; references need a
  render that is not `Incomplete`.
- A failure's reason is not copied: by design it may share a few characters with
  a secret. `Reason` recognises a missing template, an unset field and wrong syntax, and
  otherwise repeats only a text that stands literally in a template.
- `PlainCredentials` finds credentials and returns key paths alone. Its `Hide` is
  what `EvidenceSnippets` shows of a YAML file.
- The findings' fingerprint includes the cache of downloaded charts; it is not stored while
  a chart waits for time.

To add a kind, add its rule with a level in `DeploymentConfiguration`
(configuration example and validation), and its words in `Findings.Kind` and `Findings.Risk` of
`Harness.Ui`.

## The page

Architecture › Helm Chart (`DeploymentSection` and `DeploymentView` in `Harness.Ui`)
draws those answers; the client reads no YAML.

- `ArchitectureSections` decides on the server whether something is deployed
  (`deployment` of the structure answer: `helm`, `kubernetes` for only applications or
  manifests, or empty) and whether there is
  code. `ArchitectureViewModel.Arrange` lists the sections from it and `TitleOf` names
  this one, so another kind of deployment needs a value and a title there, not
  another page. Until the structure answer is there an address of the section waits.
- `DeployedFrom` says what is shown: the overview, an application, a chart in an
  environment, or a folder of manifests. The overview comes first when there are more
  applications than charts, or no chart. It asks for nothing more than `GET helm`; its nodes are
  links, and only the one pointed at shows its lines, as they pass behind the rows between.
  `DeploymentSection` is split by concern: `.Choice`, `.Applications`, `.Graph`, `.Explain`,
  `.Download`.
- A choice goes into the address (`Route.Options`) and the preference
  `deployment.<project>`. Every new choice, and leaving the section, cancels the
  request before it, so that an old answer cannot replace a newer one. Leaving also
  cancels a running download.
- `LayerGraph.NodeWidth` turns on the graph's uniform mode: all resources have the
  same size, so their places are known without building them, and only those in view are
  built, a few in each pass. The graph is then one Tab stop with arrow keys, since
  Tab cannot reach what is not built. [ui-performance.md](ui-performance.md) has the
  measurements.
- A download first reads `helm/dependencies` for the hosts and asks. When the server
  answers 409 (another host by now), the page asks again and marks the new ones.

## Differences from helm

- **The same every time.** Random functions, certificates and the clock give marked
  placeholders and a note: `randAlphaNum`, `randAlpha`, `randAscii`,
  `randNumeric`, `randBytes`, `randInt` (its lower bound), `shuffle` (unchanged),
  `uuidv4`, `bcrypt`, `htpasswd`, `genPrivateKey`, `genCA`, `genSelfSignedCert`,
  `genSignedCert` and their `WithKey` forms, and `now`, `ago`, `date` or
  `durationRound` where they need the present (2000-01-01). `keys` and `values`
  come in order.
- **No cluster and no network.** `lookup` gives an empty map and `getHostByName`
  an empty text, as `helm template` does.
- **Time is UTC.** Another zone is unsupported. The `os` path functions are those
  of Linux.
- **Not evaluated**, and reported as `unsupported`: `call`, `derivePassword`,
  `buildCustomCert`, `encryptAES`, `decryptAES`; complex numbers, infinity and
  NaN; `printf` with `%#v`, `%#q`, `%+q`, flags for `%x` of a text, a width over a
  million, or a format other than `%v` and `%s` for a struct; the words of an
  error that `fromYaml`, `fromJson`, `fromToml`, `b64dec` and `b32dec` give for
  invalid text (that there is an `Error` is known for unfinished YAML and for
  another shape); `fromToml` of dates; `toToml` of anything but a map; `chunk`
  below one; some regular expressions (repeating what can be empty, scripts such
  as `\p{Greek}`, text outside the basic plane, `(?i)` and `\b` beside letters
  that are not ASCII); case and word functions on letters outside the basic plane;
  fields of the chart's dependencies, build information and some methods of dates
  and versions.
- **`deepCopy` keeps what Go keeps.** A copy of the root context, `.Chart`,
  `.Capabilities` or `.Files` has the same types, fields and methods, so charts
  merge values into `deepCopy .` and pass that on. Objects a template cannot change
  are shared by the copy (`GoObject.Copied`); maps and lists are not. Two results of
  helm look odd and are followed: a copied `semver` is 0.0.0, since only public
  fields are copied, and `.Capabilities.KubeVersion` that went through a function
  prints as `{v1.37.0 1 37}` and has no `GitVersion`, since its methods need a
  pointer.
- `crds/` and `NOTES.txt` are not manifests. A `kubeVersion` that helm would
  refuse is a note, and hooks are listed like other manifests.

What harness renders is compared with recordings of the real helm: whole charts
and about 800 one-line templates that cover every function
(see [Helm recordings](../testing.md#helm-recordings)). To add a function, add it
to `HelmFunctions`, add cases and record them.
