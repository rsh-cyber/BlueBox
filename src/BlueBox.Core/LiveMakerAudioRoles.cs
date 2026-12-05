using System.Globalization;

namespace BlueBox.Core;

internal static class LiveMakerAudioRoles
{
    private const byte TextIns = 0x14, Sound = 0x2A, EventGlyph = 0x06;
    private const int Name = 1, Source = 3, Volume = 0x1D;
    private const string SoundDirectory = "サウンド\\";

    internal static IEnumerable<LiveMakerReference> Read(LiveMakerScript script,
        IReadOnlyList<LiveMakerScript> scripts, CancellationToken token)
    {
        foreach (var command in script.Commands)
        {
            token.ThrowIfCancellationRequested();
            if (command.Muted) continue;
            if (command.Opcode == Sound && DirectSound(command) is { } direct) yield return direct;
            if (command.Opcode != TextIns) continue;

            var calls = command.Glyphs.Where(glyph => glyph.Kind == EventGlyph)
                .Select(glyph => ReadPlaySnd(glyph)).OfType<PlaySnd>().ToArray();
            if (calls.Length == 0 || LiveMakerMessages.FindHandler(script, command, scripts) is not { } handler ||
                FindSoundOffset(handler.Script, token) is not int soundOffset) continue;

            string[] supporting = new[] { handler.Creator.Asset.Id }.Concat(handler.RouteScriptIds)
                .Where(id => id != script.Asset.Id && id != handler.Script.Asset.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var play in calls)
            {
                string path = play.Path.Contains(SoundDirectory, StringComparison.OrdinalIgnoreCase)
                    ? play.Path : SoundDirectory + play.Path;
                yield return new(path, play.Category, $"TpWord102 PLAYSND [{play.Channel}] · Sound.PR_SOURCE @0x{soundOffset:X}",
                    play.Offset, handler.Script.Asset.Id, supporting, IsPageAudio: true);
            }
        }
    }

    private static LiveMakerReference? DirectSound(LiveMakerCommand command)
    {
        string? channel = command.Properties.GetValueOrDefault(Name)?.Literal?.Text;
        string? mixer = Variable(command.Properties.GetValueOrDefault(Volume));
        string? path = StaticPath(command.Properties.GetValueOrDefault(Source)?.Literal?.Text);
        string? category = (channel, mixer) switch
        {
            ("BGM" or "BGM2", "StatusBGMVolume") => "音乐",
            ("SE" or "SE2", "StatusSEVolume") => "音效",
            _ => null,
        };
        return path is null || category is null ? null
            : new(path, category, $"LSB Sound.PR_SOURCE [{channel} / {mixer}]", command.Offset);
    }

    private sealed record PlaySnd(string Path, string Channel, string Category, int Offset);

