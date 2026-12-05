namespace BlueBox.Core;

internal static partial class LiveMakerGallery
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const int Source = 3, OnLeftButtonDown = 37, OnLeftButtonUp = 38;

    private sealed record ThumbnailCalculation(string Directory, string Array, string? IndexVariable, string PathVariable);
    private sealed record TableLoad(string Array, string Path, LiveMakerScript Script, LiveMakerCommand Command);
    private sealed record TableCopy(LiveMakerScript Script, LiveMakerCommand Command);

    internal static IEnumerable<(LiveMakerScript Script, LiveMakerReference Reference)> CollectThumbnails(
        ProjectSession project, IReadOnlySet<string> packages, IReadOnlyList<LiveMakerScript> scripts, CancellationToken token)
    {
        foreach (var package in project.Assets.Where(asset => asset.ArchiveIndex.HasValue && packages.Contains(Slash(asset.Package)))
                     .GroupBy(asset => Slash(asset.Package), Names))
        {
            token.ThrowIfCancellationRequested();
            var scoped = scripts.Where(script => Names.Equals(Slash(script.Asset.Package), package.Key)).ToArray();
            if (scoped.Length == 0) continue;
            var images = package.Where(asset => asset.Kind == "image" && asset.Error.Length == 0 && asset.CanPreview)
                .ToLookup(Member, Names);
            var reads = scoped.SelectMany(script => script.Commands.Select(command => ReadTableLoad(script, command)))
                .OfType<TableLoad>().ToArray();
            foreach (bool recall in new[] { false, true })
            {
                var tables = package.Where(asset => recall ? IsRecallList(Member(asset)) : IsList(Member(asset))).Take(2).ToArray();
                if (tables is not [var table] || LiveMakerResources.Member(table) is not { } tablePath ||
                    reads.Where(load => Names.Equals(load.Path, tablePath)).Take(2).ToArray() is not [var load]) continue;
                var index = ReadList(project.Root, table, images, token, recall);
                if (index.Length == 0) continue;
                string galleryDirectory = tablePath[..(tablePath.LastIndexOf('/') + 1)];
                var stems = index.GroupBy(asset => Path.GetFileNameWithoutExtension(Member(asset)), Names).ToArray();
                foreach (var script in scoped)
                {
                    for (int i = 0; i < script.Commands.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var command = script.Commands[i];
                        if (command is not { Opcode: 0x0E, Muted: false, Arguments: [var expression] } ||
                            ReadThumbnailCalculation(expression) is not { } calculation ||
                            !Names.Equals(calculation.Directory, galleryDirectory) ||
                            (calculation.IndexVariable is null) != recall ||
                            ThumbnailSink(script.Commands, i, calculation.PathVariable) is not { } sink ||
                            ClickHandler(sink, scoped) is not { } handler) continue;

                        TableCopy? copy = null;
                        if (recall)
                        {
                            copy = RecallCopy(scoped, script, i, calculation, load);
                            if (copy is null) continue;
                        }
                        else if (!Names.Equals(calculation.Array, load.Array) || i == 0 ||
                            !IsTableLoop(script.Commands[i - 1], command.Indent, calculation.Array, calculation.IndexVariable!)) continue;
                        if (!TableIsStable(scoped, load, copy?.Command)) continue;

                        foreach (var match in stems)
                        {
                            if (match.Take(2).ToArray() is not [var original]) continue;
                            string path = galleryDirectory + match.Key + ".gal";
                            // 回想表首列可以直接引用缩略图，CG 索引则标记鉴赏原图。
                            if (images[path].Take(2).ToArray() is not [var thumbnail] || (!recall && thumbnail.Id == original.Id)) continue;
                            string operation = recall ? $"场景回想缩略图 · CopyArray@0x{copy!.Command.Offset:X} · StringToArray 首列" : "鉴赏缩略图";
                            yield return (script, new(path, "界面", $"{operation} · VFF 索引 {tablePath} · LoadTextFile@0x{load.Command.Offset:X}" +
                                $" · ExtractFileName/ChangeFileExt@0x{command.Offset:X} · ImgNew PR_SOURCE@0x{sink.Offset:X}",
                                sink.Properties[Source].Value!.Offset, load.Script.Asset.Id,
                                copy is null ? [handler.Asset.Id, table.Id] : [handler.Asset.Id, table.Id, copy.Script.Asset.Id]));
                        }
                    }
                }
            }
        }
    }

    private static TableLoad? ReadTableLoad(LiveMakerScript script, LiveMakerCommand command)
    {
        if (command is not { Opcode: 0x0E, Muted: false, Arguments: [var calculation] } || calculation.Operations is not
            [{ Opcode: 1, Operands: [{ Kind: 4, Text: var path }] } literal,
             { Opcode: 0x0B, Function: 0x48, Operands: [{ Kind: 0, Text: { Length: > 0 } array }, var file] } load,
             { Opcode: 1, Result: "____arg", Operands: [var value] }] ||
            !IsVariable(file, literal.Result) || !IsVariable(value, load.Result) ||
            LiveMakerResources.MemberPath(path) is not { } maybePath) return null;
        return new(array, maybePath, script, command);
    }

    // The compiler emits a table lookup, ExtractFileName, ChangeFileExt and concatenation within one Calc expression.
    private static ThumbnailCalculation? ReadThumbnailCalculation(LiveMakerExpression expression)
    {
        if (expression.Operations is not
            [{ Opcode: 1, Operands: [{ Kind: 4, Text: { Length: > 1 } directory }] } prefix,
             { Opcode: 1, Operands: [{ Kind: 4, Text: ".gal" or ".GAL" }] } extension,
             { Opcode: 0x0A, Operands: [{ Kind: 0, Text: { Length: > 0 } array }, var subscriptIndex] } subscript,
             { Opcode: 1, Operands: [var index] } row,
             { Opcode: 0x0B, Function: 0x4C, Operands: [var filename] } extract,
             { Opcode: 0x0B, Function: 0x50, Operands: [var bareName, var suffix] } change,
             { Opcode: 0x13, Operands: [var root, var name] } concatenate,
             { Opcode: 1, Result: { Length: > 0 } output, Operands: [var value] }] ||
            !IsVariable(index, subscript.Result) || !IsVariable(filename, row.Result) ||
            !IsVariable(bareName, extract.Result) || !IsVariable(suffix, extension.Result) ||
            !IsVariable(root, prefix.Result) || !IsVariable(name, change.Result) || !IsVariable(value, concatenate.Result) ||
            subscriptIndex is not ({ Kind: 0, Text.Length: > 0 } or { Kind: 1, Number: 0 }) ||
            expression.Operations.Select(op => op.Result).Append(array).Append(subscriptIndex.Text ?? "\u0001").Distinct(Names).Count() != 10 ||
            !directory.EndsWith('/') && !directory.EndsWith('\\')) return null;
        return new(Slash(directory), array, subscriptIndex.Text, output);
    }

    private static bool IsTableLoop(LiveMakerCommand command, int bodyIndent, string rowArray, string rowIndex) =>
        command is { Opcode: 0x1F, Muted: false, Arguments: [var condition] } && command.Indent == bodyIndent - 1 &&
        condition.Operations is
        [{ Opcode: 0x0B, Function: 4, Operands: [var array] } size,
         { Opcode: 0x0E, Operands: [var index, var bound] } comparison,
         { Opcode: 1, Result: "____arg", Operands: [var result] }] &&
        IsVariable(array, rowArray) && IsVariable(index, rowIndex) &&
        IsVariable(bound, size.Result) && IsVariable(result, comparison.Result) &&
        condition.Operations.Select(operation => operation.Result).Append(rowArray).Append(rowIndex)
            .Distinct(Names).Count() == 5;

    private static bool TableIsStable(IEnumerable<LiveMakerScript> scripts, TableLoad load, LiveMakerCommand? copy) =>
        scripts.SelectMany(script => script.Commands).All(command => command.Muted || ReferenceEquals(command, load.Command) ||
            ReferenceEquals(command, copy) || PreservesTable(command, load.Array));

    private static bool PreservesTable(LiveMakerCommand command, string table)
    {
        if (Names.Equals(command.ResultVariable, table) || Names.Equals(command.Name, table) &&
            (command.Opcode is 0x10 or 0x11 || command.Opcode == 0x0F && command.Arguments.Any(expr => expr.Operations.Count > 0)))
            return false;
        foreach (var expression in command.Arguments.Concat(command.Properties.Values))
        {
            var aliases = new HashSet<string>(Names);
            foreach (var operation in expression.Operations)
            {
                if (Names.Equals(operation.Result, table) || aliases.Contains(operation.Result)) return false;
                if (!operation.Operands.Any(operand => IsVariable(operand, table))) continue;
                if (operation is { Opcode: 0x0A, Operands: [var array, _] } && IsVariable(array, table)) aliases.Add(operation.Result);
                else if (operation is not { Opcode: 0x0B, Function: 4 or 0x1E }) return false;
            }
        }
        return true;
    }

    private static TableCopy? RecallCopy(IReadOnlyList<LiveMakerScript> scoped, LiveMakerScript script, int index,
        ThumbnailCalculation calculation, TableLoad load)
    {
        if (index < 2 || LiveMakerResources.Member(script.Asset) is not { } page ||
            script.Commands[index - 1] is not { Opcode: 0x0E, Muted: false, Arguments: [var split] } splitRow ||
            splitRow.Indent != script.Commands[index].Indent || !SplitsIndexedRow(split, calculation.Array, out var table, out var row) ||
            !IsTableLoop(script.Commands[index - 2], splitRow.Indent, table!, row!)) return null;
        const string startPath = "ノベルシステム/シーン回想/■開始.lsb";
        var starts = scoped.Where(candidate => Names.Equals(LiveMakerResources.Member(candidate.Asset), startPath)).Take(2).ToArray();
        if (starts is not [var start]) return null;
        var copies = start.Commands.Select((command, i) => (command, i)).Where(item =>
            item.command is { Opcode: 0x0E, Muted: false, Arguments: [var expression] } && expression.Operations is
            [{ Opcode: 0x0B, Function: 0x46, Operands: [var to, var from] } copy,
             { Opcode: 1, Result: "____arg", Operands: [var result] }] && IsVariable(to, table!) &&
            IsVariable(from, load.Array) && IsVariable(result, copy.Result)).Take(2).ToArray();
        if (copies is not [var mirror] || Names.Equals(table, load.Array)) return null;
        foreach (var command in start.Commands.Skip(mirror.i + 1).Where(command => !command.Muted))
        {
            if (!PreservesTable(command, table!)) return null;
            if (command is { Opcode: 0x05, DestinationLine: 0, Arguments: [var condition] } &&
                condition.Literal?.Number == 1 && Names.Equals(LiveMakerResources.CompiledPage(command.Name), page))
                return new(start, mirror.command);
        }
        return null;
    }

    private static bool SplitsIndexedRow(LiveMakerExpression expression, string columns, out string? table, out string? row)
    {
        table = row = null;
        if (expression.Operations is not
            [{ Opcode: 1, Operands: [{ Kind: 4, Text: "/" }] } separator,
             { Opcode: 0x0A, Operands: [{ Kind: 0, Text: { Length: > 0 } array }, { Kind: 0, Text: { Length: > 0 } index }] } subscript,
             { Opcode: 1, Operands: [var item] } value,
             { Opcode: 0x0B, Function: 0x1D, Operands: [var text, var target, var delimiter] } split,
             { Opcode: 1, Result: "____arg", Operands: [var result] }] || !IsVariable(item, subscript.Result) ||
            !IsVariable(text, value.Result) || !IsVariable(target, columns) || !IsVariable(delimiter, separator.Result) ||
            !IsVariable(result, split.Result) || expression.Operations.Select(op => op.Result).Append(array).Append(index).Append(columns)
                .Distinct(Names).Count() != 8) return false;
        table = array;
        row = index;
        return true;
    }

    private static LiveMakerCommand? ThumbnailSink(IReadOnlyList<LiveMakerCommand> commands, int index, string output)
    {
        if (++index >= commands.Count) return null;
        int indent = commands[index - 1].Indent;
        if (commands[index] is { Opcode: 0x00, Muted: false, Arguments: [var condition] } && commands[index].Indent == indent &&
            condition.Operations.All(operation => !Names.Equals(operation.Result, output) &&
                (operation.Opcode != 0x0B || operation.Function == 0x1E)))
        {
            if (++index >= commands.Count) return null;
            indent++;
        }
        var command = commands[index];
        return command is { Opcode: 0x09, Muted: false } && command.Indent == indent &&
                IsVariable(command.Properties.GetValueOrDefault(Source)?.Value, output) ? command : null;
    }

    private static LiveMakerScript? ClickHandler(LiveMakerCommand command, IReadOnlyList<LiveMakerScript> scripts)
    {
        foreach (int field in new[] { OnLeftButtonDown, OnLeftButtonUp })
        {
            if (command.Properties.GetValueOrDefault(field)?.Literal?.Text is not { Length: > 0 } target) continue;
            int separator = target.LastIndexOf(':');
            string? page = LiveMakerResources.CompiledPage(separator >= 0 ? target[..separator] : target);
            if (page is null) continue;
            var matches = scripts.Where(script => Names.Equals(LiveMakerResources.Member(script.Asset), page)).Take(2).ToArray();
            if (matches is [var handler] && (separator < 0 || handler.Commands.Count(label =>
                    label is { Opcode: 0x03, Muted: false } && Names.Equals(label.Name, target[(separator + 1)..])) == 1)) return handler;
        }
        return null;
    }

    private static bool IsVariable(LiveMakerOperand? operand, string name) => operand is { Kind: 0, Text: var variable } && Names.Equals(variable, name);
}
