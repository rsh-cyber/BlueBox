using System.Security.Cryptography;
using System.Text;
using AstNode = BlueBox.Core.RenpyCompiledScripts.AstNode;

namespace BlueBox.Core;

internal static partial class RenpyScenario
{
    private sealed partial class Reader
    {
        private readonly Dictionary<AstNode, string> legacyIds = [];

        private void GatherLegacyIds(Script script)
        {
            // Ren'Py 6.99.12.4, script version 5003000. Prefer the stored post-transform IDs
            // whenever available. Collision suffixes depend on the engine's full load order.
            if (script.Compiled is not { Version: 5_003_000, Slot: 1 } compiled || script.Language is not (null or "None")) return;
            string? label = null;
            bool labelValid = true;
            Walk(compiled.Nodes);

            void Walk(IReadOnlyList<AstNode> nodes)
            {
                var group = new List<string>();
                bool groupValid = true;
                foreach (var node in nodes)
                {
                    context.Token.ThrowIfCancellationRequested();
                    if (node.Kind == "Label" && node.Flag("hide") != true)
                    {
                        label = node.String("name");
                        labelValid = label != null && IsStoreVariable(label);
                    }
                    if (node.Kind != "Translate")
                    {
                        WalkIfPresent(node.Nodes);
                        foreach (var branch in node.Branches)
                            if (branch.Nodes is { } children) WalkIfPresent(children);
                    }
                    if (node.Kind == "Say")
                    {
                        if (CanonicalLegacySay(node) is { } canonical)
                        {
                            group.Add(canonical);
                            if (groupValid && labelValid && (node.IsNull("identifier") || node.IsAbsent("identifier")))
                                legacyIds[node] = LegacyIdentifier(label, group);
                        }
                        group.Clear();
                        groupValid = true;
                    }
                    else if (node.Kind == "UserStatement" && node.Flag("translatable") != false)
                    {
                        if (node.Flag("translatable") == true && node.String("line") is { } syntax) group.Add(syntax);
                        else groupValid = false;
                    }
                    else Flush();
                }
                Flush();

                void Flush()
                {
                    if (groupValid && labelValid && group.Count > 0) ReserveOriginal(LegacyIdentifier(label, group));
                    group.Clear();
                    groupValid = true;
                }
            }

            void WalkIfPresent(IReadOnlyList<AstNode> children)
            {
                if (children.Count > 0) Walk(children);
            }
        }

        private static string LegacyIdentifier(string? label, List<string> group)
        {
            string canonical = string.Join("\r\n", group) + "\r\n";
            string digest = Convert.ToHexString(MD5.HashData(StrictUtf8.GetBytes(canonical)).AsSpan(0, 4)).ToLowerInvariant();
            return label == null ? digest : label.Replace('.', '_') + "_" + digest;
        }

        private static string? CanonicalLegacySay(AstNode node)
        {
            if (node.String("what") is not { } text) return null;
            var fields = new List<string>();
            if (node.Expression("who") is { Length: > 0 } speaker) fields.Add(speaker);
            else if (!node.IsNull("who")) return null;
            if (node.StringTuple("attributes") is { } attributes) fields.AddRange(attributes);
            else if (!node.IsNull("attributes") && !node.IsAbsent("attributes")) return null;
            var literal = new StringBuilder(text.Length + 2).Append('"');
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n') literal.Append("\\n");
                else
                {
                    if (c is '\\' or '"' || c == ' ' && i > 0 && text[i - 1] == ' ') literal.Append('\\');
                    literal.Append(c);
                }
            }
            fields.Add(literal.Append('"').ToString());
            if (node.Flag("interact") == false) fields.Add("nointeract");
            else if (node.Flag("interact") == null && !node.IsAbsent("interact")) return null;
            if (node.Expression("with_") is { Length: > 0 } transition)
            {
                fields.Add("with");
                fields.Add(transition);
            }
            else if (!node.IsNull("with_") && !node.IsAbsent("with_")) return null;
            return string.Join(' ', fields);
        }
    }
}
