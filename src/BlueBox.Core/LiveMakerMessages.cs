namespace BlueBox.Core;

internal static class LiveMakerMessages
{
    private const int Name = 1, OnNotify = 0x22;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal sealed record Handler(LiveMakerScript Creator, LiveMakerCommand Component, LiveMakerScript Script,
        LiveMakerScript? Invoker, IReadOnlyList<string> RouteScriptIds);

    internal static Handler? FindHandler(LiveMakerScript caller, LiveMakerCommand text, IReadOnlyList<LiveMakerScript> scripts)
    {
        if (text is not { Opcode: 0x14, Muted: false, Arguments: [var target, ..] } ||
            target.Literal is not { Kind: 4, Text: { Length: > 0 } objectName }) return null;

        var scope = scripts.Where(script => Names.Equals(LiveMakerResources.Slash(script.Asset.Package),
            LiveMakerResources.Slash(caller.Asset.Package))).ToArray();
        var definitions = scope.SelectMany(script => script.Commands
            .Where(command => command is { Opcode: 0x0A, Muted: false } &&
                Names.Equals(command.Properties.GetValueOrDefault(Name)?.Literal?.Text, objectName))
            .Select(command => (Script: script, Component: command))).ToArray();
        if (definitions.Length == 0) return null;
        var first = definitions[0];
        string? path = Callback(first.Component);
        if (path is null || definitions.Any(row => row.Script.Asset.Id != first.Script.Asset.Id ||
            !Names.Equals(Callback(row.Component), path))) return null;
        var handlers = scope.Where(script => Names.Equals(LiveMakerResources.Member(script.Asset), path)).Take(2).ToArray();
        if (handlers is not [var handler] || scope.Any(script => script.Commands.Any(command => ChangesCallback(command, objectName))))
            return null;

        if (first.Script == caller)
        {
            var local = definitions.FirstOrDefault(row => row.Component.Indent == 0 && row.Component.Offset < text.Offset);
            if (local.Component is null || caller.Commands.Any(command => command.Offset > local.Component.Offset &&
                command.Offset < text.Offset && (Terminates(command) || DeletesObject(command, objectName)))) return null;
            return new(caller, local.Component, handler, null, []);
        }
        string? creatorPath = LiveMakerResources.Member(first.Script.Asset);
        var pages = scope.Where(script => LiveMakerResources.Member(script.Asset) != null)
            .ToLookup(script => LiveMakerResources.Member(script.Asset)!, Names);
        foreach (var invoker in scope)
        {
            for (int i = 0; i < invoker.Commands.Count; i++)
            {
                var call = invoker.Commands[i];
                if (call is not { Opcode: 0x05, Indent: 0, Muted: false, DestinationLine: int line, Arguments: [var condition] } ||
                    condition.Literal is not { Number: 1 } ||
                    !Names.Equals(LiveMakerResources.CompiledPage(call.Name), creatorPath) ||
                    EntryIndex(first.Script, line) is not int start || first.Script.Commands[start].Offset > first.Component.Offset) continue;
                var route = RouteAfter(invoker, i + 1, caller, text.Offset, objectName, pages);
                if (route != null) return new(first.Script, first.Component, handler, invoker, route);
            }
        }
        return null;
    }

    private static IReadOnlyList<string>? RouteAfter(LiveMakerScript invoker, int first, LiveMakerScript caller, int textOffset,
        string objectName, ILookup<string, LiveMakerScript> pages)
    {
        var queue = new Queue<(LiveMakerScript Script, int Index, string[] Route)>();
        var seen = new HashSet<(string Script, int Index)>();
        queue.Enqueue((invoker, first, [invoker.Asset.Id]));
        while (queue.TryDequeue(out var step))
        {
            for (int i = step.Index; i < step.Script.Commands.Count && seen.Add((step.Script.Asset.Id, i)); i++)
            {
                if (seen.Count > 100_000) return null;
                var command = step.Script.Commands[i];
                if (command.Muted) continue;
                if (step.Script == caller && command.Offset == textOffset) return step.Route;
                if (DeletesObject(command, objectName)) break;
                if (command is { Opcode: 0x04 or 0x05, DestinationLine: int line, Arguments: [var condition] } &&
                    condition.Literal?.Number != 0)
                {
                    var target = command.Name is "" ? step.Script : ResolvePage(command.Name, pages);
                    if (target != null && EntryIndex(target, line) is int start)
                    {
                        string[] route = step.Route.Contains(target.Asset.Id, Names) ? step.Route : [..step.Route, target.Asset.Id];
                        queue.Enqueue((target, start, route));
                    }
                }
                if (Terminates(command)) break;
            }
        }
        return null;
    }

    private static LiveMakerScript? ResolvePage(string? name, ILookup<string, LiveMakerScript> pages) =>
        LiveMakerResources.CompiledPage(name) is { } path && pages[path].Take(2).ToArray() is [var target] ? target : null;

    private static int? EntryIndex(LiveMakerScript script, int line)
    {
        if (line == 0) return script.Commands.Count > 0 ? 0 : null;
        var results = script.Commands.Select((command, index) => (command, index))
            .Where(row => row.command is { Opcode: 0x03, Muted: false } && row.command.Line == line).Take(2).ToArray();
        return results is [var found] ? found.index : null;
    }

    private static bool Terminates(LiveMakerCommand command) => command is { Muted: false, Indent: 0 } &&
        (command.Opcode is 0x2D or 0x28 or 0x29 ||
         command is { Opcode: 0x04 or 0x06, Arguments: [var condition] } && condition.Literal?.Number == 1);

    private static bool DeletesObject(LiveMakerCommand command, string objectName) =>
        command is { Opcode: 0x13, Muted: false, Arguments: [var target] } && Names.Equals(target.Literal?.Text, objectName);

    private static string? Callback(LiveMakerCommand command) =>
        LiveMakerResources.CompiledPage(command.Properties.GetValueOrDefault(OnNotify)?.Literal?.Text);

    // The runtime SetProp operand is zero based. The component mask uses property IDs starting at one.
    private static bool ChangesCallback(LiveMakerCommand command, string objectName) =>
        command is { Opcode: 0x12 or 0x39, Muted: false, Arguments: [var target, var property, _, ..] } &&
        (Names.Equals(target.Literal?.Text, objectName) && property.Literal?.Number is null or OnNotify - 1 ||
         target.Literal?.Text is null && property.Literal?.Number == OnNotify - 1);
}
