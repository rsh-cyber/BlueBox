using System.Globalization;

namespace BlueBox.Core;

internal sealed record PimgResource(int Index, long Offset, int Length, string Format, string Name);

internal sealed record PimgLayer(int Order, int LayerId, string Name, int? DiffId, int? GroupLayerId,
    int Left, int Top, int Width, int Height, int Opacity, bool Visible, int LayerType, string Blend,
    PimgResource? Resource)
{
    // Keep the original 'type' field even when the file also declares a distinct blend mode.
    public string Type { get; init; } = "";
    public string[] FieldKeys { get; init; } = [];
    internal bool IsFolder => LayerType == 2 && Resource == null;
    internal bool IsPartial(int width, int height) => Width < width || Height < height;
    internal bool CoversCanvas(int width, int height) => Left <= 0 && Top <= 0 &&
        (long)Left + Width >= width && (long)Top + Height >= height;
}

internal sealed record PimgPlan(PimgLayer Target, PimgLayer[] Stack, string? Error, bool AmbiguousName = false)
{
    public string? CatalogTag { get; init; }
    internal bool ExplicitStack { get; init; }
}

internal sealed record PimgContainer(int Width, int Height, PimgLayer[] Layers, PimgPlan[] Plans)
{
    // Resolve all catalog rows against the original pixel targets in linear time.
    private readonly Dictionary<string, PimgPlan?> byName = Index(Plans);

    private static Dictionary<string, PimgPlan?> Index(PimgPlan[] plans)
    {
        var index = new Dictionary<string, PimgPlan?>(StringComparer.OrdinalIgnoreCase);
        foreach (var plan in plans)
            if (!index.TryAdd(plan.Target.Name, plan)) index[plan.Target.Name] = null;
        return index;
    }

    internal PimgPlan ResolveStack(string tag, string[] layerNames)
    {
        if (string.IsNullOrWhiteSpace(tag) || layerNames.Length == 0) throw new InvalidDataException("missing-layer");
        if (layerNames.Length > 32768) throw new InvalidDataException("diff-plan-limit");
        var stack = new PimgLayer[layerNames.Length];
        var seen = new HashSet<int>();
        for (int i = 0; i < layerNames.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(layerNames[i]) || !byName.TryGetValue(layerNames[i], out var plan))
                throw new InvalidDataException("missing-layer");
            if (plan == null || plan.AmbiguousName) throw new InvalidDataException("ambiguous-layer");
            // A CSV may supply the missing base of an otherwise valid patch, never override a damaged layer.
            if (plan.Error is { } error && (i == 0 || error != "partial-layer-without-base"))
                throw new InvalidDataException(error);
            if (layerNames.Length == 1) return plan with { CatalogTag = tag }; // Retain the native diff_id chain.
            var layer = plan.Target;
            if (i == 0 && (!layer.CoversCanvas(Width, Height) || layer.Opacity == 0))
                throw new InvalidDataException("partial-layer-without-base");
            if (!seen.Add(layer.LayerId) ||
                layer.DiffId is int parent && (i == 0 || stack[i - 1].LayerId != parent))
                throw new InvalidDataException("conflicting-layer-stack");
            stack[i] = layer;
        }
        return new(stack[^1], stack, null) { CatalogTag = tag, ExplicitStack = true };
    }

    internal PimgPlan Select(string? name, int? layerId = null)
    {
        var matches = Plans.Where(p => (name == null || p.Target.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
            (layerId == null || p.Target.LayerId == layerId)).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidDataException("missing-layer"),
            _ => throw new InvalidDataException("ambiguous-layer")
        };
    }
}

