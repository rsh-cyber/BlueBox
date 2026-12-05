using System.Globalization;

namespace BlueBox.Core;

internal sealed record UnitySayInstruction(string Label, string Key, string Token, string Source, int Offset)
{
    internal string Evidence => $"{Source} @0x{Offset:X} · label={Label} · key={Key} · speaker={Token}";
}

internal sealed record UnitySpeakerDeclaration(string Token, string? Value, bool Character, bool Indirect, string Source,
    int Offset, int? ValueOffset = null)
{
    internal string Evidence => $"{Source} @0x{Offset:X} · {Token}" +
        (ValueOffset is int valueOffset ? $" · 值 @0x{valueOffset:X}" : "");
}

internal sealed record UnitySpeakerData(List<UnitySayInstruction> Instructions, List<UnitySpeakerDeclaration> Declarations);

internal sealed record UnitySpeaker(string Name, string Status, string? Token, string? Evidence)
{
    internal static UnitySpeaker Inline(string name) => new(name, "named", null, "台词记录内嵌说话人字段");
    internal string Kind => Status switch { "named" => "dialogue", "narrator" => "narration", _ => "script-text" };
}

internal sealed class UnitySpeakerBindings
{
    private readonly ILookup<(string Label, string Key), UnitySayInstruction> commands;
    private readonly ILookup<string, UnitySayInstruction> commandsByKey;
    private readonly ILookup<(string Label, string Key), string> families;
    private readonly ILookup<string, (string Family, string Label, string Key)> localizationsByKey;
    private readonly HashSet<(string Label, string Key)> duplicateLocalizations = [];
    private readonly ILookup<string, UnitySpeakerDeclaration> characters;
    private readonly ILookup<string, UnitySpeakerDeclaration> variables;

    internal UnitySpeakerBindings(IEnumerable<UnitySpeakerData> data,
        IEnumerable<(string Family, string Label, string Key, string? Locale)> localizations)
    {
        var instructions = data.SelectMany(source => source.Instructions).ToArray();
        var definitions = data.SelectMany(source => source.Declarations).ToArray();
        var identities = new List<(string Family, string Label, string Key)>();
        foreach (var family in localizations.GroupBy(row => row.Family, StringComparer.OrdinalIgnoreCase))
        {
            var logicalRows = new HashSet<(string Label, string Key)>();
            var localizedRows = new HashSet<(string Label, string Key, string? Locale)>();
            foreach (var row in family)
            {
                var key = (row.Label, row.Key);
                if (!localizedRows.Add((row.Label, row.Key, row.Locale))) duplicateLocalizations.Add(key);
                if (logicalRows.Add(key)) identities.Add((family.Key, row.Label, row.Key));
            }
        }
        commands = instructions.ToLookup(row => (row.Label, row.Key));
        commandsByKey = instructions.ToLookup(row => row.Key, StringComparer.Ordinal);
        families = identities.ToLookup(row => (row.Label, row.Key), row => row.Family);
        localizationsByKey = identities.ToLookup(row => row.Key, StringComparer.Ordinal);
        characters = definitions.Where(row => row.Character).ToLookup(row => row.Token, StringComparer.Ordinal);
        variables = definitions.Where(row => !row.Character).ToLookup(row => row.Token, StringComparer.Ordinal);
    }

