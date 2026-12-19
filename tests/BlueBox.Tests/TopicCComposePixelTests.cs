using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCComposePixelTests
{
    private const string Lossless =
        "UklGRm4AAABXRUJQVlA4TGEAAAAvA4AAEFegpI0kaOHAlXPwpJ+QV5aaSFIYpLwohCIHCZQ5lGoCAE2wkxBE4CSATPtn4TQQwcxHI5mTzJotREDB/t8bLJf2R4etI2SDa4yhPw2yAJNrEiPoDC6W2CP6H8F3AA==";

    internal static void Run(string root, Action<string, Action> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "pimg-pixels")).FullName;
        test("TASK-085 PNG, TLG5 and TLG6 base and every diff reopen as the expected straight BGRA", () =>
        {
            byte[] bytes = TopicCComposePlanTests.Fixture();
            string sourceHash = Digest(bytes);
            using var stream = new MemoryStream(bytes, false);
            var container = PsbPimgComposition.Read(stream);
            var proofs = new List<PimgProof>();
            foreach (var plan in container.Plans)
            {
                var rendered = PsbPimgComposer.Render(stream, container, plan);
                string path = Path.Combine(folder, plan.Target.LayerId + ".png");
                File.WriteAllBytes(path, rendered.Png);
                var proof = PsbPimgComposer.Reopen(path, 2, 2);
                proofs.Add(proof);
                byte[] expected = [0,0,255,255, 0,0,255,255, 0,0,255,255, 0,0,255,255];
                if (plan.Target.LayerId >= 11) { expected[5] = 128; expected[6] = 127; }
                if (plan.Target.LayerId >= 12) expected[10] = 0;
                Require(proof is { Width: 2, Height: 2, NonTransparentPixels: 4, OpaquePixels: 4 } &&
                    proof.Bytes == rendered.Png.Length && proof.FileSha256 == Digest(rendered.Png) &&
                    proof.PixelSha256 == Digest(expected) && proof.PixelSha256 == rendered.PixelSha256 &&
                    PsbPimgRaster.Png(File.ReadAllBytes(path), default).Bgra.SequenceEqual(expected),
                    $"Unexpected image proof on {plan.Target.LayerId}.");
            }
            Require(proofs.Count == 4 && proofs.Select(p => p.PixelSha256).Distinct().Count() == 3 &&
                proofs[2].PixelSha256 == proofs[3].PixelSha256 && Digest(bytes) == sourceHash,
                "Layer suppression, differences or source immutability failed.");
            DataJson.Save(Path.Combine(root, "pixel-proofs.json"), proofs);
        });
        test("TASK-085 ordered CSV layers render a full base before local patches and reject floating blocks", () =>
        {
            using var stream = new MemoryStream(TopicCComposePlanTests.Fixture("csv-stack"), false);
            var model = PsbPimgComposition.Read(stream);
            var patch = model.Select("face");
            Reject("partial-layer-without-base", () => PsbPimgComposer.Render(stream, model, patch));
            Reject("partial-layer-without-base", () => PsbPimgComposer.Render(stream, model,
                new(patch.Target, [patch.Target], null)));
            var plan = model.ResolveStack("event", ["base", "face", "detail"]);
            var rendered = PsbPimgComposer.Render(stream, model, plan);
            byte[] expected = [0,0,255,255, 0,128,127,255, 0,0,0,255, 0,0,255,255];
            string path = Path.Combine(folder, "ordered-event.png");
            File.WriteAllBytes(path, rendered.Png);
            var proof = PsbPimgComposer.Reopen(path, 2, 2);
            Require(proof is { OpaquePixels: 4, NonTransparentPixels: 4 } && proof.PixelSha256 == Digest(expected) &&
                PsbPimgRaster.Png(File.ReadAllBytes(path), default).Bgra.SequenceEqual(expected),
                "An explicit CSV layer stack lost base pixels or composited in the wrong order.");

            using var empty = new MemoryStream(TopicCComposePlanTests.Fixture("empty"), false);
            var transparentBase = PsbPimgComposition.Read(empty);
            Reject("partial-layer-without-base", () => PsbPimgComposer.Render(empty, transparentBase,
                transparentBase.ResolveStack("empty", ["base", "face"])));
        });
        foreach (var (variant, type, alpha) in new[] { ("ps-normal", "13", (byte)32), ("opaque", "1", (byte)128) })
        {
            test($"TASK-085 PIMG type {type} applies the expected source alpha and layer opacity", () =>
            {
                using var stream = new MemoryStream(TopicCComposePlanTests.Fixture(variant), false);
                var container = PsbPimgComposition.Read(stream);
                var plan = container.Select("base");
                Require(plan.Error == null && plan.Target.Type == type, "Unsupported Kirikiri type.");
                var rendered = PsbPimgComposer.Render(stream, container, plan);
                string path = Path.Combine(folder, variant + ".png");
                File.WriteAllBytes(path, rendered.Png);
                var proof = PsbPimgComposer.Reopen(path, 2, 2);
                byte[] expected = [0,0,255,alpha, 0,0,255,alpha, 0,0,255,alpha, 0,0,255,alpha];
                Require(proof.PixelSha256 == Digest(expected) &&
                    PsbPimgRaster.Png(File.ReadAllBytes(path), default).Bgra.SequenceEqual(expected),
                    "Source alpha 64 and layer opacity 128 were combined incorrectly.");
            });
        }
        test("TASK-085 clipped source, straight alpha over translucent destination, and dimension guards", () =>
        {
            using var stream = new MemoryStream();
            var background = Add(1, 0, [100, 0, 0, 128]);
            var foreground = Add(2, -1, [50, 50, 50, 255, 0, 0, 200, 128]);
            var canvas = new PimgContainer(1, 1, [background, foreground], []);
            var plan = new PimgPlan(foreground, [background, foreground], null);
            var result = PsbPimgComposer.Render(stream, canvas, plan);
            byte[] expected = [33, 0, 134, 192];
            Require(result.PixelSha256 == Digest(expected), "Source-over or left crop changed.");
            Reject("invalid-geometry", () => PsbPimgComposer.Render(stream, canvas, plan with
                { Stack = [background with { Width = 2 }] }));
            Reject("missing-resource", () => PsbPimgComposer.Render(stream, canvas, plan with
                { Stack = [background with { Resource = background.Resource! with { Offset = stream.Length } }] }));

            PimgLayer Add(int id, int x, byte[] data)
            {
                int width = data.Length / 4;
                byte[] png = PgdPng.Encode(new() { Width = width, Height = 1, Bgra = data });
                var resource = new PimgResource(id, stream.Position, png.Length, "PNG", id + ".png");
                stream.Write(png);
                return new(id, id, "layer", null, null, x, 0, width, 1, 255, true, 0, "", resource);
            }
        });
        test("TASK-085 transparent canvas, damaged layer and altered PNG fail without an image proof", () =>
        {
            using var empty = new MemoryStream(TopicCComposePlanTests.Fixture("empty"), false);
            var transparent = PsbPimgComposition.Read(empty);
            Reject("empty-canvas", () => PsbPimgComposer.Render(empty, transparent, transparent.Plans[0]));
            using var bad = new MemoryStream(TopicCComposePlanTests.Fixture("corrupt"), false);
            var broken = PsbPimgComposition.Read(bad);
            Reject("decode-failed", () => PsbPimgComposer.Render(bad, broken, broken.Plans[1]));
            string path = Path.Combine(folder, "invalid.png");
            var png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [0, 0, 0, 0] });
            File.WriteAllBytes(path, png);
            Reject("empty-canvas", () => PsbPimgComposer.Reopen(path, 1, 1));
            Reject("invalid-geometry", () => PsbPimgComposer.Reopen(path, 2, 1));
            png[^1] ^= 1;
            File.WriteAllBytes(path, png);
            Reject("decode-failed", () => PsbPimgComposer.Reopen(path, 1, 1));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            try
            {
                _ = PsbPimgComposer.Render(empty, transparent, transparent.Plans[0], cts.Token);
                throw new InvalidOperationException("Cancellation not honored.");
            }
            catch (OperationCanceledException) { }
        });
        test("TASK-085 managed BMP top-down, bottom-up, padding and alpha decoding", () =>
        {
            foreach (int bits in new[] { 24, 32 })
            foreach (int height in new[] { 2, -2 })
            {
                using var bytes = new MemoryStream();
                using var writer = new BinaryWriter(bytes);
                writer.Write("BM"u8); writer.Write(62); writer.Write(0); writer.Write(54);
                writer.Write(40); writer.Write(1); writer.Write(height); writer.Write((ushort)1); writer.Write((ushort)bits);
                writer.Write(new byte[24]);
                writer.Write(new byte[] { 1, 2, 3, 128, 4, 5, 6, 99 });
                var bmp = PsbPimgRaster.Bitmap(bytes.ToArray(), default);
                byte alpha1 = bits == 24 ? (byte)255 : (byte)128, alpha2 = bits == 24 ? (byte)255 : (byte)99;
                byte[] expected = height > 0 ? [4, 5, 6, alpha2, 1, 2, 3, alpha1] : [1, 2, 3, alpha1, 4, 5, 6, alpha2];
                Require(bmp.Bgra.SequenceEqual(expected), "DIB row direction or alpha lost.");
            }
        });
        test("TASK-085 static lossless VP8L uses managed pixels with transparent and translucent samples", () =>
        {
            var bytes = Convert.FromBase64String(Lossless);
            var image = PsbPimgWebp.Decode(bytes, default);
            byte[] expected = [
                36,64,192,255, 80,160,24,128, 216,32,72,64, 0,0,0,0,
                96,44,216,64, 32,192,32,255, 208,48,32,128, 28,80,224,255,
                0,0,0,0, 84,216,108,64, 160,24,84,255, 24,56,208,128
            ];
            Require(image is { Width: 4, Height: 3 } && image.Bgra.SequenceEqual(expected),
                "VP8L pixel channels changed.");
        });
        test("TASK-085 malformed WebP framing, oversized bitmap and broken VP8L codes fail at layer decode", () =>
        {
            byte[] payload = Convert.FromBase64String(Lossless);
            var badLength = payload.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(badLength.AsSpan(16), int.MaxValue);
            var oversized = payload.ToArray();
            // Both 14-bit lengths are stored minus one.
            BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(21), 0x0fffffff);
            var damaged = payload.ToArray();
            damaged.AsSpan(25).Clear();
            foreach (byte[] bytes in new[] { badLength, oversized, damaged })
            {
                using var input = new MemoryStream(bytes, false);
                var layer = new PimgLayer(0, 1, "w", null, null, 0, 0, 4, 3, 255, true, 0, "",
                    new(0, 0, bytes.Length, "WEBP", "1.webp"));
                Reject("decode-failed", () => PsbPimgComposer.Render(input, new(4, 3, [layer], []),
                    new(layer, [layer], null)));
            }
        });
        test("TASK-085 VP8 plus lossless gradient ALPH reconstructs alpha via the filtered green plane", () =>
        {
            byte[] vp8 = Convert.FromBase64String(
                "UklGRpIAAABXRUJQVlA4WAoAAAAQAAAAAwAAAgAAQUxQSA0AAAAA/4FAAED/gf8AQP+BAFZQOCBeAAAAsAIAnQEqBAADAAEAHCWwAnRMgF8AfqBvQANgAWbYAP7tJHg3f+/ge68SQvRoCTCV/7BOMAfHVYTcE+jUyqT/wa+byO+9sIubMx6/9HnX8nJlm/8C/8et/IpJ+8wAAA==");
            // Replace the original ALPH with the VP8L fixture minus its frame header.
            byte[] delta = Convert.FromBase64String(Lossless)[25..^1];
            byte[] webp = [.. vp8[..38], 0x0d, .. delta, 0, .. vp8[52..]];
            BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
            BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(34), 1 + delta.Length);
            var result = PsbPimgWebp.Decode(webp, default);
            byte[] alpha = [64,224,0,0, 108,191,48,128, 108,151,32,168];
            Require(result is { Width: 4, Height: 3 } &&
                Enumerable.Range(0, alpha.Length).Select(i => result.Bgra[4 * i + 3]).SequenceEqual(alpha),
                "Compressed ALPH inverse predictor changed.");
        });
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Reject(string reason, Action operation)
    {
        try { operation(); }
        catch (InvalidDataException e) when (e.Message == reason) { return; }
        throw new InvalidOperationException("Missing " + reason);
    }
}
