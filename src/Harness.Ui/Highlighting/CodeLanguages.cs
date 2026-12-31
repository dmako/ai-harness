namespace Harness.Ui.Highlighting;

/// <summary>The languages that are highlighted, by the names a code block may give them.</summary>
internal static class CodeLanguages
{
    private static readonly Dictionary<string, CodeLanguage> ByName = Create();

    /// <summary>The language called <paramref name="name"/> in any case; null when it is not highlighted.</summary>
    public static CodeLanguage? Find(string? name) => name is null ? null : ByName.GetValueOrDefault(name);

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

        Add(new CSharpLanguage(), "csharp", "cs", "c#", "csx");
        Add(new JsonLanguage(), "json", "jsonc", "json5", "jsonl");
        Add(new MarkupLanguage("script", "style"), "html", "htm", "xhtml");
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
        Add(new ShellLanguage(), "shellscript", "bash", "ksh", "sh", "shell", "zsh");
        Add(new TomlLanguage(), "toml");
        Add(new YamlLanguage(), "yaml", "yml");
        return languages;
    }
}
