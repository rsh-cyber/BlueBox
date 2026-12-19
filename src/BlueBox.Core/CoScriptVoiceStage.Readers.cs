namespace BlueBox.Core;

internal static partial class PsbScenario
{
    // Keep source offsets in the decompressed PSB object table. Never run commands or plug-ins.
    internal static (List<DialogueLine> Lines, int Skipped, bool Catalog, int Scenes) ReadStage(
        AssetRecord asset, byte[] source, CancellationToken token)
    {
        var result = new Reader(ScenarioBytes(source, token), token)
            .Read(asset, null, 8 * 1024 * 1024, null, promoteTranslations: true, stageAudit: true);
        return (result.Lines, result.Skipped, result.IsCatalog, result.Scenes);
    }

    private sealed partial class Reader
    {
        private void AppendChoices(AssetRecord asset, int scene, int sceneIndex, List<DialogueLine> rows, ref int budget)
        {
            int at = Field(scene, "selects");
            if (at < 0 || data[at] != 0x20) return;
            var options = Members(at);
            for (int index = 0; index < options.Length; index++)
            {
                int node = options[index];
                if (data[node] != 0x21) continue;
                int label = Field(node, "text");
                if (label < 0) continue;
                string? text = StringAt(label);
                List<ScriptTextVariant>? translations = null;
                if (text == null && data[label] == 0x20)
                {
                    var slots = Members(label);
                    if (slots.Length is 0 or > 32) continue;
                    text = StringAt(slots[0]);
                    for (int slot = 1; slot < slots.Length; slot++)
                        if (StringAt(slots[slot]) is { Length: > 0 } variant)
                        {
                            (translations ??= []).Add(new(slot, "", variant));
                            if ((budget -= variant.Length) < 0) throw Bad("选项超过解析预算。");
                        }
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (rows.Count >= 100000 || (budget -= text.Length) < 0) throw Bad("选项超过解析预算。");
                string scope = $"scenes[{sceneIndex}].selects[{index}]";
                rows.Add(new()
                {
                    Id = asset.Id + "#" + scope, SourceScript = asset.Id, SourceLine = index + 1,
                    SourceScope = scope, ScriptOffset = node, TextId = rows.Count, Kind = "choice",
                    Original = text, ScriptVariants = translations, VoiceStatus = "no-direct-reference"
                });
            }
        }
    }
}

internal static partial class KagScript
{
    // A static pass over verified bytes. Keep the line number of the statement and do not probe the filesystem.
    internal static IEnumerable<(AssetRecord Asset, List<DialogueLine> Lines)> ReadStage(
        IEnumerable<(AssetRecord Asset, string Text, string Encoding)> sources, string root, CancellationToken token)
    {
        var scripts = sources.Select(s => new Script(s.Asset, s.Text, s.Encoding)).ToList();
        var audio = new VoiceIndex([], root, token);
        var catalog = new MacroFlowCatalog(scripts, token);
        foreach (var package in scripts.GroupBy(s => s.Asset.Package, StringComparer.OrdinalIgnoreCase))
        {
            var macros = VoiceMacros(package);
            foreach (var script in package)
            {
                token.ThrowIfCancellationRequested();
                var rows = Parse(script, macros, catalog.For(script), audio, root, token, new(), stageAudit: true);
                KagTextContent.Classify(script.Asset.Name, script.Body, rows);
                foreach (var line in rows)
                    line.SourceScope = $"lines[{line.SourceLine - 1}].entries[{line.TextId}]";
                yield return (script.Asset, rows);
            }
        }
    }
}