internal static class PsbPimgComposition
{
    internal static PimgContainer Read(Stream stream, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanSeek) throw new InvalidDataException("missing-resource");
        long position = stream.Position;
        try { return PsbResources.ReadPimg(stream, token); }
        finally { stream.Position = position; }
    }

    internal static PimgContainer Plan(int width, int height, PimgLayer[] layers, CancellationToken token)
    {
        static bool Dimensions(int w, int h) => w is > 0 and <= 32768 && h is > 0 and <= 32768 &&
            (long)w * h <= PgdDecoder.MaxPixels;
        string? Validate(PimgLayer layer)
        {
            // Kirikiri type 13 (ltPsNormal) uses source-over. Type 1 (ltOpaque) ignores per-pixel alpha.
            if (layer.LayerType != 0 || layer.Type.ToLowerInvariant() is not ("" or "0" or "normal" or "alpha" or "1" or "2" or "13") ||
                layer.Blend.ToLowerInvariant() is not ("" or "0" or "normal" or "alpha" or "source-over"))
                return "unsupported-layer-type";
            // A layer may straddle the edge of the canvas. Require a nonempty intersection.
            if (!Dimensions(width, height) || !Dimensions(layer.Width, layer.Height) ||
                layer.Left >= width || layer.Top >= height ||
                (long)layer.Left + layer.Width <= 0 || (long)layer.Top + layer.Height <= 0)
                return "invalid-geometry";
            return layer.Resource == null ? "missing-resource" : null;
        }

        // Keep folders in Layers for group_layer_id and declaration order, never as targets or diff bases.
        var targets = layers.Where(layer => !layer.IsFolder).ToArray();
        var byId = new Dictionary<int, PimgLayer?>();
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in targets)
        {
            token.ThrowIfCancellationRequested();
            if (!byId.TryAdd(layer.LayerId, layer)) byId[layer.LayerId] = null;
            names[layer.Name] = names.GetValueOrDefault(layer.Name) + 1;
        }

        var plans = new PimgPlan[targets.Length];
        var chain = new List<PimgLayer>();
        var seen = new HashSet<int>();
        // Avoid recursion and bound the aggregate materialized dependency stacks, even on hostile graphs.
        int visitsLeft = 1_048_576;
        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            var current = target;
            chain.Clear();
            seen.Clear();
            string? error = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (--visitsLeft < 0) throw new InvalidDataException("diff-plan-limit");
                if (!seen.Add(current.LayerId)) { error = "cyclic-diff"; break; }
                if (byId[current.LayerId] == null) { error = "ambiguous-layer"; break; }
                chain.Add(current);
                if (current.DiffId is not { } parentId) break;
                if (!byId.TryGetValue(parentId, out var parent)) { error = "missing-base"; break; }
                if (parent == null) { error = "ambiguous-layer"; break; }
                current = parent;
            }
            chain.Reverse();
            if (error == null)
                foreach (var part in chain)
                    if ((error = Validate(part)) != null) break;
            if (error == null && chain[0].IsPartial(width, height))
                error = "partial-layer-without-base";

            // Name ambiguity is separate from validity when a unique numeric ID is selected.
            plans[i] = new(target, error == null ? chain.ToArray() : [], error, names[target.Name] > 1);
        }
        return new(width, height, layers, plans);
    }
}

