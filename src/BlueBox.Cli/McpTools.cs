using System.Globalization;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal sealed class McpError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    internal static McpError Parameters(string message) => new(-32602, message);
}

internal static class McpTools
{
    private sealed record Field(string Name, string Description, string Type = "string", bool Required = false,
        int Minimum = 0, int Maximum = int.MaxValue)
    {
        internal Dictionary<string, object> Schema()
        {
            var schema = new Dictionary<string, object> { ["type"] = Type, ["description"] = Description };
            if (Type == "string") schema["minLength"] = 1;
            if (Type == "integer") { schema["minimum"] = Minimum; schema["maximum"] = Maximum; }
            return schema;
        }

        internal string? Read(JsonElement value)
        {
            if (Type == "string" && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                return value.GetString();
            if (Type == "boolean" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return value.GetBoolean() ? "true" : null;
            if (Type == "integer" && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) &&
                number >= Minimum && number <= Maximum)
                return number.ToString(CultureInfo.InvariantCulture);
            throw McpError.Parameters($"Invalid {Type} argument: {Name}.");
        }
    }

    private sealed record Tool(string Description, string? Input, params Field[] Fields);
    private static Field Text(string name, string description, bool required = false) => new(name, description, Required: required);
    private static Field Flag(string name, string description) => new(name, description, "boolean");
    private static Field Integer(string name, string description, int min, int max) => new(name, description, "integer", Minimum: min, Maximum: max);

    private static readonly Field InputPath = Text("path", "Local input file or directory.", true);
    private static readonly Field SourceRoot = Text("sourceRoot", "Read-only game source directory.", true);
    private static readonly Field Output = Text("output", "Destination outside the source/staged directory.", true);
    private static readonly Field Project = Text("project", "BlueBox project directory.", true);
    private static readonly Field Rules = Text("rules", "Explicit organization rules JSON file.");
    private static readonly Field Register = Flag("register", "Register the project in the portable library.");
    private static readonly Field Settings = Text("settingsPath", "Library settings file when register is true. Defaults to portable Data/settings.json.");
    private static readonly Field Exclude = Text("excludeSourceList", "Path to a JSON array of source paths to exclude.");
    private static readonly Field Reader = Text("readerPlan", "Path to a JSON mapping from source paths to reader IDs.");
    private static readonly Field NoDecode = Flag("noDecode", "Keep the supplied files without decoding supported media.");

    private static readonly Dictionary<string, Tool> Definitions = new()
    {
        ["capabilities"] = new("List BlueBox engines, formats, operations, and transport capabilities.", null),
        ["db query"] = new("Query the local format registry by engine ID, extension, or file signature.", null,
            Text("engine", "Registered engine ID."), Text("ext", "File extension, e.g. .psb."),
            Text("magic", "One to sixteen hexadecimal signature bytes."), Flag("stats", "Include registry statistics.")),
        ["rules export"] = new("Read the effective organization rules and project layout.", null,
            Text("project", "Optional project directory whose rules should be included."), Rules),
        ["inspect"] = new("Inspect a file header or inventory the selected directory.", "path", InputPath,
            Integer("maxFiles", "Directory scan budget (default 20000).", 1, 200000), Integer("depth", "Directory scan depth (default 10).", 0, 10),
            Flag("hash", "Compute a complete SHA-256 even for large individual files.")),
        ["scan"] = new("Find extraction entrances in a game source directory.", "sourceRoot", SourceRoot, Exclude, Reader),
        ["extract"] = new("Extract a selected source into a BlueBox project.", "sourceRoot", SourceRoot, Output,
            Flag("noCompose", "Skip portrait composition."), Flag("noSemantic", "Disable embedding-based candidate matching."),
            Integer("entrance", "Zero-based entrance index from scan.", 0, int.MaxValue), Exclude, Reader, Rules, Register, Settings),
        ["decode"] = new("Decode media or export a verified compiled PSB scene.", "path", InputPath, Output,
            Text("format", "auto (default), png, tlg, pgd, g00, psb, nwa, fsb5 or webp.")),
        ["diagnose"] = new("Report missing assets, dialogue, and recommended actions.", "project", Project,
            Integer("sampleLimit", "Examples per diagnostic category (default 5).", 0, 100)),
        ["organize"] = new("Rebuild a project's organized result tree.", "project", Project,
            Flag("parseText", "Reparse native project text before organizing."), Rules, Register, Settings),
        ["ingest"] = new("Ingest externally staged assets and dialogue into a new project.", "stagedDir",
            Text("stagedDir", "Read-only staged input directory.", true), Output, Text("manifest", "Staged ingest manifest path."),
            Text("title", "Project title."), Text("engine", "Project engine."), Text("sourceRoot", "Original read-only source directory."),
            Rules, NoDecode, Flag("saveRules", "Save the supplied rules into the project."), Register, Settings),
        ["patch"] = new("Apply a checked asset/dialogue patch and record a rollback snapshot.", "project", Project,
            Text("patch", "Patch directory or manifest file.", true), NoDecode, Rules, Register, Settings),
        ["rollback"] = new("Restore a project to its pre-patch snapshot.", "project", Project,
            Text("snapshot", "Snapshot ID. Defaults to the most recent."), Register, Settings),
        ["workspace"] = new("Read the saved output preference and recent library projects.", null,
            Text("settingsPath", "Optional settings file to read. Defaults to portable Data/settings.json."))
    };

    internal static object List() => new
    {
        tools = AgentMcpCatalog.Commands.Select(command =>
        {
            var tool = Definitions[command];
            return new
            {
                name = AgentMcpCatalog.ToolName(command), description = tool.Description,
                inputSchema = new
                {
                    type = "object", properties = tool.Fields.ToDictionary(field => field.Name, field => field.Schema()),
                    required = tool.Fields.Where(field => field.Required).Select(field => field.Name), additionalProperties = false
                }
            };
        })
    };

    internal static CommandLine Bind(string name, JsonElement arguments)
    {
        string command = AgentMcpCatalog.Commands.FirstOrDefault(command => AgentMcpCatalog.ToolName(command) == name)
            ?? throw McpError.Parameters("Unknown BlueBox tool.");
        var tool = Definitions[command];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? input = null;
        if (arguments.ValueKind != JsonValueKind.Undefined)
        {
            if (arguments.ValueKind != JsonValueKind.Object) throw McpError.Parameters("arguments must be an object.");
            foreach (var property in arguments.EnumerateObject())
            {
                var field = tool.Fields.FirstOrDefault(field => field.Name == property.Name);
                if (field == null || !seen.Add(field.Name)) throw McpError.Parameters("Unknown or duplicate tool argument: " + property.Name);
                string? value = field.Read(property.Value);
                if (field.Name == tool.Input) input = value;
                else if (value != null)
                {
                    string key = "--" + JsonNamingPolicy.KebabCaseLower.ConvertName(field.Name);
                    values.Add(key, field.Type == "boolean" ? null : value);
                }
            }
        }
        foreach (var field in tool.Fields)
            if (field.Required && !seen.Contains(field.Name)) throw McpError.Parameters("Missing tool argument: " + field.Name);
        if (command != "workspace" && values.ContainsKey("--settings-path") && !values.ContainsKey("--register"))
            throw McpError.Parameters("settingsPath requires register: true.");
        return new CommandLine(command, input, values);
    }

    internal static async Task<object> CallAsync(AgentCommands service, CommandLine command, CancellationToken token)
    {
        Program.Envelope envelope;
        try
        {
            var result = await Program.Execute(service, command, report: null, progress: null, token);
            envelope = new(1, command.Name, true, result.ExitCode, result.Data, result.Warnings ?? [], null);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            envelope = Program.Failure(command.Name, error);
        }
        token.ThrowIfCancellationRequested();
        string text = JsonSerializer.Serialize(envelope, DataJson.LineOptions);
        return new { content = new[] { new { type = "text", text } }, structuredContent = envelope, isError = !envelope.Ok };
    }
}