    internal UnitySpeaker Resolve(UnityDialogueRow row)
    {
        if (row.Speaker.Length != 0) return UnitySpeaker.Inline(row.Speaker);
        if (row.Key == null) return Missing("台词没有可联接的稳定键");
        if (duplicateLocalizations.Contains((row.Label, row.Key)))
            return new("", "conflict", null, "台词标签和键在同一语种的多条记录中重复");
        if (families[(row.Label, row.Key)].Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            return new("", "conflict", null, "台词标签和键在多个本地化表组中重复");
        string match = "标签及行键精确联接";
        IEnumerable<UnitySayInstruction> matches = row.Label.Length == 0 ? [] : commands[(row.Label, row.Key)];
        if (!matches.Any())
        {
            // An unscoped command can be joined only when the key identifies exactly one row on both sides.
            var possible = commandsByKey[row.Key].Take(2).ToArray();
            if (possible.Length == 0) return Missing("没有与行键匹配的已验证 say 指令");
            if (possible.Length > 1 || localizationsByKey[row.Key].Skip(1).Any())
                return Missing("标签未匹配，行键在指令或台词位置中重复");
            if (row.Label.Length != 0 && possible[0].Label.Length != 0) return Missing("同行键仅见于其他标签 · " + possible[0].Evidence);
            matches = possible;
            match = "标签缺省时的全局唯一行键联接";
        }

        var seen = matches.DistinctBy(command => command.Token, StringComparer.Ordinal).Take(4).ToArray();
        string proof = match + " · " + string.Join(" | ", seen.Select(command => command.Evidence));
        if (seen.Length != 1) return new("", "conflict", null, proof + " · 指令中的说话人互相冲突");
        string token = seen[0].Token;
        if (token.Length == 0) return new("", "narrator", "", proof + " · say 显式没有说话人");
        var roles = Declarations(characters[token]);
        if (roles.Length != 1) return CheckDeclarations(roles, token, proof, "角色定义");

        var role = roles[0];
        proof += " · 角色定义 " + role.Evidence;
        string? name = role.Value;
        if (name != null && role.Indirect)
        {
            var values = Declarations(variables[name]);
            if (values.Length != 1) return CheckDeclarations(values, token, proof, "显示名变量 " + name);
            name = values[0].Indirect ? null : values[0].Value;
            proof += " · 显示名变量 " + values[0].Evidence;
        }
        return name != null && UnityDialogueNames.KeyToken(name) && name.AsSpan().IndexOfAny("[]{}") < 0
            ? new(name, "named", token, proof)
            : new("", "unresolved", token, proof + " · 未证实静态显示名");
    }

    private static UnitySpeakerDeclaration[] Declarations(IEnumerable<UnitySpeakerDeclaration> found) =>
        found.DistinctBy(row => (row.Value, row.Indirect)).Take(4).ToArray();

    private static UnitySpeaker CheckDeclarations(UnitySpeakerDeclaration[] found, string token, string proof, string kind) =>
        found.Length == 0 ? new("", "unresolved", token, proof + " · 缺少" + kind) :
            new("", "conflict", token, proof + " · " + kind + "互相冲突 · " +
                string.Join(" | ", found.Select(row => row.Evidence)));

    private static UnitySpeaker Missing(string evidence) => new("", "missing", null, evidence);
}

internal static partial class LegacyArchives
{
    private sealed record SayPlan(int Collection, int Section, int Instructions, int RowLabel, int Operation, int Speaker, int Key);
    private enum DeclarationShape { Records, ParallelCharacters, IndexedVariables }
    private sealed record DeclarationPlan(DeclarationShape Shape, int Collection, int Token, int Value, int Other = -1,
        int Dynamic = -1, bool RoleTable = false);

    private static SayPlan? FindUnitySpeakerCommands(UnityTypeNode[] tree)
    {
        SayPlan? found = null;
        foreach (int collection in UnityDirectFields(tree, 0))
        {
            int array = UnityArrayNode(tree, collection);
            if (array < 0) continue;
            int item = array + 2;
            int rootLabel = UnityFindField(tree, 0, IsUnitySpeakerSection);
            if (rootLabel != -2 && AsCommands(collection, rootLabel, collection, item, sectioned: false) is { } flat)
            {
                if (found != null) return null;
                found = flat;
            }
            int section = UnityFindField(tree, item, IsUnitySpeakerSection);
            if (section < 0) continue;
            foreach (int child in UnityDirectFields(tree, item))
            {
                int commands = UnityArrayNode(tree, child);
                if (commands < 0 || AsCommands(collection, section, child, commands + 2, sectioned: true) is not { } nested) continue;
                if (found != null) return null;
                found = nested;
            }
        }
        return found;

        SayPlan? AsCommands(int collection, int section, int instructions, int record, bool sectioned)
        {
            int operation = UnityFindField(tree, record, f => UnityTextFieldIs(f, name => name is
                "command" or "commandtype" or "opcode" or "operation" or "op" or "instruction" or "type" or "kind"));
            int speaker = UnityFindField(tree, record, f => UnityTextFieldIs(f, IsUnitySpeakerToken));
            int key = UnityFindField(tree, record, f => (UnityInteger(f) || f.Type == "string") &&
                (UnityDialogueNames.IsKey(UnityDialogueNames.Field(f.Name)) || UnityDialogueNames.Field(f.Name) is "textid" or "textkey"));
            int label = UnityFindField(tree, record, IsUnitySpeakerSection);
            if (operation < 0 || key < 0 || label == -2 || speaker == -2) return null;
            // A typed dialogue payload may call its speaker field label. Its wrapper carries the scene label separately.
            if (speaker == -1 && sectioned && label >= 0 && UnityDialogueNames.Field(tree[label].Name) == "label" &&
                UnityDialogueNames.Field(tree[operation].Name) == "commandtype" && UnityDialogueNames.Field(tree[key].Name) == "textid" &&
                UnityFindField(tree, record, f => UnityTextFieldIs(f, name => name == "variant")) >= 0)
            {
                speaker = label;
                label = -1;
            }
            return speaker < 0 ? null : new(collection, section, instructions, label, operation, speaker, key);
        }
    }

