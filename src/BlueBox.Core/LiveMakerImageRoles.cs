namespace BlueBox.Core;

internal static class LiveMakerImageRoles
{
    private const byte BoxNew = 0x08, ImgNew = 0x09, MesNew = 0x0A, SetProp = 0x12, ObjDel = 0x13,
        TextIns = 0x14, Menu = 0x19, Button = 0x1E, TileNew = 0x32, SliderNew = 0x33,
        ScrollbarNew = 0x34, GaugeNew = 0x35, CgCaption = 0x36, PreviewMenu = 0x38;
    private const int Name = 1, Parent = 2, Source = 3;
    private const string Interface = "界面", Scene = "场景图像";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private sealed class DisplayObject(string? name, int indent, byte opcode, DisplayObject? parent, string? interfaceEvidence)
    {
        internal readonly string? Name = name;
        internal readonly int Indent = indent;
        internal readonly byte Opcode = opcode;
        internal readonly DisplayObject? Parent = parent;
        internal string? InterfaceEvidence = interfaceEvidence;
    }

    private sealed record DisplayUse(DisplayObject Object, LiveMakerOperand Source, string Operation);

    internal static IEnumerable<LiveMakerReference> Read(LiveMakerScript script, IReadOnlyList<LiveMakerScript> scripts,
        CancellationToken token)
    {
        var objects = new Dictionary<string, DisplayObject>(Names);
        var uses = new List<DisplayUse>();
        var active = script.Commands.Where(command => !command.Muted).ToArray();
        bool galleryStart = IsGalleryStart(script, active);
        bool inSystem = LiveMakerResources.Member(script.Asset)?.StartsWith("ノベルシステム/", StringComparison.OrdinalIgnoreCase) == true;
        foreach (var command in active)
        {
            token.ThrowIfCancellationRequested();
            foreach (string name in objects.Where(pair => pair.Value.Indent > command.Indent).Select(pair => pair.Key).ToArray())
                objects.Remove(name);
            if (command.Opcode is 0x03 or 0x04 or 0x05 or 0x06 or 0x21 or 0x28 or 0x29)
            {
                foreach (string name in objects.Where(pair => pair.Value.Indent >= command.Indent).Select(pair => pair.Key).ToArray())
                    objects.Remove(name);
            }

            if (command.Opcode is ObjDel or SetProp)
            {
                ReadPropertyChange(command, objects, uses);
                continue;
            }
            if (command.Opcode == TextIns)
            {
                foreach (var glyph in command.Glyphs)
                    if (glyph.Kind == 0x09 && LiveMakerResources.MemberPath(glyph.Value) is { } inlineImage)
                        yield return new(inlineImage, Scene, $"TpWord102 内联图像 · TextIns@0x{command.Offset:X}", glyph.Offset);
                continue;
            }
            if (!CreatesObject(command.Opcode)) continue;

            string? objectName = command.Properties.GetValueOrDefault(Name)?.Literal?.Text;
            string? parentName = command.Properties.GetValueOrDefault(Parent)?.Literal?.Text;
            var parent = parentName is not null ? objects.GetValueOrDefault(parentName) : null;
            string? ui = IsInterfaceComponent(command.Opcode) ? $"{OpcodeName(command.Opcode)}@0x{command.Offset:X}" : null;
            if (galleryStart && command.Opcode == ImgNew && parentName == "\u0001" && objectName == "CGモード背景" &&
                command.Properties.GetValueOrDefault(4)?.Literal?.Number == 0 &&
                command.Properties.GetValueOrDefault(5)?.Literal?.Number == 0)
                ui = "鉴赏界面根图层（与 PrevMenuNew、CGCaption 同页）";
            var node = new DisplayObject(objectName, command.Indent, command.Opcode, parent, ui);
            if (objectName is { Length: > 0 })
            {
                ForgetObject(objects, objectName);
                objects[objectName] = node;
            }
            if (parent is not null && parent.Indent == command.Indent && ui is not null &&
                (command.Opcode == MesNew || parent.Opcode == BoxNew))
                parent.InterfaceEvidence ??= $"{OpcodeName(command.Opcode)} PR_PARENT@0x{command.Properties[Parent].Offset:X}";

            foreach (var (property, expression) in command.Properties)
            {
                string? field = SourceProperty(command.Opcode, property);
                if (field is not null && expression.Literal is { Kind: 4, Text.Length: > 0 } image)
                    uses.Add(new(node, image, $"{OpcodeName(command.Opcode)} {field} · 命令@0x{command.Offset:X}"));
            }
        }

        foreach (var use in uses)
        {
            string? ui = use.Object.InterfaceEvidence ?? use.Object.Parent?.InterfaceEvidence;
            if (ui is not null)
                yield return new(use.Source.Text!, Interface, use.Operation + " · " + ui, use.Source.Offset);
            else if (!inSystem && use.Object.Name is { Length: > 0 })
                yield return new(use.Source.Text!, Scene, use.Operation + " · 场景显示对象", use.Source.Offset);
        }
        foreach (var reference in LiveMakerSceneImages.Read(script, scripts, token))
            yield return reference;
    }

