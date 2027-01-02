namespace Harness.Ui.Highlighting;

/// <summary>The languages that are highlighted, by the names a code block may give them.</summary>
internal static class CodeLanguages
{
    private static readonly Dictionary<string, CodeLanguage> ByName = Create();

    /// <summary>
    /// The files whose names or extensions are not a language's name already: whole names, and extensions with their dot.
    /// </summary>
    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dockerfile"] = "docker",
        ["Containerfile"] = "docker",
        ["Makefile"] = "make",
        ["GNUmakefile"] = "make",
        [".bash_profile"] = "sh",
        [".bashrc"] = "sh",
        [".profile"] = "sh",
        [".zshrc"] = "sh",
        ["Cargo.lock"] = "toml",
        ["poetry.lock"] = "toml",
        ["uv.lock"] = "toml",
        [".clang-format"] = "yaml",
        ["COMMIT_EDITMSG"] = "gitcommit",
        [".arb"] = "json",
        [".code-workspace"] = "json",
        [".ipynb"] = "json",
        [".slnf"] = "json",
        [".webmanifest"] = "json",
        [".config"] = "xml",
        [".fsproj"] = "xml",
        [".manifest"] = "xml",
        [".nuspec"] = "xml",
        [".plist"] = "xml",
        [".sqlproj"] = "xml",
        [".vbproj"] = "xml",
        [".wxs"] = "xml",
        [".xsl"] = "xml",
        [".pyi"] = "python",
        [".pyw"] = "python",
    };

    /// <summary>The language called <paramref name="name"/> in any case; null when it is not highlighted.</summary>
    public static CodeLanguage? Find(string? name) => name is null ? null : ByName.GetValueOrDefault(name);

    /// <summary>
    /// The language of a file, by its name (Dockerfile) or its extension; null when it is not highlighted. A folder's
    /// name has no meaning here: ask only for files.
    /// </summary>
    public static CodeLanguage? OfFile(string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var extension = Path.GetExtension(name);
        return Find(Files.GetValueOrDefault(name))
            ?? Find(Files.GetValueOrDefault(extension) ?? extension.TrimStart('.'))
            // Dockerfile.dev, Makefile.win
            ?? Find(Files.GetValueOrDefault(name.Split('.')[0]));
    }

    private static Dictionary<string, CodeLanguage> Create()
    {
        var languages = new Dictionary<string, CodeLanguage>(StringComparer.OrdinalIgnoreCase);
        void Add(CodeLanguage language, params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                languages.Add(name, language);
            }
        }

        var javascript = new JavaScriptLanguage();
        var css = new CssLanguage();
        var shell = new ShellLanguage();
        Add(new CSharpLanguage(), "csharp", "cs", "c#", "csx");
        Add(new JsonLanguage(), "json", "jsonc", "json5", "jsonl");
        Add(new MarkupLanguage(("script", javascript), ("style", css)), "html", "htm", "xhtml");
        Add(
            new MarkupLanguage(),
            "xml",
            "axaml",
            "csproj",
            "props",
            "resx",
            "slnx",
            "svg",
            "targets",
            "xaml",
            "xsd",
            "xslt"
        );
        Add(new PowerShellLanguage(), "powershell", "ps1", "psd1", "psm1", "pwsh");
        Add(shell, "shellscript", "bash", "ksh", "sh", "shell", "zsh");
        Add(new TomlLanguage(), "toml");
        Add(new YamlLanguage(), "yaml", "yml");
        Add(new BatLanguage(), "bat", "batch", "cmd", "dosbatch");
        Add(css, "css");
        Add(new CssLanguage(scss: true), "scss");
        Add(new DartLanguage(), "dart");
        Add(new DiffLanguage(), "diff", "patch");
        Add(new DockerLanguage(shell), "docker", "containerfile", "dockerfile");
        Add(new GitLanguage(), "git");
        Add(new GitLanguage(rebase: false), "gitcommit", "commit", "git-commit");
        Add(new GitLanguage(rebase: true), "git-rebase", "git-rebase-todo", "gitrebase");
        Add(new GoLanguage(), "go", "golang");
        Add(javascript, "javascript", "cjs", "js", "jsx", "mjs");
        Add(new JavaScriptLanguage(typed: true), "typescript", "cts", "mts", "ts", "tsx");
        Add(new MakeLanguage(), "make", "makefile", "mk");
        Add(new PythonLanguage(), "python", "py", "python3");
        Add(new RustLanguage(), "rust", "rs");
        Add(new SqlLanguage(), "sql", "mysql", "plsql", "postgres", "postgresql", "tsql");
        return languages;
    }
}