    private static bool IsUnitySpeakerSection(UnityTypeNode field) => UnityTextFieldIs(field, UnityDialogueNames.IsLabel);

    private static bool IsUnitySpeakerToken(string name) => name is "speaker" or "character" or "actor" or "who" or "tag" or
        "speakertoken" or "charactertoken" or "speakerid" or "characterid" or "actorid" or "speakervariable";

    private static DeclarationPlan? FindUnitySpeakerDeclarations(UnityTypeNode[] tree)
    {
        int characterKeys = Vector("characterkeys", "speakerkeys", "actorkeys");
        int characterValues = Vector("charactervalues", "speakervalues", "actorvalues");
        if (characterKeys >= 0 && characterValues >= 0 && tree[UnityArrayNode(tree, characterKeys) + 2].Type == "string")
        {
            int row = UnityArrayNode(tree, characterValues) + 2;
            int displayName = UnityFindField(tree, row, f => UnityTextFieldIs(f, IsDisplayName));
            int dynamic = UnityFindField(tree, row, IsDynamic);
            if (displayName >= 0 && dynamic >= -1)
                return new(DeclarationShape.ParallelCharacters, characterValues, -1, displayName, characterKeys, dynamic);
        }

        int declared = Vector("declarations", "variabledeclarations");
        int strings = Vector("stringlist", "stringvalues");
        int floats = Vector("floatlist", "floatvalues");
        int expressions = Vector("expressionlist", "expressionvalues");
        // For this typed variant store, enum value zero selects the string list. Require the separate
        // float and expression lists as well so a generic key/index table cannot supply display names.
        if (declared >= 0 && strings >= 0 && tree[UnityArrayNode(tree, strings) + 2].Type == "string" &&
            floats >= 0 && tree[UnityArrayNode(tree, floats) + 2] is { Type: "float", Size: 4 } && expressions >= 0 &&
            UnityDirectFields(tree, UnityArrayNode(tree, expressions) + 2).Any())
        {
            int row = UnityArrayNode(tree, declared) + 2;
            int name = UnityFindField(tree, row, f => UnityTextFieldIs(f, name => name is "name" or "variable" or "key"));
            int type = UnityFindField(tree, row, f => UnityInteger(f) && UnityDialogueNames.Field(f.Name) is "type" or "valuetype");
            int index = UnityFindField(tree, row, f => UnityInteger(f) && UnityDialogueNames.Field(f.Name) is "index" or "valueindex");
            if (name >= 0 && type >= 0 && index >= 0)
                return new(DeclarationShape.IndexedVariables, declared, name, index, strings, type);
        }

        DeclarationPlan? result = null;
        foreach (int container in UnityDirectFields(tree, 0))
        {
            int array = UnityArrayNode(tree, container);
            if (array < 0) continue;
            int row = array + 2;
            string member = UnityDialogueNames.Field(tree[container].Name);
            string type = UnityDialogueNames.Field(tree[row].Type);
            bool roleTable = member is "roles" or "actors" or "characters" or "speakers" or "cast" ||
                type is "roledefinition" or "actordefinition" or "characterdefinition" or "speakerdefinition";
            bool valueTable = roleTable || member is "variables" or "definitions" or "declarations" or "variabledefinitions" ||
                type is "variabledefinition" or "variabledeclaration";
            int token = UnityFindField(tree, row, f => UnityTextFieldIs(f, name => IsUnitySpeakerToken(name) ||
                name is "variable" or "variablename" or "token" or "key" or "id"));
            int value = UnityFindField(tree, row, f => UnityTextFieldIs(f, name => name is "definition" or
                "expression" or "displayname" or "charactername" or "speakername" or "actorname" or "stringvalue" ||
                valueTable && name == "value"));
            int dynamic = UnityFindField(tree, row, IsDynamic);
            if (token < 0 || value < 0 || dynamic == -2) continue;
            if (result != null) return null;
            result = new(DeclarationShape.Records, container, token, value, Dynamic: dynamic, RoleTable: roleTable);
        }
        return result;

        int Vector(params string[] names) => UnityFindField(tree, 0, f => names.Contains(UnityDialogueNames.Field(f.Name), StringComparer.Ordinal)) is var at &&
            at >= 0 && UnityArrayNode(tree, at) >= 0 ? at : -1;

        static bool IsDynamic(UnityTypeNode field) => field is { Type: "bool" or "UInt8", Size: 1 } &&
            UnityDialogueNames.Field(field.Name) is "dynamic" or "isdynamic";

        static bool IsDisplayName(string name) => name is "name" or "displayname" or "charactername" or "speakername" or "actorname";
    }

