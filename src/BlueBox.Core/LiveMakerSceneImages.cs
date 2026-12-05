namespace BlueBox.Core;

internal static class LiveMakerSceneImages
{
    private const string BaseDirectory = "CGBASEDIR";
    private const string GraphicDirectory = "グラフィック\\";
    private const int Name = 1, Source = 3;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record SceneBranch(int SelectorOffset, int SinkOffset, bool RequiresGraphicDirectory);

    internal static IEnumerable<LiveMakerReference> Read(LiveMakerScript script, IReadOnlyList<LiveMakerScript> scripts,
        CancellationToken token)
    {
        if (!script.Commands.Any(command => command is { Opcode: 0x14, Muted: false } && command.Glyphs.Any(IsSceneGlyph)))
            yield break;
        var scope = scripts.Where(candidate => Names.Equals(LiveMakerResources.Slash(candidate.Asset.Package),
            LiveMakerResources.Slash(script.Asset.Package))).ToArray();
        if (scope.Any(candidate => candidate.Commands.Any(command => !command.Muted && command.Glyphs.Any(glyph =>
                glyph.Kind == 6 && LiveMakerEvent.Parse(glyph.Value)?.Name == BaseDirectory)))) yield break;

        var declarations = scope.SelectMany(candidate => candidate.Commands
            .Where(command => command is { Opcode: 0x0F, Muted: false } && Names.Equals(command.Name, BaseDirectory))
            .Select(command => (Script: candidate, Command: command))).Take(2).ToArray();
        if (declarations is not [var declaration] || !EmptyGlobalString(declaration.Command)) yield break;

        var handlers = new Dictionary<string, SceneBranch?>(StringComparer.Ordinal);
        foreach (var command in script.Commands)
        {
            token.ThrowIfCancellationRequested();
            if (command is not { Opcode: 0x14, Muted: false } || !command.Glyphs.Any(IsSceneGlyph)) continue;
            var handler = LiveMakerMessages.FindHandler(script, command, scope);
            if (handler is null || !UsesInitialDirectory(scope, handler.Script)) continue;
            foreach (var glyph in command.Glyphs)
            {
                var scene = glyph.Kind == 6 ? LiveMakerEvent.Parse(glyph.Value) : null;
                if (scene is null || !TryScenePath(scene, out string? path)) continue;
                string key = handler.Script.Asset.Id + "\0" + scene.Name;
                if (!handlers.TryGetValue(key, out var evidence))
                    handlers[key] = evidence = ImageBranch(handler.Script, scene.Name);
                if (evidence is null || evidence.RequiresGraphicDirectory &&
                    !scene.Arguments[1].StartsWith(GraphicDirectory, StringComparison.Ordinal)) continue;
                var supportingScripts = handler.RouteScriptIds.Concat([handler.Creator.Asset.Id, declaration.Script.Asset.Id])
                    .Where(id => id != script.Asset.Id && id != handler.Script.Asset.Id)
                    .Distinct(StringComparer.Ordinal).ToArray();
                yield return new(path!, "场景图像",
                    $"TpWord102 {scene.Name} · TextIns@0x{command.Offset:X} · MesNew PR_ONNOTIFY@0x{handler.Component.Offset:X}" +
                    $" · 调度分支@0x{evidence.SelectorOffset:X} · 图像 Source@0x{evidence.SinkOffset:X}",
                    glyph.Offset, handler.Script.Asset.Id, supportingScripts);
            }
        }
    }

    private static bool IsSceneGlyph(LiveMakerGlyph glyph) => glyph is { Kind: 6, Value: string payload } &&
        (payload.StartsWith("\u0001CREATECG\r\n", StringComparison.Ordinal) || payload.StartsWith("\u0001CHANGECG\r\n", StringComparison.Ordinal));

    private static bool TryScenePath(LiveMakerEvent scene, out string? path)
    {
        path = null;
        int count = scene.Name switch { "CREATECG" => 12, "CHANGECG" => 8, _ => 0 };
        if (count == 0 || scene.Arguments.Count != count || scene.Arguments[^1].Length != 0 ||
            scene.Arguments[0] is not { Length: > 0 } target || target.StartsWith('?') ||
            scene.Arguments[1].StartsWith('?') || scene.Arguments[2] is not ("NORMAL" or "REPEAT")) return false;
        path = LiveMakerResources.MemberPath(scene.Arguments[1]);
        return path is not null;
    }

    private static bool EmptyGlobalString(LiveMakerCommand declaration) => declaration is
        { VariableType: 4, VariableScope: 0, Arguments: [var initializer] } &&
        (initializer.Operations.Count == 0 || initializer.Literal is { Kind: 4, Text: "" });

    private static bool UsesInitialDirectory(IEnumerable<LiveMakerScript> scripts, LiveMakerScript handler)
    {
        LiveMakerCommand[] directoryEvent = Branch(handler, BaseDirectory)?.Commands ?? [];
        return scripts.All(script => script.Commands.Where(command => !command.Muted).All(command =>
            !(command.Opcode is 0x10 or 0x11 && Names.Equals(command.Name, BaseDirectory)) &&
            !Names.Equals(command.ResultVariable, BaseDirectory) &&
            (!command.Arguments.Concat(command.Properties.Values).SelectMany(expression => expression.Operations)
                    .Any(operation => Names.Equals(operation.Result, BaseDirectory)) ||
                script == handler && directoryEvent.Contains(command))));
    }

