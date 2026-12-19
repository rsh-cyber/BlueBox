using System.IO;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCComposePlanTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-085 PIMG keeps declaration order, resource spans and root-to-leaf chain", () =>
        {
            var file = Fixture();
            using var stream = new MemoryStream(file, writable: false) { Position = 13 };
            var container = PsbPimgComposition.Read(stream);
            Require(stream.Position == 13 && container is { Width: 2, Height: 2, Layers.Length: 4, Plans.Length: 4 } &&
                container.Layers[0] is { LayerId: 10, Name: "base", Opacity: 255, Visible: true,
                    DiffId: null, Resource: { Index: 0, Format: "PNG" } } &&
                container.Layers[1] is { Order: 1, LayerId: 11, DiffId: 10, Left: 1, Top: 0, GroupLayerId: 20,
                    Width: 1, Height: 1, Visible: true, Opacity: 128, LayerType: 0, Resource: { Index: 1, Format: "TLG" } } &&
                container.Layers[2] is { DiffId: 11, Left: 0, Top: 1, Resource: { Index: 2, Format: "TLG" } } &&
                container.Layers[3] is { DiffId: 12, Opacity: 0 } &&
                container.Plans.All(p => p.Error == null && !p.AmbiguousName) &&
                container.Select("DETAIL").Stack.Select(l => l.LayerId).SequenceEqual([10, 11, 12]),
                "Layer order, offset, opacity or dependency chain lost.");
            byte[][] raw = Chunks("valid");
            foreach (var layer in container.Layers)
            {
                var resource = layer.Resource!;
                Require(file.AsSpan((int)resource.Offset, resource.Length).SequenceEqual(raw[resource.Index]),
                    "Wrong chunk boundaries.");
            }
            DataJson.Save(Path.Combine(root, "synthetic-pimg.json"), container);
        });

        test("TASK-085 PIMG retains actual field keys and requires a declared base for a local layer", () =>
        {
            var model = Parse("csv-stack");
            var patch = model.Select("face");
            Require(patch is { Error: "partial-layer-without-base", Stack.Length: 0, Target.DiffId: null } &&
                patch.Target.FieldKeys.ToHashSet(StringComparer.Ordinal).SetEquals([
                    "layer_id", "name", "left", "top", "width", "height", "group_layer_id", "layer_type",
                    "opacity", "type", "visible", "custom_note" ]) &&
                model.Plans.Count(p => p.Error == "partial-layer-without-base") == 3 &&
                model.Select("base").Error == null && Parse("valid").Select("face").Target.FieldKeys.Contains("diff_id"),
                "Lost a declared PSB field, invented a dependency or published a partial layer.");
            var chain = model.ResolveStack("event", ["BASE", "face", "detail"]);
            Require(chain is { CatalogTag: "event", Target.LayerId: 12, Error: null } &&
                chain.Stack.Select(l => l.LayerId).SequenceEqual([10, 11, 12]) &&
                model.Select("face").Error == "partial-layer-without-base",
                "Catalog order changed or overwrote the native plan.");
            var native = Parse("valid").ResolveStack("legacy", ["detail"]);
            Require(native.Stack.Select(l => l.LayerId).SequenceEqual([10, 11, 12]),
                "Single-name catalog target lost its native diff_id chain.");
            DataJson.Save(Path.Combine(root, "ordered-pimg.json"), new { model.Layers, chain, patch.Error });
        });
        test("TASK-085 explicit stacks reject orphan patches, missing, ambiguous, invalid and contradictory layers", () =>
        {
            var model = Parse("csv-stack");
            Reject(model, ["face"], "partial-layer-without-base");
            Reject(model, ["face", "base"], "partial-layer-without-base");
            Reject(model, ["base", "absent"], "missing-layer");
            Reject(model, ["base", "face", "FACE"], "conflicting-layer-stack");
            Reject(Parse("valid"), ["base", "detail"], "conflicting-layer-stack");
            Reject(Parse("duplicate"), ["base", "face"], "ambiguous-layer");
            Reject(Parse("missing-resource"), ["base", "face"], "missing-resource");
            Reject(Parse("unsupported-blend"), ["base", "face"], "unsupported-layer-type");
            Reject(Parse("cyclic-diff"), ["base", "face"], "cyclic-diff");
            Reject(Parse("metadata"), ["base", "face"], "partial-layer-without-base");

            static void Reject(PimgContainer container, string[] names, string expected)
            {
                try { _ = container.ResolveStack("event", names); }
                catch (InvalidDataException e) when (e.Message == expected) { return; }
                throw new InvalidDataException("Missing stack diagnostic " + expected);
            }
        });

        test("TASK-085 PIMG retains folder metadata without creating a pixel target or shadowing a child", () =>
        {
            var grouped = Parse("grouped");
            Require(grouped is { Layers.Length: 5, Plans.Length: 4 } &&
                grouped.Layers[0] is { LayerId: 20, LayerType: 2, Resource: null } &&
                grouped.Plans.All(p => p.Error == null && !p.AmbiguousName && p.Target.Type == "13") &&
                grouped.Select("face").Target is { LayerId: 11, GroupLayerId: 20, Order: 2 } &&
                grouped.Select("detail").Stack.Select(l => l.LayerId).SequenceEqual([10, 11, 12]),
                "Folder changed the target list or dependency chain.");
            try { grouped.Select(null, 20); throw new InvalidOperationException("Selected a folder."); }
            catch (InvalidDataException e) when (e.Message == "missing-layer") { }
            var child = grouped.Select("face").Target;
            var invalid = PsbPimgComposition.Plan(2, 2, [grouped.Layers[0], child with { DiffId = 20 }], default);
            Require(invalid.Plans.Single().Error == "missing-base", "Folder used as a pixel base.");
        });
        test("TASK-085 PIMG rejects unsupported blend types and missing normal resources inside a folder", () =>
        {
            var grouped = Parse("grouped");
            var face = grouped.Layers.Single(l => l.LayerId == 11);
            foreach (string type in new[] { "3", "4", "5", "8", "14", "unknown" })
                Check(face with { Type = type }, "unsupported-layer-type");
            Check(face with { Resource = null }, "missing-resource");
            Check(face with { LayerType = 2 }, "unsupported-layer-type");
            Check(face with { Blend = "multiply" }, "unsupported-layer-type");

            void Check(PimgLayer layer, string error)
            {
                var changed = grouped.Layers.Select(l => l.LayerId == 11 ? layer : l).ToArray();
                var parsed = PsbPimgComposition.Plan(2, 2, changed, default);
                Require(parsed.Select(null, 11).Error == error && parsed.Select(null, 12).Error == error,
                    $"Type {layer.Type} lost {error}.");
            }
        });

        test("TASK-085 PIMG duplicate names require exact numeric IDs; duplicate IDs never bind implicitly", () =>
        {
            var duplicate = Parse("duplicate");
            Require(duplicate.Plans.Count(p => p.AmbiguousName) == 2 &&
                duplicate.Select("face", 12).Target.LayerId == 12, "Duplicate names were not marked or addressable.");
            try { duplicate.Select("face"); throw new InvalidOperationException("Selected an ambiguous name."); }
            catch (InvalidDataException e) when (e.Message == "ambiguous-layer") { }
            var duplicateId = Parse("duplicate-id");
            Require(duplicateId.Plans[1].Error == "ambiguous-layer" && duplicateId.Plans[2].Error == "ambiguous-layer",
                "Duplicate IDs must not silently overwrite.");
        });

        foreach (var (variant, error) in new (string, string)[]
        {
            ("missing-base", "missing-base"), ("cyclic-diff", "cyclic-diff"), ("self", "cyclic-diff"),
            ("missing-resource", "missing-resource"), ("bad-offset", "missing-resource"), ("bad-magic", "missing-resource"),
            ("invalid-geometry", "invalid-geometry"), ("oversize", "invalid-geometry"), ("offscreen", "invalid-geometry"),
            ("unsupported-layer-type", "unsupported-layer-type"), ("unsupported-blend", "unsupported-layer-type")
        })
        {
            test($"TASK-085 PIMG {variant} rejects incomplete stacks", () =>
            {
                var parsed = Parse(variant);
                Require(parsed.Plans[1].Error == error && parsed.Plans[2].Error == error &&
                    parsed.Plans[2].Stack.Length == 0, $"Missing {error} on dependent plans.");
            });
        }
        test("TASK-085 PIMG signed clipping, visibility, clamped opacity and magic outrank the resource suffix", () =>
        {
            var parsed = Parse("metadata");
            Require(parsed.Layers[0] is { Left: -1, Visible: false, Opacity: 255, Resource: { Format: "PNG", Name: "10.bmp" } } &&
                parsed.Plans[0].Error == null && parsed.Layers[1].Opacity == 0, "Metadata or clipping semantics changed.");
        });

        static PimgContainer Parse(string variant)
        {
            using var stream = new MemoryStream(Fixture(variant), writable: false);
            return PsbPimgComposition.Read(stream);
        }
    }

    private static byte[] Blob(Action<BinaryWriter> write)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8);
        write(writer);
        return bytes.ToArray();
    }

    private static byte[][] Chunks(string variant)
    {
        // A literal TLG5 B-G/G/R-G triplet produces a pure green pixel.
        var green = Blob(w =>
        {
            w.Write("TLG5.0\0raw\x1a"u8);
            w.Write((byte)3);
            w.Write(1); w.Write(1); w.Write(1); w.Write(18);
            foreach (byte channel in new byte[] { 1, 255, 1 })
            {
                w.Write((byte)1); w.Write(1); w.Write(channel);
            }
        });
        // One grayscale TLG6 tile, filter 0, a zero run of length one (bits 0,1).
        var black = Blob(w =>
        {
            w.Write("TLG6.0\0raw\x1a"u8);
            w.Write(1); w.Write(1); w.Write(1); w.Write(2);
            w.Write(2); w.Write((ushort)0);
            w.Write(2); w.Write((byte)2);
        });
        byte[] red = [0, 0, 255, variant switch { "empty" => 0, "opaque" or "ps-normal" => 64, _ => 255 }];
        return
        [
            PgdPng.Encode(new() { Width = 2, Height = 2, Bgra = [.. red, .. red, .. red, .. red] }),
            variant == "corrupt" ? green[..^1] : variant == "bad-magic" ? [1, 2, 3] : green,
            black,
            PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [255, 255, 255, 255] })
        ];
    }

    // Tiny PSB v3 writer for real offset/name/string/resource paths, independent of the production reader.
    internal static byte[] Fixture(string variant = "valid")
    {
        var keys = new List<string>();
        var labels = new List<string>();
        var chunks = Chunks(variant);
        static byte[] Number(int n) => n is >= -128 and <= 127
            ? [(byte)5, unchecked((byte)n)] : Blob(w => { w.Write((byte)8); w.Write(n); });
        byte[] Text(string label)
        {
            labels.Add(label);
            return [0x15, (byte)(labels.Count - 1)];
        }
        static void Table(BinaryWriter writer, int[] values)
        {
            writer.Write((byte)0x10); writer.Write(values.Length); writer.Write((byte)0x10);
            foreach (int number in values) writer.Write(number);
        }
        static int[] Offsets(byte[][] items)
        {
            int offset = 0;
            var result = new int[items.Length];
            for (int i = 0; i < items.Length; i++) { result[i] = offset; offset += items[i].Length; }
            return result;
        }
        static byte[] ArrayObject(int[]? ids, params byte[][] values) => Blob(w =>
        {
            w.Write((byte)(ids == null ? 0x20 : 0x21));
            if (ids != null) Table(w, ids);
            Table(w, Offsets(values));
            foreach (var item in values) w.Write(item);
        });
        byte[] Object(Dictionary<string, byte[]> fields)
        {
            foreach (var key in fields.Keys)
                if (!keys.Contains(key)) keys.Add(key);
            return ArrayObject(fields.Keys.Select(key => keys.IndexOf(key)).ToArray(), fields.Values.ToArray());
        }
        byte[] Layer(int id, string name, int? parent, int x, int y)
        {
            var fields = new Dictionary<string, byte[]>
            {
                ["layer_id"] = Number(id == 12 && variant == "duplicate-id" ? 11 : id),
                ["name"] = Text(name), ["left"] = Number(x), ["top"] = Number(y),
                ["width"] = Number(id == 10 ? 2 : 1), ["height"] = Number(id == 10 ? 2 : 1)
            };
            if (parent != null && variant != "csv-stack") fields["diff_id"] = Number(parent.Value);
            if (id == 11)
            {
                fields["group_layer_id"] = Number(20);
                fields["layer_type"] = Number(variant == "unsupported-layer-type" ? 99 : 0);
                fields["opacity"] = Number(variant == "metadata" ? -5 : 128);
                fields["type"] = Number(0);
                fields["visible"] = [3];
                if (variant == "csv-stack") fields["custom_note"] = Text("metadata");
                if (variant == "unsupported-blend") fields["blend_mode"] = Text("multiply");
            }
            if (id == 10 && variant == "metadata")
            {
                fields["visible"] = [2];
                fields["opacity"] = Number(350);
            }
            if (id == 13) fields["opacity"] = Number(0);
            if (variant == "grouped") fields["type"] = Number(13);
            if (id == 10 && variant is "opaque" or "ps-normal")
            {
                fields["type"] = Number(variant == "opaque" ? 1 : 13);
                fields["opacity"] = Number(128);
            }
            return Object(fields);
        }

        int parent = variant switch { "cyclic-diff" => 12, "self" => 11, "missing-base" => 9, _ => 10 };
        var layers = new List<byte[]>();
        if (variant == "grouped")
            layers.Add(Object(new() { ["layer_id"] = Number(20), ["layer_type"] = Number(2), ["name"] = Text("face") }));
        layers.Add(Layer(10, "base", null, variant == "metadata" ? -1 : 0, 0));
        layers.Add(Layer(11, "face", parent, variant == "offscreen" ? int.MaxValue : 1, 0));
        layers.Add(Layer(12, variant == "duplicate" ? "face" : "detail", 11, 0, 1));
        layers.Add(Layer(13, "off", 12, 1, 1));
        if (variant == "patch-extra")
            for (int i = 0; i < 12; ++i)
                layers.Add(Layer(14 + i, "M" + (char)('a' + i), null, i % 2, i / 2 % 2));
        var root = new Dictionary<string, byte[]>
        {
            ["width"] = Number(variant == "invalid-geometry" ? -1 : variant == "oversize" ? 8000 : 2),
            ["height"] = Number(variant == "oversize" ? 4001 : 2),
            ["layers"] = ArrayObject(null, layers.ToArray()),
            ["13.png"] = [0x19, 3], ["12.tlg"] = [0x19, 2],
            [variant == "metadata" ? "10.bmp" : "10.png"] = [0x19, 0]
        };
        if (variant != "missing-resource") root["11.tlg"] = [0x19, 1];
        if (variant == "patch-extra")
            for (int i = 0; i < 12; ++i) root[$"{14 + i}.png"] = [0x19, 3];
        if (variant == "motion") root["id"] = Text("motion");
        if (variant == "non-image") root.Remove("layers");
        var content = Object(root);

        return Blob(w =>
        {
            w.Write(new byte[44]);
            int Here() => (int)w.BaseStream.Position;
            int names = Here();
            WriteTrie(keys, w);
            int objects = Here();
            w.Write(content);
            var strings = labels.Select(label => Encoding.UTF8.GetBytes(label + '\0')).ToArray();
            int stringOffsets = Here();
            Table(w, Offsets(strings));
            int text = Here();
            foreach (var label in strings) w.Write(label);
            int positions = Here();
            var offsets = Offsets(chunks);
            if (variant == "bad-offset") offsets[1] = int.MaxValue;
            Table(w, offsets);
            int lengths = Here();
            Table(w, chunks.Select(c => c.Length).ToArray());
            int payload = Here();
            foreach (var chunk in chunks) w.Write(chunk);
            w.BaseStream.Position = 0;
            w.Write("PSB\0"u8); w.Write(3);
            foreach (int pointer in new[] { 44, names, stringOffsets, text, positions, lengths, payload, objects })
                w.Write(pointer);
            w.Write(MappedPayload.Adler(((MemoryStream)w.BaseStream).GetBuffer().AsSpan(8, 32)));
        });

        static void WriteTrie(List<string> keys, BinaryWriter w)
        {
            var outgoing = new List<Dictionary<byte, int>> { new() };
            var terminals = new List<int>();
            foreach (string key in keys)
            {
                int node = 0;
                foreach (byte b in Encoding.UTF8.GetBytes(key + '\0'))
                {
                    if (!outgoing[node].TryGetValue(b, out int child))
                    {
                        child = outgoing.Count;
                        outgoing[node][b] = child;
                        outgoing.Add(new());
                    }
                    node = child;
                }
                terminals.Add(node);
            }
            var positions = new int[outgoing.Count];
            var parents = new int[256 + outgoing.Count];
            var bases = new int[parents.Length];
            for (int node = 0; node < outgoing.Count; node++)
            {
                if (outgoing[node].Count == 0) continue;
                int start = 1;
                while (outgoing[node].Keys.Any(b => parents[start + b] != 0)) start++;
                bases[positions[node]] = start;
                foreach (var (b, child) in outgoing[node])
                {
                    positions[child] = start + b;
                    parents[positions[child]] = positions[node] + 1;
                }
            }
            Table(w, bases);
            Table(w, parents.Select(n => Math.Max(0, n - 1)).ToArray());
            Table(w, terminals.Select(node => positions[node]).ToArray());
        }
    }
}