internal static partial class PsbScenario
{
    private sealed partial class Reader
    {
        internal PimgContainer ReadPimg(Stream input, int version)
        {
            var root = ResourceFields(input.Length, version);
            if (!root.TryGetValue("layers", out int at) || root.ContainsKey("scenes") ||
                root.TryGetValue("id", out int modelId) && StringAt(modelId) == "motion")
                throw new InvalidDataException("not-pimg");
            if (data[at] != 0x20) throw Bad("PIMG 图层类型无效。");
            var members = Members(at);
            if (members.Length is 0 or > 32768) throw Bad("PIMG 图层数无效。");

            // Preserve layer declaration order, even when the PSB root or resource table is sorted differently.
            var slots = new Dictionary<int, PimgResource?>();
            foreach (var (name, location) in root)
            {
                token.ThrowIfCancellationRequested();
                int dot = name.LastIndexOf('.');
                if (dot <= 0 || name[dot..].ToLowerInvariant() is not (".tlg" or ".png" or ".webp" or ".bmp") ||
                    !int.TryParse(name.AsSpan(0, dot), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    continue;
                if (!slots.TryAdd(id, null)) { slots[id] = null; continue; }
                slots[id] = PimgChunk(input, name, location);
            }

            var layers = new PimgLayer[members.Length];
            for (int i = 0; i < members.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var fields = Fields(members[i]);
                // Account for repeated long keys before the layer metadata can be written to a manifest.
                foreach (string field in fields.Keys) Spend(field.Length);
                int id = PimgNumber(fields, "layer_id") ?? throw Bad("图层缺少 layer_id。");
                string label = PimgText(fields, "name");
                if (label.Length == 0) label = id.ToString(CultureInfo.InvariantCulture);
                string type = PimgText(fields, "type");
                string blend = PimgText(fields, "blend_mode");
                if (blend.Length == 0) blend = PimgText(fields, "blend");
                int layerType = PimgNumber(fields, "layer_type") ?? 0;
                layers[i] = new(i, id, label, PimgNumber(fields, "diff_id"), PimgNumber(fields, "group_layer_id"),
                    PimgNumber(fields, "left") ?? 0, PimgNumber(fields, "top") ?? 0,
                    PimgNumber(fields, "width") ?? 0, PimgNumber(fields, "height") ?? 0,
                    Math.Clamp(PimgNumber(fields, "opacity") ?? 255, 0, 255),
                    PimgNumber(fields, "visible") != 0, layerType, blend, slots.GetValueOrDefault(id))
                    { Type = type, FieldKeys = fields.Keys.ToArray() };
            }
            return PsbPimgComposition.Plan(PimgNumber(root, "width") ?? 0, PimgNumber(root, "height") ?? 0, layers, token);
        }

        private PimgResource? PimgChunk(Stream input, string name, int location)
        {
            try
            {
                if (Chunk(location, out int index) is not { } chunk) return null;
                input.Position = chunk.Offset;
                Span<byte> prefix = stackalloc byte[Math.Min(16, chunk.Length)];
                input.ReadExactly(prefix);
                string? format = TlgImage.HasSignature(prefix) ? "TLG" :
                    prefix is [137, 80, 78, 71, 13, 10, 26, 10, ..] ? "PNG" :
                    prefix.StartsWith("RIFF"u8) && prefix.Length >= 12 && prefix[8..].StartsWith("WEBP"u8) ? "WEBP" :
                    prefix.StartsWith("BM"u8) ? "BMP" : null;
                return format != null ? new(index, chunk.Offset, chunk.Length, format, name) : null;
            }
            catch (InvalidDataException) { return null; } // Keep the sibling layers and report this slot independently.
        }

        private string PimgText(Dictionary<string, int> fields, string key)
        {
            if (!fields.TryGetValue(key, out int at) || data[at] is 0 or 1) return "";
            string text = StringAt(at) ?? PimgNumber(fields, key)?.ToString(CultureInfo.InvariantCulture) ?? "";
            return text.Length <= 512 ? text : throw Bad("图层文字字段过长。");
        }

        private int? PimgNumber(Dictionary<string, int> fields, string key)
        {
            if (!fields.TryGetValue(key, out int at) || data[at] is 0 or 1) return null;
            int tag = data[at];
            if (tag is 2 or 3) return tag - 2;
            if (StringAt(at) is { } text)
            {
                if (text.Length == 0) return null;
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) return number;
                if (bool.TryParse(text, out bool visible)) return visible ? 1 : 0;
                throw Bad("图层字段不是整数。");
            }
            if (tag is not (>= 5 and <= 12)) return Metric(at);
            // PSB object integers are signed, unlike packed table offsets. In particular a negative
            // one-byte left/top is not a large positive coordinate.
            int width = tag - 4;
            if (objectEnd - at - 1 < width) throw Bad("图层字段越界。");
            long value = (sbyte)data[at + width];
            for (int i = width - 1; i > 0; i--) value = (value << 8) | data[at + i];
            if (value is < int.MinValue or > int.MaxValue) throw Bad("图层字段超出整数范围。");
            return (int)value;
        }
    }
}