    private static SceneBranch? ImageBranch(LiveMakerScript handler, string eventName)
    {
        if (Branch(handler, eventName) is not { } branch) return null;
        int bodyIndent = branch.Selector.Indent + 1;
        bool needsDirectory = false;
        string? nameVariable = null;
        string? sourceVariable = null;
        for (int i = 0; i < branch.Commands.Length; i++)
        {
            var command = branch.Commands[i];
            if (command.Muted) continue;
            string? overwritten = command.Opcode is 0x0F or 0x10 or 0x11 ? command.Name : command.ResultVariable;
            if (overwritten is { Length: > 0 } && !LiveMakerEventPath.IsCalculatedSourceCall(command, bodyIndent, overwritten))
            {
                if (Names.Equals(overwritten, sourceVariable)) sourceVariable = null;
                if (Names.Equals(overwritten, nameVariable)) nameVariable = null;
            }
            if (command.Opcode != 0x0E)
            {
                foreach (var operation in command.Arguments.Concat(command.Properties.Values).SelectMany(expression => expression.Operations))
                {
                    if (Names.Equals(operation.Result, sourceVariable)) sourceVariable = null;
                    if (Names.Equals(operation.Result, nameVariable)) nameVariable = null;
                }
            }
            if (command.Opcode == 0x0E && command.Arguments is [var calculation])
            {
                if (calculation.Operations.Any(operation => Names.Equals(operation.Result, nameVariable))) nameVariable = null;
                if (calculation.Operations.Any(operation => Names.Equals(operation.Result, sourceVariable)))
                {
                    if (sourceVariable is not null && command.Indent == bodyIndent + 1 && i > 0 &&
                        branch.Commands[i - 1] is { Opcode: 0x00, Muted: false, Arguments: [var guard] } conditional &&
                        conditional.Indent == bodyIndent && LiveMakerEventPath.TestsForMissingDirectory(guard, sourceVariable, GraphicDirectory) &&
                        LiveMakerEventPath.PrependsDirectory(calculation, sourceVariable, GraphicDirectory))
                        needsDirectory = true;
                    else sourceVariable = null;
                }
                if (command.Indent == bodyIndent)
                {
                    nameVariable = ParamAssignment(calculation, 1) ?? nameVariable;
                    if (ParamAssignment(calculation, 2) is { } sourceParameter)
                    {
                        sourceVariable = sourceParameter;
                        needsDirectory = false;
                    }
                }
            }
            if (nameVariable is null || sourceVariable is null || Names.Equals(nameVariable, sourceVariable)) continue;
            if (command.Opcode == 0x09 && IsVariable(command.Properties.GetValueOrDefault(Name)?.Value, nameVariable) &&
                IsSource(command.Properties.GetValueOrDefault(Source), sourceVariable)) return new(branch.Selector.Offset, command.Offset, needsDirectory);
            if (command is { Opcode: 0x12, Arguments: [var target, { Literal.Number: Source - 1 }, var source] } &&
                IsVariable(target.Value, nameVariable) && IsSource(source, sourceVariable)) return new(branch.Selector.Offset, command.Offset, needsDirectory);
        }
        return null;
    }

    private static (LiveMakerCommand Selector, LiveMakerCommand[] Commands)? Branch(LiveMakerScript handler, string eventName)
    {
        var selectors = handler.Commands.Select((command, index) => (command, index)).Where(row =>
            row.command is { Opcode: 0x00 or 0x01, Muted: false, Arguments: [var expression] } && IsSelector(expression, eventName))
            .Take(2).ToArray();
        if (selectors is not [var selector]) return null;
        return (selector.command, handler.Commands.Skip(selector.index + 1)
            .TakeWhile(command => command.Indent > selector.command.Indent).ToArray());
    }

    private static bool IsSelector(LiveMakerExpression expression, string name) => expression.Operations is
        [{ Opcode: 1, Operands: [{ Kind: 4, Text: var label }] } literal,
         { Opcode: 0x0A, Operands: [{ Kind: 0, Text: "@ParamStr" }, { Kind: 1, Number: 0 }] } read,
         { Opcode: 0x0C, Operands: [var left, var right] } equal,
         { Opcode: 1, Result: "____arg", Operands: [var result] }] &&
        label == name && new[] { literal.Result, read.Result, equal.Result, "____arg", "@ParamStr" }.Distinct(Names).Count() == 5 &&
        (IsVariable(left, literal.Result) && IsVariable(right, read.Result) ||
        IsVariable(right, literal.Result) && IsVariable(left, read.Result)) && IsVariable(result, equal.Result);

    private static string? ParamAssignment(LiveMakerExpression expression, int index) => expression.Operations is
        [{ Opcode: 0x0A, Operands: [{ Kind: 0, Text: "@ParamStr" }, { Kind: 1, Number: var number }] } subscript,
         { Opcode: 1, Result: { Length: > 0 } assigned, Operands: [var variable] }] && index == number &&
        !Names.Equals(subscript.Result, "@ParamStr") && !Names.Equals(assigned, subscript.Result) &&
        !Names.Equals(assigned, BaseDirectory) && !Names.Equals(assigned, "@ParamStr") &&
        IsVariable(variable, subscript.Result)
            ? assigned : null;

    private static bool IsSource(LiveMakerExpression? expression, string source) => expression?.Operations is
        [{ Opcode: 0x13, Operands: [{ Kind: 0, Text: BaseDirectory }, var file] } concat,
         { Opcode: 1, Result: "____arg", Operands: [var temporary] }] && IsVariable(file, source) && IsVariable(temporary, concat.Result);

    private static bool IsVariable(LiveMakerOperand? value, string name) => value is { Kind: 0, Text: string variable } && Names.Equals(variable, name);
}
