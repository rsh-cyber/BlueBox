using System.Globalization;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record UnityScriptObject(string Member, long PathId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UnityScriptPointer? Script { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ScriptTypeHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ClassName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Namespace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AssemblyName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ExecutionOrder { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PropertiesHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UnityTextLayout? Layout { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool LayoutIndexed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ManagedFormat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ManagedBigEndian { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int ManagedEditorPrefixBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Locales { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DefaultLocale { get; init; }
}

public sealed record UnityScriptPointer(int FileId, long PathId, string? Member);
public sealed record UnityTextLayout(int Format, bool BigEndian, UnityTextField[] Fields);
public sealed record UnityTextField(int Level, string Type, string Name, int Size, int Flags);

internal sealed record UnityDialogueRow(string Label, string? Key, string Speaker, string Text, int Line, int Offset, string? Locale = null);
internal sealed record UnityDialogueContent(string Format, List<UnityDialogueRow> Rows, string? Locale = null, string? SourceLocale = null);

internal static partial class LegacyArchives
{
    private const int UnityTextTreeLimit = UnityManagedTypeTrees.MaxNodes;

    // Indices are in the flattened TypeTree. The array's data node owns the fields of each row.
    private sealed record UnityDialoguePlan(int Array, int Label, int Text, int Key = -1, int Keys = -1, int Speaker = -1);

    private static UnityScriptObject ReadUnityScriptObject(UnityAssetIndex index, UnityObject obj, string? virtualPath)
    {
        var result = new UnityScriptObject(index.Name, obj.Id) { ScriptTypeHash = obj.ScriptHash, LayoutIndexed = true };
        if (obj.Tree is not { Length: > 0 } tree)
            return index.HasTypeTree ? result : ReadUnityFixedScriptObject(index, obj, result);
        var token = index.Reader.Cancellation;
        try
        {
            var fields = index.Fields(obj);
            // Read only leading metadata. Arbitrary properties can contain large arrays or unsupported data.
            int name = UnityFindField(tree, 0, field => field.Name == "m_Name" && field.Type == "string");
            int pointer = UnityFindField(tree, 0, field => field.Name == "m_Script" && field.Type == "PPtr<MonoScript>");
            int scriptClass = UnityFindField(tree, 0, field => field.Name == "m_ClassName" && field.Type == "string");
            int scriptNamespace = UnityFindField(tree, 0, field => field.Name == "m_Namespace" && field.Type == "string");
            int assembly = UnityFindField(tree, 0, field => field.Name == "m_AssemblyName" && field.Type == "string");
            int end = new[] { name, pointer, scriptClass, scriptNamespace, assembly }.Max();
            foreach (int child in UnityDirectFields(tree, 0).TakeWhile(child => child <= end))
            {
                token.ThrowIfCancellationRequested();
                if (child == name) result = result with { Name = fields.AlignedString() };
                else if (obj.Type == 114 && child == pointer)
                {
                    Check(tree[child].Size == (fields.Version >= 14 ? 12 : 8));
                    int fileId = fields.Int();
                    long pathId = fields.Version >= 14 ? fields.Long() : fields.Int();
                    if ((tree[child].Flags & UnityAlign) != 0) fields.Align();
                    if (pathId != 0 && fileId >= 0)
                    {
                        string? member = fileId == 0 ? index.Name : fileId <= index.Externals.Length ? index.Externals[fileId - 1] : null;
                        result = result with { Script = new(fileId, pathId, member) };
                    }
                }
                else if (obj.Type == 115 && child == scriptClass) result = result with { ClassName = fields.AlignedString() };
                else if (obj.Type == 115 && child == scriptNamespace) result = result with { Namespace = fields.AlignedString() };
                else if (obj.Type == 115 && child == assembly) result = result with { AssemblyName = fields.AlignedString() };
                else SkipUnityTreeNode(fields, tree, child, token);
            }
        }
        catch (Exception error) when (IsInvalidUnityObject(error)) { }

        if (obj.Type != 114 || obj.Size > UnityDialogueNames.MaxBytes ||
            UnityDialogueNames.Technical(virtualPath) || UnityDialogueNames.Technical(result.Name)) return result;
        if (FindUnityDialogue(tree) != null || FindUnitySpeakerCommands(tree) != null || FindUnitySpeakerDeclarations(tree) != null)
        {
            var layout = new UnityTextLayout(index.Format, index.BigEndian,
                tree.Select(field => new UnityTextField(field.Level, field.Type, field.Name, field.Size, field.Flags)).ToArray());
            return result with { Layout = layout };
        }
        try
        {
            var (locales, defaultLocale) = ReadUnitySupportedLanguages(index.Fields(obj), tree, token);
            if (locales is { Length: > 0 }) return result with { Locales = locales, DefaultLocale = defaultLocale };
        }
        catch (Exception error) when (IsInvalidUnityObject(error)) { }
        return result;
    }

    private static int UnityFindField(UnityTypeNode[] tree, int parent, Func<UnityTypeNode, bool> accepts)
    {
        int found = -1;
        foreach (int i in UnityDirectFields(tree, parent))
        {
            if (!accepts(tree[i])) continue;
            if (found >= 0) return -2;
            found = i;
        }
        return found;
    }

    private static bool UnityTextFieldIs(UnityTypeNode field, Func<string, bool> role) =>
        field.Type == "string" && role(UnityDialogueNames.Field(field.Name));

    private static UnityDialoguePlan? FindUnityDialogue(UnityTypeNode[] tree)
    {
        UnityDialoguePlan? found = null;
        foreach (int member in UnityDirectFields(tree, 0))
        {
            int array = UnityArrayNode(tree, member);
            if (array < 0 || UnityDialogueNames.Technical(tree[member].Name)) continue;
            int row = array + 2;
            int label = UnityFindField(tree, row, f => UnityTextFieldIs(f, UnityDialogueNames.IsLabel));
            int keyVector = -1, textVector = -1;
            foreach (int field in UnityDirectFields(tree, row))
            {
                int vector = UnityArrayNode(tree, field);
                if (vector < 0) continue;
                string name = UnityDialogueNames.Field(tree[field].Name);
                if (name is "keys" or "ids" or "lineids" &&
                    (UnityInteger(tree[vector + 2]) || tree[vector + 2].Type == "string"))
                    keyVector = keyVector == -1 ? field : -2;
                if (name is "values" or "texts" or "lines" or "contents" && tree[vector + 2].Type == "string")
                    textVector = textVector == -1 ? field : -2;
            }
            UnityDialoguePlan? candidate = null;
            if (label >= 0 && keyVector >= 0 && textVector >= 0)
                candidate = new(array, label, textVector, Keys: keyVector);
            else
            {
                int text = UnityFindField(tree, row, f => UnityTextFieldIs(f, UnityDialogueNames.IsText));
                int speaker = UnityFindField(tree, row, f => UnityTextFieldIs(f, UnityDialogueNames.IsSpeaker));
                int key = UnityFindField(tree, row, f => (f.Type == "string" || UnityInteger(f)) &&
                    UnityDialogueNames.IsKey(UnityDialogueNames.Field(f.Name)));
                bool declared = UnityDialogueNames.IsDialogue(tree[member].Name) || UnityDialogueNames.IsDialogue(tree[row].Type);
                bool speakerRole = speaker >= 0 && (UnityDialogueNames.Field(tree[speaker].Name) != "name" || declared || label >= 0);
                if (text >= 0 && label >= -1 && key >= -1 && speaker >= -1 && (speakerRole || declared && (key >= 0 || label >= 0)))
                    candidate = new(array, label, text, Key: key, Speaker: speaker);
            }
            if (candidate == null) continue;
            if (found != null) return null;  // Competing dialogue arrays do not define one source order.
            found = candidate;
        }
        return found;
    }

    private static (string[]? Locales, string? DefaultLocale) ReadUnitySupportedLanguages(UnityFields fields,
        UnityTypeNode[] tree, CancellationToken token)
    {
        int language = UnityFindField(tree, 0, f => UnityDialogueNames.Field(f.Name) is "languages" or "locales" or "supportedlanguages" or "supportedlocales");
        if (language < 0) return (null, null);
        int array = UnityArrayNode(tree, language);
        if (array < 0) return (null, null);
        int row = array + 2;
        int code = tree[row].Type == "string" ? row : UnityFindField(tree, row, f => UnityTextFieldIs(f, UnityDialogueNames.IsLanguageCode));
        if (code < 0) return (null, null);
        int defaultField = UnityFindField(tree, 0, f => UnityTextFieldIs(f, UnityDialogueNames.IsSourceLocale));
        var locales = new HashSet<string>(StringComparer.Ordinal);
        string? defaultLocale = null;
        foreach (int child in UnityDirectFields(tree, 0))
        {
            if (child == defaultField) defaultLocale = UnityDialogueNames.LocaleToken(fields.AlignedString(64));
            else if (child != language) SkipUnityTreeNode(fields, tree, child, token);
            else
            {
                int count = UnityCount(fields.Int(), 128);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (row == code) ReadCode();
                    else
                    {
                        foreach (int field in UnityDirectFields(tree, row))
                            if (field == code) ReadCode();
                            else SkipUnityTreeNode(fields, tree, field, token);
                        AlignUnityNode(fields, tree[row]);
                    }
                }
                AlignUnityNode(fields, tree[array]);
                AlignUnityNode(fields, tree[language]);
            }
        }
        Check(fields.Remaining == 0);
        return (locales.ToArray(), defaultLocale != null && locales.Contains(defaultLocale) ? defaultLocale : null);

        void ReadCode()
        {
            string? token = UnityDialogueNames.LocaleToken(fields.AlignedString(64));
            Check(token != null);
            locales.Add(token!);
        }
    }

    private static UnityTypeNode[] OpenUnityTextLayout(UnityTextLayout layout)
    {
        Check(layout.Format is >= 9 and <= 22 && layout.Fields is { Length: > 0 and <= UnityManagedTypeTrees.MaxNodes });
        UnityTypeNode[] tree = new UnityTypeNode[layout.Fields.Length];
        for (int i = 0; i < tree.Length; i++)
        {
            var field = layout.Fields[i];
            Check(field is { Level: >= 0 and < 49, Type.Length: <= 1024, Name.Length: <= 1024 });
            tree[i] = new(field.Level, field.Type, field.Name, field.Size, field.Flags);
        }
        LinkUnityTree(tree);
        return tree;
    }

    internal static (bool Dialogue, bool SpeakerData) UnityTextRoles(UnityTextLayout layout)
    {
        var tree = OpenUnityTextLayout(layout);
        return (FindUnityDialogue(tree) != null, FindUnitySpeakerCommands(tree) != null || FindUnitySpeakerDeclarations(tree) != null);
    }

    internal static UnityDialogueContent ReadUnityMonoBehaviour(byte[] data, UnityTextLayout layout, CancellationToken token)
    {
        Check(data.Length <= UnityDialogueNames.MaxBytes);
        var tree = OpenUnityTextLayout(layout);
        var plan = FindUnityDialogue(tree) ?? throw new InvalidDataException("Unity TypeTree 不再匹配结构化台词表。");
        int collection = tree[plan.Array].Level == 1 ? plan.Array : plan.Array - 1;
        int row = plan.Array + 2;
        var result = new List<UnityDialogueRow>();
        var seen = new HashSet<(string Label, string Key)>();
        var fields = new UnityFields(data, layout.BigEndian, layout.Format);
        string? locale = null, sourceLocale = null;
        foreach (int field in UnityDirectFields(tree, 0))
        {
            token.ThrowIfCancellationRequested();
            string name = UnityDialogueNames.Field(tree[field].Name);
            if (field == collection)
            {
                int count = UnityCount(fields.Int(), UnityDialogueNames.MaxRows);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (plan.Keys >= 0) ReadSection();
                    else ReadRecord();
                    AlignUnityNode(fields, tree[row]);
                }
                AlignUnityNode(fields, tree[plan.Array]);
                AlignUnityNode(fields, tree[collection]);
            }
            else if (tree[field].Type == "string" && name is "language" or "locale" or "languagecode" or "localecode")
                locale = ReadLocale();
            else if (tree[field].Type == "string" && UnityDialogueNames.IsSourceLocale(name))
                sourceLocale = ReadLocale();
            else SkipUnityTreeNode(fields, tree, field, token);
        }
        AlignUnityNode(fields, tree[0]);
        Check(fields.Remaining == 0);
        return new("Unity MonoBehaviour (114)", result, locale, sourceLocale);

        void ReadSection()
        {
            string label = "";
            string[]? keys = null;
            (string Text, int Offset)[]? texts = null;
            foreach (int field in UnityDirectFields(tree, row))
            {
                if (field == plan.Label) label = fields.AlignedString(1024);
                else if (field == plan.Keys) keys = ReadVector(field, () => ReadUnityDialogueKey(fields, tree[UnityArrayNode(tree, field) + 2]));
                else if (field == plan.Text) texts = ReadVector(field, ReadText);
                else SkipUnityTreeNode(fields, tree, field, token);
            }
            Check(UnityDialogueNames.KeyToken(label) && keys != null && texts != null && keys.Length == texts.Length);
            for (int i = 0; i < keys!.Length; i++) AddRow(label, keys[i], "", texts![i]);
        }

        void ReadRecord()
        {
            string label = "", speaker = "";
            string? key = null;
            (string Text, int Offset) text = ("", -1);
            foreach (int field in UnityDirectFields(tree, row))
            {
                if (field == plan.Label)
                {
                    label = fields.AlignedString(1024);
                    Check(UnityDialogueNames.KeyToken(label));
                }
                else if (field == plan.Key) key = ReadUnityDialogueKey(fields, tree[field]);
                else if (field == plan.Text) text = ReadText();
                else if (field == plan.Speaker) speaker = fields.AlignedString(1024);
                else SkipUnityTreeNode(fields, tree, field, token);
            }
            AddRow(label, key, speaker, text);
        }

        void AddRow(string label, string? key, string speaker, (string Text, int Offset) value)
        {
            Check(result.Count < UnityDialogueNames.MaxRows && (key == null || seen.Add((label, key))));
            Check(UnityDialogueNames.DialogueText(value.Text) && !speaker.Any(char.IsControl));
            result.Add(new(label, key, speaker, value.Text, result.Count + 1, value.Offset));
        }

        T[] ReadVector<T>(int container, Func<T> value)
        {
            int node = UnityArrayNode(tree, container);
            int count = UnityCount(fields.Int(), UnityDialogueNames.MaxRows - result.Count);
            Check(count <= fields.Remaining / (tree[node + 2].Size > 0 ? tree[node + 2].Size : 4));
            var values = new T[count];
            for (int i = 0; i < values.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                values[i] = value();
            }
            AlignUnityNode(fields, tree[node]);
            AlignUnityNode(fields, tree[container]);
            return values;
        }

        (string Text, int Offset) ReadText()
        {
            int offset = fields.Position;
            return (fields.AlignedString(UnityDialogueNames.MaxText), offset);
        }

        string? ReadLocale()
        {
            string text = fields.AlignedString(64);
            string? value = UnityDialogueNames.LocaleToken(text);
            Check(text.Length == 0 || value != null);
            return value;
        }
    }

    private static void AlignUnityNode(UnityFields fields, UnityTypeNode node)
    {
        if ((node.Flags & UnityAlign) != 0) fields.Align();
    }

    private static bool UnityInteger(UnityTypeNode field) =>
        (field.Type, field.Size) is ("SInt8" or "UInt8", 1) or ("SInt16" or "UInt16" or "short", 2) or
            ("SInt32" or "UInt32" or "int" or "unsigned int", 4) or ("SInt64" or "UInt64" or "long long" or "unsigned long long", 8);

    private static string ReadUnityDialogueKey(UnityFields fields, UnityTypeNode node, bool requireKey = true)
    {
        bool unsigned = node.Type.StartsWith("U", StringComparison.Ordinal) || node.Type.StartsWith("unsigned", StringComparison.Ordinal);
        string key = node.Type == "string" ? fields.AlignedString(1024) : node.Size switch
        {
            1 => (unsigned ? fields.Bytes(1)[0] : (int)(sbyte)fields.Bytes(1)[0]).ToString(CultureInfo.InvariantCulture),
            2 => (unsigned ? (ushort)fields.Short() : (int)fields.Short()).ToString(CultureInfo.InvariantCulture),
            4 => unsigned ? fields.UInt().ToString(CultureInfo.InvariantCulture) : fields.Int().ToString(CultureInfo.InvariantCulture),
            8 => unsigned ? unchecked((ulong)fields.Long()).ToString(CultureInfo.InvariantCulture) : fields.Long().ToString(CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException("Unity 台词键字段的整数宽度不受支持。")
        };
        AlignUnityNode(fields, node);
        if (requireKey) Check(UnityDialogueNames.KeyToken(key));
        return key;
    }
}