    private static PlaySnd? ReadPlaySnd(LiveMakerGlyph glyph)
    {
        if (LiveMakerEvent.Parse(glyph.Value) is not
            { Name: "PLAYSND", Arguments: [var source, var channel, "NORMAL" or "REPEAT" or "WAIT", var volume, var repeatAt] } ||
            StaticPath(source) is not { } path || !Path.HasExtension(path) ||
            !int.TryParse(volume, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ||
            !int.TryParse(repeatAt, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return null;

        // Voice tracks can play sound effects. A mixer channel alone cannot identify a dialogue recording.
        string? category = channel switch
        {
            "BGM" or "BGM2" => "音乐",
            "SE" or "SE2" => "音效",
            _ => null
        };
        return category is null ? null : new(path, channel, category, glyph.Offset);
    }

    private static string? StaticPath(string? value) =>
        value is { Length: > 0 } && value == value.Trim() && value.IndexOfAny(['?', '*', '"', '<', '>', '|']) < 0 &&
        LiveMakerResources.MemberPath(value) != null ? value : null;

    private static string? Variable(LiveMakerExpression? expression) => expression?.Value is { Kind: 0 } value ? value.Text : null;

    // Follow the compiled event branch from its parameter test to the Sound source. Any unrecognized
    // transform between the parameter assignment and playback leaves the reference unresolved.
    private static int? FindSoundOffset(LiveMakerScript handler, CancellationToken token)
    {
        var commands = handler.Commands;
        int dispatch = -1;
        for (int i = 0; i < commands.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (commands[i] is not { Opcode: 0x00 or 0x01, Muted: false, Arguments: [var expression] } ||
                !IsPlaySndTest(expression)) continue;
            if (dispatch >= 0) return null;
            dispatch = i;
        }
        if (dispatch < 0) return null;

        int indent = commands[dispatch].Indent + 1;
        var branch = commands.Skip(dispatch + 1).TakeWhile(command => command.Indent >= indent).ToArray();
        var sounds = branch.Where(command => command.Opcode == Sound && !command.Muted).Take(2).ToArray();
        if (sounds is not [{ Indent: var soundIndent } sound] || soundIndent != indent ||
            sound.Properties.GetValueOrDefault(Name) is not { } channel ||
            !ReadsParameter(channel, 2, "____arg") ||
            Variable(sound.Properties.GetValueOrDefault(Source)) is not { Length: > 0 } source ||
            channel.Operations.Any(operation => operation.Result == source)) return null;

        int soundAt = Array.IndexOf(branch, sound);
        int bindAt = Array.FindIndex(branch, command => command is
            { Opcode: 0x0E, Muted: false, Arguments: [var expression] } && command.Indent == indent &&
            ReadsParameter(expression, 1, source));
        if (bindAt < 0 || bindAt >= soundAt || branch.Take(bindAt).Any(command =>
            !command.Muted && command.Indent == indent && (command.Opcode == 0x2D ||
                command is { Opcode: 0x04 or 0x06, Arguments: [var condition] } && condition.Literal?.Number == 1))) return null;

        int prefixAt = bindAt + 1;
        if (prefixAt < soundAt && LiveMakerEventPath.IsCalculatedSourceCall(branch[prefixAt], indent, source)) prefixAt++;
        if (prefixAt + 1 >= soundAt || branch[prefixAt] is not { Opcode: 0x00, Muted: false, Arguments: [var guard] } ||
            branch[prefixAt].Indent != indent || !LiveMakerEventPath.TestsForMissingDirectory(guard, source, SoundDirectory) ||
            branch[prefixAt + 1] is not { Opcode: 0x0E, Muted: false, Arguments: [var prepend] } ||
            branch[prefixAt + 1].Indent != indent + 1 || !LiveMakerEventPath.PrependsDirectory(prepend, source, SoundDirectory)) return null;

        // The compiled repeat optimization can return before reaching Sound. Its calls are confined to
        // the early-return branch, so they cannot rewrite the path used by Sound.
        var rest = branch[(prefixAt + 2)..soundAt];
        return rest.Length == 0 || IsEarlyReturn(rest, indent, source) ? sound.Offset : null;
    }

    private static bool IsPlaySndTest(LiveMakerExpression expression) => expression.Operations is
        [
            { Opcode: 1, Operands: [{ Kind: 4, Text: "PLAYSND" }] } name,
            var fetch,
            { Opcode: 0x0C, Operands: [var left, var right] } equal,
            var result,
        ] && ReadsParameter(fetch, 0) && From(left, fetch) && From(right, name) &&
        Copies(result, "____arg", equal.Result) && DistinctResults(expression);

    private static bool ReadsParameter(LiveMakerExpression? expression, int index, string result) =>
        expression?.Operations is [var fetch, var assign] && ReadsParameter(fetch, index) &&
        fetch.Result != result && Copies(assign, result, fetch.Result);

    private static bool ReadsParameter(LiveMakerOperation operation, int index) =>
        operation is { Opcode: 0x0A, Operands: [{ Kind: 0, Text: "@ParamStr" }, { Kind: 1, Number: var slot }] } &&
        slot == index;

    private static bool IsEarlyReturn(LiveMakerCommand[] commands, int indent, string source) => commands is
        [
            { Opcode: 0x00, Muted: false, Arguments: [var guard] } branch,
            { Opcode: 0x05, Muted: false, Arguments: [var call] } invoke,
            { Opcode: 0x06, Muted: false, Arguments: [var condition] } exit,
        ] && branch.Indent == indent && invoke.Indent == indent + 1 && exit.Indent == indent + 1 &&
        call.Literal is { Kind: 3, Number: 1 } && condition.Literal is { Kind: 3, Number: 1 } &&
        guard.Operations.All(operation => operation.Result != source &&
            (operation.Opcode is 1 or 0x08 or 0x0A or 0x0C || operation is { Opcode: 0x0B, Function: 0x02 or 0x13 }));

    private static bool Copies(LiveMakerOperation operation, string result, string from) =>
        operation is { Opcode: 1, Operands: [{ Kind: 0, Text: var name }] } && operation.Result == result && name == from;

    private static bool From(LiveMakerOperand operand, LiveMakerOperation operation) => operand.Kind == 0 && operand.Text == operation.Result;

    private static bool DistinctResults(LiveMakerExpression expression) =>
        expression.Operations.Select(operation => operation.Result).Distinct(StringComparer.Ordinal).Count() == expression.Operations.Count;
}
