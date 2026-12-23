using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static partial class McpTools
{
    private static Dictionary<string, object> EmuObject(Dictionary<string, object> properties, params string[] required) => new()
    {
        ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false
    };

    private static object EmuArray(object items, int minItems, int maxItems) => new { type = "array", minItems, maxItems, items };
    private static object EmuNumber(long minimum, long maximum) => new { type = "integer", minimum, maximum };
    private static object EmuHex(int minimum, int maximum) => new
    {
        type = "string", minLength = minimum, maxLength = maximum, pattern = "^(?:[0-9A-Fa-f]{2})*$"
    };

    // The enclosing object and each kind's valid field combination are both closed.
    private static Dictionary<string, object> EmuKindObject(Dictionary<string, object> fields,
        params (string Kind, string[] Required, string[] Optional)[] variants)
    {
        fields["kind"] = new { type = "string", @enum = variants.Select(variant => variant.Kind) };
        var schema = EmuObject(fields, "kind");
        schema["oneOf"] = variants.Select(variant =>
        {
            string[] required = ["kind", .. variant.Required];
            string[] excluded = fields.Keys.Except(required.Concat(variant.Optional)).ToArray();
            return new
            {
                properties = new { kind = new { @const = variant.Kind } }, required,
                @not = new { anyOf = excluded.Select(name => new { required = new[] { name } }) }
            };
        }).ToArray();
        return schema;
    }

    private static Dictionary<string, object> EmuLimitsSchema() => EmuObject(new()
    {
        ["maxInstructions"] = EmuNumber(1, 5_000_000),
        ["maxMemOps"] = EmuNumber(1, 20_000_000),
        ["timeoutMs"] = EmuNumber(50, 3000)
    });

    private static Dictionary<string, object> EmuRequestSchema()
    {
        var id = new { type = "string", pattern = "^[A-Za-z0-9_-]{1,16}$", minLength = 1, maxLength = 16 };
        var path = new
        {
            type = "string", minLength = 1, maxLength = 512,
            description = "Relative path in the task's frozen sample list. No absolute path, traversal or host path.",
            pattern = @"^(?![\\/])(?!.*\.\.)(?!.*[ .](?:[\\/]|$))(?!.*[\\/]{2})(?!.*[\\/]$)[^:<>\x22|?*\x00-\x1F\x7F-\x9F]+$"
        };
        var u32 = EmuNumber(0, uint.MaxValue);
        var inlineHex = EmuHex(0, 2 * CoEmuContract.MaxInlineHexBytes);
        var input = EmuKindObject(new()
        {
            ["id"] = id, ["hex"] = inlineHex, ["relPath"] = path,
            ["offset"] = EmuNumber(0, long.MaxValue), ["length"] = EmuNumber(1, CoEmuContract.MaxSliceBytes)
        }, ("hex", ["id", "hex"], []), ("file-slice", ["id", "relPath", "offset", "length"], []));
        input["description"] = "Input IDs must be unique (case insensitive); references use the exact ID. A slice must fit its frozen source file.";

        var output = EmuObject(new()
        {
            ["size"] = EmuNumber(0, CoEmuContract.MaxSliceBytes), ["initHex"] = inlineHex, ["initFromInput"] = id
        }, "size");
        output["not"] = new { required = new[] { "initHex", "initFromInput" } };
        output["description"] = "Inline initHex must fit size. initFromInput copies up to size bytes from the named input (including an approved file slice).";
        var scratch = EmuObject(new() { ["size"] = EmuNumber(0, 4096), ["initHex"] = inlineHex }, "size");

        var arg = EmuKindObject(new()
        {
            ["value"] = u32, ["rva"] = u32, ["id"] = id, ["offset"] = u32
        }, ("const", ["value"], []), ("image-rva", ["rva"], []),
            ("input-ptr", ["id"], ["offset"]), ("input-len", ["id"], []),
            ("output-ptr", [], ["offset"]), ("output-len", [], []),
            ("scratch-ptr", [], ["offset"]), ("scratch-len", [], []));
        var thisArg = EmuKindObject(new() { ["value"] = u32, ["rva"] = u32, ["offset"] = u32 },
            ("const", ["value"], []), ("image-rva", ["rva"], []), ("scratch", [], ["offset"]));
        var call = EmuObject(new()
        {
            ["entryRva"] = u32, ["callingConvention"] = new { type = "string", @enum = new[] { "cdecl", "stdcall", "thiscall" } },
            ["args"] = EmuArray(arg, 0, 8), ["thisArg"] = thisArg
        }, "entryRva", "callingConvention", "args");
        call["if"] = new { properties = new { callingConvention = new { @const = "thiscall" } } };
        call["then"] = new { required = new[] { "thisArg" } };
        call["else"] = new { @not = new { required = new[] { "thisArg" } } };

        var write = EmuObject(new() { ["rva"] = u32, ["hex"] = EmuHex(2, 2 * CoEmuContract.MaxInlineHexBytes) }, "rva", "hex");
        var back = EmuKindObject(new()
        {
            ["id"] = id, ["rva"] = u32, ["offset"] = u32, ["length"] = EmuNumber(1, CoEmuContract.MaxReadbackBytes)
        }, ("input", ["id", "length"], ["offset"]), ("image-rva", ["rva", "length"], ["offset"]),
            ("output", ["length"], ["offset"]), ("scratch", ["length"], ["offset"]));

        var schema = EmuObject(new()
        {
            ["targetPe"] = path, ["calls"] = EmuArray(call, 1, 3),
            ["limits"] = EmuLimitsSchema(), ["allowMemoryCrt"] = new { type = "boolean", @default = false },
            ["inputs"] = EmuArray(input, 0, 2), ["output"] = output, ["scratch"] = scratch,
            ["memoryWrites"] = EmuArray(write, 0, 8), ["readbacks"] = EmuArray(back, 0, 4)
        }, "targetPe", "calls");
        schema["description"] = "sandbox-cpu-emu only. Run up to 3 local x86 PE functions with bounded guest-only buffers. " +
            "All inline hex combined is at most 1024 bytes (2048 hex characters). All readbacks combined are at most 32768 bytes. " +
            "The serialized signed request envelope (including proof) is at most 4096 bytes. " +
            "Use file-slice and initFromInput for larger inputs. Optional limits may only narrow desktop-approved limits.";
        return schema;
    }

    private static object EmuReportSchema()
    {
        var text = new { type = "string" };
        var nonnegative = new { type = "integer", minimum = 0 };
        var u32 = EmuNumber(0, uint.MaxValue);
        var target = EmuObject(new()
        {
            ["relativePath"] = text, ["sha256Prefix"] = new { type = "string", pattern = "^[0-9a-f]{16}$" },
            ["arch"] = new { @const = "x86" }
        }, "relativePath", "sha256Prefix", "arch");
        var limits = EmuLimitsSchema();
        limits["required"] = new[] { "maxInstructions", "maxMemOps", "timeoutMs" };
        var call = EmuObject(new()
        {
            ["entryRva"] = u32, ["eax"] = u32, ["edx"] = u32, ["esp"] = u32,
            ["insnCount"] = nonnegative, ["memOps"] = nonnegative, ["stopReason"] = text
        }, "entryRva", "eax", "edx", "esp", "insnCount", "memOps", "stopReason");
        var readback = EmuObject(new()
        {
            ["index"] = EmuNumber(0, 3), ["length"] = EmuNumber(1, CoEmuContract.MaxReadbackBytes),
            ["hex"] = EmuHex(2, 2 * CoEmuContract.MaxReadbackBytes),
            ["sha256"] = new { type = "string", pattern = "^[0-9a-f]{64}$" }
        }, "index", "length", "hex", "sha256");
        var properties = new Dictionary<string, object>
        {
            ["schemaVersion"] = new { @const = 1 }, ["mode"] = new { @const = EmuTool },
            ["isolationMode"] = new { @const = "appcontainer-zero-cap" }, ["ok"] = new { type = "boolean" },
            ["code"] = text, ["stopReason"] = text, ["stopDetail"] = text, ["elapsedMs"] = nonnegative,
            ["insnCount"] = nonnegative, ["memOps"] = nonnegative, ["allowMemoryCrt"] = new { type = "boolean" },
            ["target"] = target, ["effectiveLimits"] = limits, ["calls"] = EmuArray(call, 0, 3),
            ["readbacks"] = EmuArray(readback, 0, 4), ["warnings"] = new { type = "array", items = text }
        };
        var report = EmuObject(properties, properties.Keys.ToArray());
        report["type"] = new[] { "object", "null" };
        return report;
    }

    private static bool HasEmuNull(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasEmuNull(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasEmuNull),
        _ => false
    };
}
