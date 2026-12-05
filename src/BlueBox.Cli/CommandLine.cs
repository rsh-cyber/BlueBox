using System.Globalization;

namespace BlueBox.Cli;

internal sealed class CommandLine(string name, string? input, Dictionary<string, string?> options)
{
    internal string Name { get; } = name;
    internal string? Input { get; } = input;
    internal bool Has(string key) => options.ContainsKey(key);
    internal string? Get(string key) => options.GetValueOrDefault(key);

    private static readonly HashSet<string> GlobalOptions = new(StringComparer.Ordinal)
        { "--pretty", "--quiet", "--output-json" };
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
        { "--output-json", "--engine", "--ext", "--magic", "--max-files", "--depth", "--exclude-source-list",
          "--reader-plan", "--output", "--entrance", "--format", "--sample-limit", "--rules", "--project", "--manifest",
          "--title", "--source-root", "--patch", "--snapshot", "--settings-path" };
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
        { "--pretty", "--quiet", "--stats", "--hash", "--no-compose", "--no-semantic", "--parse-text",
          "--register", "--save-rules", "--no-decode" };

    internal static CommandLine Parse(string[] args, ref string command)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var words = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (!key.StartsWith("--", StringComparison.Ordinal))
            {
                words.Add(key);
                if (words.Count == 1) command = key;
                else if (words.Count == 2 && words[0] is "db" or "rules") command = words[0] + " " + key;
                continue;
            }
            string? value = null;
            if (ValueOptions.Contains(key))
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException("缺少选项的值：" + key);
                value = args[i];
            }
            else if (!Flags.Contains(key)) throw new ArgumentException("未知选项：" + key);
            if (!values.TryAdd(key, value)) throw new ArgumentException("选项重复：" + key);
        }

        var (required, allowed) = command switch
        {
            "capabilities" => (1, Array.Empty<string>()),
            "workspace" => (1, new[] { "--settings-path" }),
            "db query" => (2, new[] { "--engine", "--ext", "--magic", "--stats" }),
            "rules export" => (2, new[] { "--rules", "--project" }),
            "inspect" => (2, new[] { "--max-files", "--depth", "--hash" }),
            "scan" => (2, new[] { "--exclude-source-list", "--reader-plan" }),
            "extract" => (2, new[] { "--output", "--no-compose", "--no-semantic", "--entrance", "--exclude-source-list",
                "--reader-plan", "--rules", "--register", "--settings-path" }),
            "decode" => (2, new[] { "--output", "--format" }),
            "diagnose" => (2, new[] { "--sample-limit" }),
            "organize" => (2, new[] { "--parse-text", "--rules", "--register", "--settings-path" }),
            "ingest" => (2, new[] { "--output", "--manifest", "--title", "--engine", "--source-root", "--rules",
                "--save-rules", "--no-decode", "--register", "--settings-path" }),
            "patch" => (2, new[] { "--patch", "--rules", "--no-decode", "--register", "--settings-path" }),
            "rollback" => (2, new[] { "--snapshot", "--register", "--settings-path" }),
            _ => throw new ArgumentException("未知或缺少命令。运行 capabilities 查看支持的操作。")
        };
        if (words.Count != required) throw new ArgumentException("命令参数数量无效。");
        foreach (string option in values.Keys)
            if (!GlobalOptions.Contains(option) && !allowed.Contains(option, StringComparer.Ordinal))
                throw new ArgumentException("该命令不接受选项：" + option);
        if (command is "extract" or "decode" or "ingest" && !values.ContainsKey("--output"))
            throw new ArgumentException("缺少必需的 --output 选项。");
        if (command == "patch" && !values.ContainsKey("--patch"))
            throw new ArgumentException("缺少必需的 --patch 选项。");
        if (command != "workspace" && values.ContainsKey("--settings-path") && !values.ContainsKey("--register"))
            throw new ArgumentException("--settings-path 需要 --register。");
        string? input = command is "capabilities" or "workspace" or "db query" or "rules export" ? null : words[1];
        return new(command, input, values);
    }

    internal int? Number(string key)
    {
        if (Get(key) is not {} text) return null;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new ArgumentException("选项需要非负整数：" + key);
        return value;
    }
}
