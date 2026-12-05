namespace BlueBox.Core;

internal static class LiveMakerEventPath
{
    // The stock image and sound callbacks prepend their directory when a file has an
    // extension and Pos(directory, source) is zero. The sound callback uppercases source.
    internal static bool TestsForMissingDirectory(LiveMakerExpression expression, string source, string directory)
    {
        var operations = expression.Operations;
        if (operations.Count is not (8 or 9) ||
            operations[0] is not { Opcode: 1, Operands: [{ Kind: 4, Text: "" }] } empty ||
            operations[1] is not { Opcode: 1, Operands: [{ Kind: 4, Text: var path }] } prefix ||
            path != directory || operations.Any(operation => operation.Result == source) ||
            !DistinctResults(expression)) return false;

        int positionIndex = operations.Count - 6;
        string searched = source;
        if (positionIndex == 3)
        {
            if (operations[2] is not { Opcode: 0x0B, Function: 0x4A, Operands: [var text] } upper || !Variable(text, source))
                return false;
            searched = upper.Result;
        }
        return operations[positionIndex] is { Opcode: 0x0B, Function: 0x0F, Operands: [var needle, var haystack] } position &&
            Variable(needle, prefix.Result) && Variable(haystack, searched) &&
            operations[positionIndex + 1] is { Opcode: 0x0B, Function: 0x4D, Operands: [var file] } extension &&
            Variable(file, source) &&
            operations[positionIndex + 2] is { Opcode: 0x0C, Operands: [var pos, { Kind: 1, Number: 0 }] } absent &&
            Variable(pos, position.Result) &&
            operations[positionIndex + 3] is { Opcode: 0x14, Operands: [var ext, var blank] } hasExtension &&
            Variable(ext, extension.Result) && Variable(blank, empty.Result) &&
            operations[positionIndex + 4] is { Opcode: 0x08, Operands: [var nonempty, var missing] } both &&
            Variable(nonempty, hasExtension.Result) && Variable(missing, absent.Result) &&
            Copy(operations[positionIndex + 5], "____arg", both.Result);
    }

    internal static bool PrependsDirectory(LiveMakerExpression expression, string source, string directory) =>
        expression.Operations is
        [
            { Opcode: 1, Operands: [{ Kind: 4, Text: var path }] } prefix,
            { Opcode: 0x13, Operands: [var head, var tail] } concat,
            var assign,
        ] && path == directory && Variable(head, prefix.Result) && Variable(tail, source) &&
        Copy(assign, source, concat.Result) && DistinctResults(expression);

    internal static bool IsCalculatedSourceCall(LiveMakerCommand command, int indent, string source) =>
        command is { Opcode: 0x05, Muted: false, Arguments: [var guard] } && command.Indent == indent &&
        guard.Operations is
        [
            { Opcode: 1, Operands: [{ Kind: 4, Text: "?" }] } marker,
            { Opcode: 0x0B, Function: 0x51, Operands: [var needle, var med, { Kind: 1, Number: 1 }] } test,
            var result,
        ] && Variable(med, source) && Variable(needle, marker.Result) && Copy(result, "____arg", test.Result) &&
        guard.Operations.All(operation => operation.Result != source) && DistinctResults(guard);

    private static bool Variable(LiveMakerOperand operand, string name) => operand.Kind == 0 && operand.Text == name;

    private static bool Copy(LiveMakerOperation operation, string destination, string source) =>
        operation is { Opcode: 1, Operands: [var operand] } && operation.Result == destination && Variable(operand, source);

    private static bool DistinctResults(LiveMakerExpression expression) =>
        expression.Operations.Select(operation => operation.Result).Distinct(StringComparer.Ordinal).Count() == expression.Operations.Count;
}
