using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public static class AgentMcpCatalog
{
    public const string ServerName = "bluebox";
    public const string Executable = "bluebox-cli.exe";
    public const string Argument = "--mcp";

    public static IReadOnlyList<string> Commands { get; } = Array.AsReadOnly<string>(
        ["capabilities", "db query", "rules export", "inspect", "kirikiri inspect", "pe", "probe", "scan", "extract", "decode", "diagnose",
         "organize", "ingest", "patch", "voice-align", "rollback", "workspace", "local-engine list", "local-engine preflight", "local-engine dry-run", "local-engine verify-oracle", "local-engine propose", "local-engine withdraw",
         "issue-proposal prepare", "issue-proposal submit", "issue-proposal list", "issue-proposal show", "issue-proposal revise",
         "tool-library search", "tool-library list", "tool-library get", "tool-library manage", "compatibility search",
         "co request", "co invoke", "co status", "co cancel", "co result", "co finish"]);

    public static string ToolName(string command) => "bluebox_" +
        command.Replace("tool-library ", "tool ", StringComparison.Ordinal).Replace(' ', '_').Replace('-', '_');

    public sealed record Resource(string Uri, string Name, string MimeType);

    public static IReadOnlyList<Resource> Resources { get; } = Array.AsReadOnly<Resource>(
    [
        new("bluebox://skill/SKILL.md", "BlueBox agent guide", "text/markdown"),
        new(AgentGuideCatalog.OrganizeRulesUri, "Organization rules", "text/markdown"),
        new(AgentGuideCatalog.ProjectSchemaUri, "Project schema", "text/markdown"),
        new(AgentGuideCatalog.SandboxHxv4Uri, "Hxv4 sandbox workflow", "text/markdown"),
        new(AgentGuideCatalog.SandboxTraceUri, "Read-only sandbox observation", "text/markdown"),
        new(AgentGuideCatalog.FailureAttributionUri, "Failure attribution", "text/markdown"),
        new(AgentGuideCatalog.IssueAndIntakeUri, "Issue feedback and verified intake", "text/markdown"),
        new("bluebox://skill/examples/workflows.md", "Example workflows", "text/markdown"),
        new("bluebox://capabilities", "BlueBox capabilities", "application/json"),
        new("bluebox://rules/effective", "Effective portable organization rules", "application/json"),
        new("bluebox://workspace", "Portable library workspace context", "application/json")
    ]);

    internal static object Describe() => new
    {
        command = Executable, args = new[] { Argument }, transport = "stdio",
        tools = Commands.Select(ToolName), resources = Resources.Select(resource => resource.Uri)
    };
}

public sealed partial class AgentCommands
{
    public string ReadMcpResource(string uri)
    {
        var resource = AgentMcpCatalog.Resources.FirstOrDefault(item => item.Uri == uri)
            ?? throw new KeyNotFoundException("Unknown BlueBox resource URI.");
        if (resource.Uri == "bluebox://capabilities") return JsonSerializer.Serialize(Capabilities().Data, DataJson.LineOptions);
        if (resource.Uri == "bluebox://rules/effective") return JsonSerializer.Serialize(Rules().Data, DataJson.LineOptions);
        if (resource.Uri == "bluebox://workspace") return JsonSerializer.Serialize(Workspace().Data, DataJson.LineOptions);

        // Resolve only the canonical, allowlisted URI. Apply the same component/reparse checks as CLI inputs.
        string path = AgentPaths.Input(SafeFiles.Child(BlindRoundPaths.Current?.Package ?? portableRoot, resource.Uri["bluebox://".Length..]), directory: false);
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) throw new InvalidDataException("Bundled skill resource exceeds 1 MiB.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }
}