    private static void ReadPropertyChange(LiveMakerCommand command, Dictionary<string, DisplayObject> objects, List<DisplayUse> uses)
    {
        string? targetName = command.Arguments.FirstOrDefault()?.Literal?.Text;
        if (command.Opcode == ObjDel)
        {
            ForgetObject(objects, targetName);
            return;
        }
        if (command.Arguments is not [_, { Literal.Number: int property }, var value])
        {
            ForgetObject(objects, targetName);
            return;
        }
        if (property is Name - 1 or Parent - 1)
        {
            ForgetObject(objects, targetName);
            return;
        }
        if (targetName is null || !objects.TryGetValue(targetName, out var target)) return;
        string? field = SourceProperty(target.Opcode, property + 1);
        if (field is not null && value.Literal is { Kind: 4, Text.Length: > 0 } image)
            uses.Add(new(target, image, $"SetProp {field} · 命令@0x{command.Offset:X}"));
    }

    private static void ForgetObject(Dictionary<string, DisplayObject> objects, string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            objects.Clear();
            return;
        }
        if (!objects.Remove(name, out var removed)) return;
        foreach (var candidate in objects.Where(pair => DescendsFrom(pair.Value, removed)).Select(pair => pair.Key).ToArray())
            objects.Remove(candidate);
    }

    private static bool DescendsFrom(DisplayObject node, DisplayObject ancestor)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            if (ReferenceEquals(parent, ancestor)) return true;
        return false;
    }

    // LiveNovel's generated startup page uses the root image with the preview menu and caption as one interface.
    private static bool IsGalleryStart(LiveMakerScript script, IReadOnlyList<LiveMakerCommand> active) =>
        Names.Equals(LiveMakerResources.Member(script.Asset), "ノベルシステム/CGモード/■開始.lsb") &&
        active.Any(command => IsRootComponent(command, PreviewMenu)) && active.Any(command => IsRootComponent(command, CgCaption));

    private static bool IsRootComponent(LiveMakerCommand command, byte opcode) => command.Opcode == opcode &&
        command.Properties.GetValueOrDefault(Parent)?.Literal?.Text == "\u0001";

    private static bool CreatesObject(byte opcode) => opcode is BoxNew or ImgNew or MesNew or 0x0B or 0x0C or 0x17 or 0x18 or
        Menu or Button or 0x2A or 0x2B or 0x2C or 0x30 or 0x31 or TileNew or SliderNew or ScrollbarNew or GaugeNew or CgCaption or PreviewMenu;

    private static bool IsInterfaceComponent(byte opcode) => opcode is MesNew or Menu or Button or SliderNew or ScrollbarNew or GaugeNew or CgCaption or PreviewMenu;

    private static string? SourceProperty(byte opcode, int property) => (opcode, property) switch
    {
        (ImgNew or TileNew or 0x30 or 0x31 or Button or SliderNew or ScrollbarNew or GaugeNew or CgCaption, Source) => "PR_SOURCE",
        (Menu, 55) => "PR_BORDERSOURCETL",
        (Menu, 56) => "PR_BORDERSOURCETC",
        (Menu, 57) => "PR_BORDERSOURCETR",
        (Menu, 58) => "PR_BORDERSOURCECL",
        (Menu, 59) => "PR_BORDERSOURCECC",
        (Menu, 60) => "PR_BORDERSOURCECR",
        (Menu, 61) => "PR_BORDERSOURCEBL",
        (Menu, 62) => "PR_BORDERSOURCEBC",
        (Menu, 63) => "PR_BORDERSOURCEBR",
        (Menu, 70) => "PR_SCROLLSOURCE",
        (Menu, 71) => "PR_CHECKSOURCE",
        (Button, 84) => "PR_HOVERSOURCE",
        (Button, 85) => "PR_PRESSEDSOURCE",
        (Button, 134) => "PR_CLICKEDSOURCE",
        (SliderNew or ScrollbarNew, 122) => "PR_THUMBSOURCE",
        (SliderNew or ScrollbarNew, 123) => "PR_BUTTONSOURCE",
        _ => null,
    };

    private static string OpcodeName(byte opcode) => opcode switch
    {
        ImgNew => "ImgNew", MesNew => "MesNew", Menu => "Menu", Button => "Button", TileNew => "TileNew",
        SliderNew => "SliderNew", ScrollbarNew => "ScrollbarNew", GaugeNew => "GaugeNew", CgCaption => "CGCaption",
        PreviewMenu => "PrevMenuNew", 0x30 => "MapImgNew", 0x31 => "WaveNew", _ => $"命令 0x{opcode:X2}",
    };
}