    internal static UnitySpeakerData ReadUnitySpeakerData(byte[] data, UnityTextLayout layout, string source, CancellationToken token)
    {
        Check(data.Length <= UnityDialogueNames.MaxBytes);
        var tree = OpenUnityTextLayout(layout);
        var result = new UnitySpeakerData([], []);
        if (FindUnitySpeakerCommands(tree) is { } commands) ReadCommands(commands);
        if (FindUnitySpeakerDeclarations(tree) is { } declarations) ReadDeclarations(declarations);
        return result;

        UnityFields Open() => new(data, layout.BigEndian, layout.Format);

        void ReadCommands(SayPlan plan)
        {
            var fields = Open();
            bool nested = plan.Collection != plan.Instructions;
            string rootLabel = "";
            foreach (int index in UnityDirectFields(tree, 0))
            {
                token.ThrowIfCancellationRequested();
                if (index == plan.Collection) ReadArray(fields, tree, index, nested ? ReadSection : ReadInstruction, token);
                else if (!nested && index == plan.Section) rootLabel = fields.AlignedString();
                else SkipUnityTreeNode(fields, tree, index, token);
            }
            if (!nested) ApplySection(rootLabel, 0);
            Finish(fields, tree);

            void ReadSection(int item)
            {
                int start = result.Instructions.Count;
                string label = "";
                foreach (int index in UnityDirectFields(tree, item))
                {
                    if (index == plan.Section) label = fields.AlignedString();
                    else if (index == plan.Instructions) ReadArray(fields, tree, index, ReadInstruction, token);
                    else SkipUnityTreeNode(fields, tree, index, token);
                }
                ApplySection(label, start);
            }

            void ReadInstruction(int item)
            {
                int offset = fields.Position;
                string label = "", operation = "", speaker = "", key = "";
                foreach (int index in UnityDirectFields(tree, item))
                {
                    if (index == plan.RowLabel) label = fields.AlignedString();
                    else if (index == plan.Operation) operation = fields.AlignedString();
                    else if (index == plan.Speaker) speaker = fields.AlignedString();
                    else if (index == plan.Key) key = ReadUnityDialogueKey(fields, tree[index], requireKey: false);
                    else SkipUnityTreeNode(fields, tree, index, token);
                }
                if (!operation.Equals("say", StringComparison.OrdinalIgnoreCase)) return;
                if (!UnityDialogueNames.KeyToken(key) || speaker.Length != 0 && !UnityDialogueNames.KeyToken(speaker) ||
                    label.Length != 0 && !UnityDialogueNames.KeyToken(label)) return;
                Check(result.Instructions.Count < UnityDialogueNames.MaxRows);
                result.Instructions.Add(new(label, key, speaker, source, offset));
            }

            void ApplySection(string label, int start)
            {
                if (label.Length == 0) return;
                Check(UnityDialogueNames.KeyToken(label));
                for (int i = start; i < result.Instructions.Count; i++)
                    if (result.Instructions[i].Label.Length == 0)
                        result.Instructions[i] = result.Instructions[i] with { Label = label };
            }
        }

        void ReadDeclarations(DeclarationPlan plan)
        {
            var fields = Open();
            var rows = new List<(int Offset, string Token, string Value, bool Dynamic, int Type, int Index)>();
            var values = new List<(int Offset, string Value)>();
            foreach (int field in UnityDirectFields(tree, 0))
            {
                token.ThrowIfCancellationRequested();
                if (field == plan.Collection) ReadArray(fields, tree, field, ReadDeclaration, token);
                else if (field == plan.Other) ReadArray(fields, tree, field, _ => values.Add((fields.Position, fields.AlignedString())), token);
                else SkipUnityTreeNode(fields, tree, field, token);
            }
            Finish(fields, tree);
            if (plan.Shape == DeclarationShape.ParallelCharacters) Check(rows.Count == values.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                string name = plan.Shape == DeclarationShape.ParallelCharacters ? values[i].Value : row.Token;
                if (!UnityDialogueNames.KeyToken(name)) continue;
                switch (plan.Shape)
                {
                    case DeclarationShape.ParallelCharacters:
                        result.Declarations.Add(new(name, row.Value, true, row.Dynamic, source, values[i].Offset, row.Offset));
                        break;
                    case DeclarationShape.IndexedVariables:
                        if (row.Type != 0) result.Declarations.Add(new(name, null, false, false, source, row.Offset));
                        else
                        {
                            if ((uint)row.Index >= (uint)values.Count)
                                throw new InvalidDataException($"说话人变量 {name} 的字符串索引 {row.Index} 越界。");
                            var actual = values[row.Index];
                            result.Declarations.Add(new(name, actual.Value, false, false, source, row.Offset, actual.Offset));
                        }
                        break;
                    case DeclarationShape.Records:
                        string valueField = UnityDialogueNames.Field(tree[plan.Value].Name);
                        if (valueField is "definition" or "expression" or "value")
                        {
                            var read = RenpyScenario.ReadStaticValue(row.Value, token);
                            if (read is { Kind: RenpyScenario.StaticValueKind.Character or RenpyScenario.StaticValueKind.DynamicCharacter })
                                result.Declarations.Add(new(name, read.Value, true, read.Kind == RenpyScenario.StaticValueKind.DynamicCharacter, source, row.Offset));
                            else
                            {
                                string? literal = read is { Kind: RenpyScenario.StaticValueKind.Literal } ? read.Value :
                                    valueField == "value" && row.Value.AsSpan().IndexOfAny("()[]{}=") < 0 ? row.Value : null;
                                result.Declarations.Add(new(name, literal, valueField == "value" && plan.RoleTable, row.Dynamic, source, row.Offset));
                            }
                        }
                        else result.Declarations.Add(new(name, row.Value, valueField != "stringvalue" || plan.RoleTable, row.Dynamic, source, row.Offset));
                        break;
                }
            }

            void ReadDeclaration(int item)
            {
                int offset = fields.Position;
                string name = "", value = "";
                bool dynamic = false;
                int type = -1, index = -1;
                foreach (int child in UnityDirectFields(tree, item))
                {
                    if (child == plan.Token) name = fields.AlignedString();
                    else if (child == plan.Value && plan.Shape == DeclarationShape.IndexedVariables) index = ReadDeclarationIndex(child);
                    else if (child == plan.Value) value = fields.AlignedString();
                    else if (child == plan.Dynamic && plan.Shape == DeclarationShape.IndexedVariables) type = ReadDeclarationIndex(child);
                    else if (child == plan.Dynamic)
                    {
                        dynamic = fields.Flag();
                        AlignUnityNode(fields, tree[child]);
                    }
                    else SkipUnityTreeNode(fields, tree, child, token);
                }
                rows.Add((offset, name, value, dynamic, type, index));
            }

            int ReadDeclarationIndex(int index) => int.TryParse(ReadUnityDialogueKey(fields, tree[index]),
                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : -1;
        }
    }

    private static void ReadArray(UnityFields fields, UnityTypeNode[] tree, int collection, Action<int> read, CancellationToken token)
    {
        int array = UnityArrayNode(tree, collection);
        int count = UnityCount(fields.Int(), UnityDialogueNames.MaxRows);
        Check(count <= fields.Remaining);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            read(array + 2);
            AlignUnityNode(fields, tree[array + 2]);
        }
        AlignUnityNode(fields, tree[array]);
        AlignUnityNode(fields, tree[collection]);
    }

    private static void Finish(UnityFields fields, UnityTypeNode[] tree)
    {
        AlignUnityNode(fields, tree[0]);
        Check(fields.Remaining == 0);
    }
}
