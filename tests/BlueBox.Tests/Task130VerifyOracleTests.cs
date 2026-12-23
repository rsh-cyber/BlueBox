using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task130VerifyOracleTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static byte[] MakeValidPng()
    {
        using var bmp = new System.Drawing.Bitmap(4, 4);
        bmp.SetPixel(0, 0, System.Drawing.Color.CornflowerBlue);
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    private static Dictionary<string, string> SnapshotTree(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root)) return map;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, file);
            map[rel] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return map;
    }

    private static bool DictEquals(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static byte[] EncodeLzssBackref(int windowSize, int ringStart, byte fillByte, bool positionThenLength, out byte[] expected)
    {
        // Emit 3 literals ('A','B','C'), then 1 backref to ringStart (length 3 -> "ABC"),
        // then 1 backref to a pre-filled slot (length 4 -> 4x fillByte).
        // Total output = 10 bytes, packed in 1 flag byte + 3 literals + 2*(2-byte token) = 8 bytes.
        int mask = windowSize - 1;
        int filledPos = (ringStart + 10) & mask; // untouched slot containing fillByte
        int litStartPos = ringStart & mask;

        (byte lo, byte hi) PackToken(int pos, int length)
        {
            int lenField = length - 3;
            byte lo = (byte)(pos & 0xFF);
            byte hi = positionThenLength
                ? (byte)(((lenField & 0xF) << 4) | ((pos >> 8) & 0xF))
                : (byte)((((pos >> 8) & 0xF) << 4) | (lenField & 0xF));
            return (lo, hi);
        }

        var (lo1, hi1) = PackToken(litStartPos, 3);
        var (lo2, hi2) = PackToken(filledPos, 4);
        // Flags: bits 0,1,2 = 1 (literals 'A','B','C'), bit 3 = 0 (backref 1), bit 4 = 0 (backref 2).
        byte flags = 0b0000_0111;
        expected =
        [
            (byte)'A', (byte)'B', (byte)'C',
            (byte)'A', (byte)'B', (byte)'C',
            fillByte, fillByte, fillByte, fillByte
        ];
        return [flags, (byte)'A', (byte)'B', (byte)'C', lo1, hi1, lo2, hi2];
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string NewDir(string tag) => Directory.CreateDirectory(Path.Combine(root, tag + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var sbox = Enumerable.Range(0, 256).Select(i => (byte)((i + 12) & 0xFF)).ToArray();
        string sboxHex = Convert.ToHexStringLower(sbox);
        var invSbox = new byte[256];
        for (int i = 0; i < 256; i++) invSbox[sbox[i]] = (byte)i;
        string invSboxHex = Convert.ToHexStringLower(invSbox);

        // 1. xor-const full matrix + long.MaxValue overflow guard (P1-2)
        test("Task130 / 01 xor-const 1B & 64B keys, offset wrap and long.MaxValue overflow safety", () =>
        {
            byte[] src = Enumerable.Range(0, 130).Select(i => (byte)(i * 7 + 3)).ToArray();

            // 1-byte key with large offset
            byte[] one = (byte[])src.Clone();
            DeclarativeTransformPipeline.TransformBytes(one, [new() { Kind = "xor-const", KeyHex = "a5", Offset = 999 }], 0, CancellationToken.None);
            for (int i = 0; i < src.Length; i++) Require(one[i] == (byte)(src[i] ^ 0xA5), "1-byte xor-const mismatch.");

            // 64-byte key with offset > keyLen wrap-around
            byte[] key64 = Enumerable.Range(0, 64).Select(i => (byte)(i * 3 + 1)).ToArray();
            string key64Hex = Convert.ToHexStringLower(key64);
            byte[] buf64 = (byte[])src.Clone();
            DeclarativeTransformPipeline.TransformBytes(buf64, [new() { Kind = "xor-const", KeyHex = key64Hex, Offset = 70 }], 5, CancellationToken.None);
            for (int i = 0; i < src.Length; i++)
                Require(buf64[i] == (byte)(src[i] ^ key64[(5 + 70 + i) % 64]), $"64-byte xor-const wrap mismatch at {i}.");

            // P1-2: baseOffset == long.MaxValue with offset > 0 must NOT overflow!
            byte[] key3 = [0x01, 0x02, 0x03];
            byte[] edge = [0x10, 0x20, 0x30, 0x40];
            DeclarativeTransformPipeline.TransformBytes(edge, [new() { Kind = "xor-const", KeyHex = "010203", Offset = 1 }], long.MaxValue, CancellationToken.None);
            int expectedStart = (int)(((long.MaxValue % 3) + (1 % 3)) % 3);
            for (int i = 0; i < edge.Length; i++)
                Require(edge[i] == (byte)((0x10 * (i + 1)) ^ key3[(expectedStart + i) % 3]), $"Overflow-safe xor-const mismatch at {i}.");
        });

        // 2. xor-rolling, add-sub, rot-bits full boundary matrix
        test("Task130 / 02 xor-rolling add/sub 256-wrap, add-sub -128/127, rot-bits 1..7", () =>
        {
            byte[] src = Enumerable.Range(0, 300).Select(i => (byte)(i & 0xFF)).ToArray();
            foreach (string mode in new[] { "add", "sub" })
            {
                var step = new DeclarativeTransformStep[] { new() { Kind = "xor-rolling", Seed = 250, Step = 13, Mode = mode } };
                byte[] whole = (byte[])src.Clone();
                DeclarativeTransformPipeline.TransformBytes(whole, step, 0, CancellationToken.None);
                byte[] chunked = (byte[])src.Clone();
                DeclarativeTransformPipeline.TransformBytes(chunked.AsSpan(0, 127), step, 0, CancellationToken.None);
                DeclarativeTransformPipeline.TransformBytes(chunked.AsSpan(127), step, 127, CancellationToken.None);
                Require(whole.SequenceEqual(chunked), $"xor-rolling {mode} chunk divergence.");
                for (int i = 0; i < src.Length; i++)
                {
                    byte mask = mode == "add" ? unchecked((byte)(250 + i * 13)) : unchecked((byte)(250 - i * 13));
                    Require(whole[i] == (byte)(src[i] ^ mask), $"xor-rolling {mode} wrap mismatch at {i}.");
                }
            }

            // add-sub -128 and +127 boundaries
            byte[] a = [0x00, 0x7F, 0x80, 0xFF];
            DeclarativeTransformPipeline.TransformBytes(a, [new() { Kind = "add-sub", Delta = -128 }], 0, CancellationToken.None);
            Require(a.SequenceEqual(new byte[] { 0x80, 0xFF, 0x00, 0x7F }), "add-sub -128 mismatch.");
            DeclarativeTransformPipeline.TransformBytes(a, [new() { Kind = "add-sub", Delta = 127 }, new() { Kind = "add-sub", Delta = 1 }], 0, CancellationToken.None);
            Require(a.SequenceEqual(new byte[] { 0x00, 0x7F, 0x80, 0xFF }), "add-sub +127 roundtrip mismatch.");

            // rot-bits 1..7 left & right exact roundtrip
            for (int bits = 1; bits <= 7; bits++)
            {
                byte[] r = [0x01, 0x80, 0x5A, 0xC3, 0xFF, 0x00];
                byte[] orig = (byte[])r.Clone();
                DeclarativeTransformPipeline.TransformBytes(r, [new() { Kind = "rot-bits", Bits = bits, Direction = "left" }], 0, CancellationToken.None);
                for (int i = 0; i < r.Length; i++)
                    Require(r[i] == (byte)((orig[i] << bits) | (orig[i] >> (8 - bits))), $"rot-bits left {bits} mismatch.");
                DeclarativeTransformPipeline.TransformBytes(r, [new() { Kind = "rot-bits", Bits = bits, Direction = "right" }], 0, CancellationToken.None);
                Require(r.SequenceEqual(orig), $"rot-bits right {bits} roundtrip mismatch.");
            }
        });

        // 3. xor-lcg full matrix (width=1/4, shift=0/16/24, before/after, mul=0/1, short tails, chunk invariance & DirectoryTransformSession parity)
        test("Task130 / 03 xor-lcg width=1/4, shift=0/16/24, before/after, mul=0/1, short tails & session parity", () =>
        {
            // Direct transform checks for mul=0, mul=1, shift=0/24, before/after, width=1/4, tail < 4 bytes
            foreach (var (seed, mul, inc) in new (uint, uint, uint)[] { (0x12345678u, 0u, 0xAABBCCDDu), (0x10u, 1u, 0x01020304u), (0xDEADBEEFu, 214013u, 2531011u) })
            {
                foreach (string order in new[] { "before", "after" })
                {
                    foreach (int shift in new[] { 0, 16, 24 })
                    {
                        byte[] buf = new byte[19];
                        var step = new DeclarativeTransformStep { Kind = "xor-lcg", Seed = seed, Mul = mul, Inc = inc, Shift = shift, Width = 1, UpdateOrder = order };
                        DeclarativeTransformPipeline.TransformBytes(buf, [step], 0, CancellationToken.None);
                        uint st = seed;
                        for (int i = 0; i < buf.Length; i++)
                        {
                            if (order == "before") st = unchecked(st * mul + inc);
                            Require(buf[i] == (byte)(st >> shift), $"LCG w1 order={order} shift={shift} mul={mul} i={i} mismatch.");
                            if (order == "after") st = unchecked(st * mul + inc);
                        }
                    }

                    // width=4 including non-multiple-of-4 tails (lengths 1, 2, 3, 5, 7)
                    foreach (int len in new[] { 1, 2, 3, 5, 7, 13 })
                    {
                        byte[] buf = new byte[len];
                        var step = new DeclarativeTransformStep { Kind = "xor-lcg", Seed = seed, Mul = mul, Inc = inc, Width = 4, UpdateOrder = order };
                        DeclarativeTransformPipeline.TransformBytes(buf, [step], 0, CancellationToken.None);
                        uint st = seed;
                        for (int i = 0; i < len; i++)
                        {
                            if ((i & 3) == 0 && order == "before") st = unchecked(st * mul + inc);
                            Require(buf[i] == (byte)(st >> ((i & 3) * 8)), $"LCG w4 len={len} order={order} mul={mul} i={i} mismatch.");
                            if ((i & 3) == 3 && order == "after") st = unchecked(st * mul + inc);
                        }
                    }
                }
            }

            // Arbitrary unaligned cuts + DirectoryTransformSession 1-byte-at-a-time parity across all 7 primitives!
            byte[] src = Enumerable.Range(0, 523).Select(i => (byte)((i * 37 + 11) & 0xFF)).ToArray();
            var combo = new DeclarativeTransformStep[]
            {
                new() { Kind = "xor-const", KeyHex = "13579bdf02468ace", Offset = 3 },
                new() { Kind = "xor-rolling", Seed = 0x5A, Step = 7, Mode = "add" },
                new() { Kind = "xor-lcg", Seed = 0x12345678, Mul = 214013, Inc = 2531011, Shift = 16, Width = 1, UpdateOrder = "before" },
                new() { Kind = "xor-lcg", Seed = 0xDEADBEEF, Mul = 1664525, Inc = 1013904223, Width = 4, UpdateOrder = "after" }
            };
            byte[] whole = (byte[])src.Clone();
            DeclarativeTransformPipeline.TransformBytes(whole, combo, 0, CancellationToken.None);

            byte[] chunked = (byte[])src.Clone();
            int[] cuts = [0, 1, 3, 4, 7, 13, 65, 257, 523];
            for (int i = 0; i + 1 < cuts.Length; i++)
                DeclarativeTransformPipeline.TransformBytes(chunked.AsSpan(cuts[i], cuts[i + 1] - cuts[i]), combo, cuts[i], CancellationToken.None);
            Require(whole.SequenceEqual(chunked), "Chunked combo diverged.");

            var dirSpec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2,
                Count = new() { Offset = 4, Width = 4 },
                DirectoryTransforms = combo,
                Entries = new() { NameKind = "fixed", RecordSize = 32, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };
            var session = DeclarativeTransformPipeline.CreateDirectorySession(dirSpec);
            byte[] byteByByte = (byte[])src.Clone();
            for (int i = 0; i < byteByByte.Length; i++)
                session.Transform(byteByByte.AsSpan(i, 1), i, CancellationToken.None);
            Require(whole.SequenceEqual(byteByByte), "DirectoryTransformSession byte-by-byte diverged from TransformBytes.");

            // High baseOffset near long.MaxValue for LCG width=1 & width=4 (no overflow)
            byte[] tailEdge = [1, 2, 3, 4, 5];
            DeclarativeTransformPipeline.TransformBytes(tailEdge, [
                new() { Kind = "xor-lcg", Seed = 7, Mul = 214013, Inc = 2531011, Width = 1, UpdateOrder = "before" },
                new() { Kind = "xor-lcg", Seed = 9, Mul = 1664525, Inc = 1013904223, Width = 4, UpdateOrder = "before" }
            ], long.MaxValue - 10, CancellationToken.None);
        });

        // 4. sbox-xor & sbox-sub boundary matrix
        test("Task130 / 04 sbox-xor bias/step boundaries & wrap, sbox-sub bijective/non-bijective", () =>
        {
            byte[] src = Enumerable.Range(0, 300).Select(i => (byte)(i & 0xFF)).ToArray();
            foreach (var (bias, step) in new (int, int)[] { (0, 1), (255, 1), (5, 3), (200, 255) })
            {
                var st = new DeclarativeTransformStep[] { new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = bias, IndexStep = step } };
                byte[] whole = (byte[])src.Clone();
                DeclarativeTransformPipeline.TransformBytes(whole, st, 0, CancellationToken.None);
                byte[] split = (byte[])src.Clone();
                DeclarativeTransformPipeline.TransformBytes(split.AsSpan(0, 77), st, 0, CancellationToken.None);
                DeclarativeTransformPipeline.TransformBytes(split.AsSpan(77), st, 77, CancellationToken.None);
                Require(whole.SequenceEqual(split), $"sbox-xor bias={bias} step={step} chunk mismatch.");
                for (int i = 0; i < src.Length; i++)
                    Require(whole[i] == (byte)(src[i] ^ sbox[(bias + i * step) & 0xFF]), $"sbox-xor mismatch at {i}.");
            }

            // sbox-sub roundtrip with inverse table & non-bijective constant table
            byte[] sub = [0, 1, 127, 255];
            DeclarativeTransformPipeline.TransformBytes(sub, [
                new() { Kind = "sbox-sub", TableHex = sboxHex },
                new() { Kind = "sbox-sub", TableHex = invSboxHex }
            ], 0, CancellationToken.None);
            Require(sub.SequenceEqual(new byte[] { 0, 1, 127, 255 }), "sbox-sub bijective roundtrip failed.");

            string constTable = Convert.ToHexStringLower(Enumerable.Repeat((byte)0x42, 256).ToArray());
            byte[] nonBij = [1, 2, 3];
            DeclarativeTransformPipeline.TransformBytes(nonBij, [new() { Kind = "sbox-sub", TableHex = constTable }], 0, CancellationToken.None);
            Require(nonBij.SequenceEqual(new byte[] { 0x42, 0x42, 0x42 }), "sbox-sub non-bijective table failed.");
        });

        // 5. Complete invalid input & v1/v2 mutual exclusion validation matrix
        test("Task130 / 05 complete invalid input matrix and v1/v2 strict mutual exclusion", () =>
        {
            DeclarativeArchiveSpec BaseSpec(int version = 1, string compression = "none") => new()
            {
                SpecVersion = version,
                Compression = compression,
                Count = new() { Offset = 4, Width = 4 },
                DirectoryOffset = 8,
                Entries = new()
                {
                    NameKind = "fixed", RecordSize = 40, NameOffset = 0, NameLength = 16,
                    Offset = new() { Offset = 16, Width = 8 },
                    StoredLength = new() { Offset = 24, Width = 8 },
                    ExpandedLength = compression == "none" ? null : new() { Offset = 32, Width = 8 }
                }
            };

            void ExpectInvalid(DeclarativeArchiveSpec spec, string expectedField)
            {
                string? field = null;
                try { DeclarativeArchiveReader.Validate(spec, f => field = f); }
                catch (InvalidDataException)
                {
                    Require(field == expectedField, $"Expected field '{expectedField}', got '{field}'.");
                    return;
                }
                throw new InvalidOperationException("Invalid spec was accepted: " + expectedField);
            }

            // v1 rejects any v2 field (even empty/default) & specVersion bounds
            ExpectInvalid(BaseSpec(1) with { DirectoryTransforms = [] }, "declarativeSpec.directoryTransforms");
            ExpectInvalid(BaseSpec(1) with { DirectoryResetPerEntry = false }, "declarativeSpec.directoryResetPerEntry");
            ExpectInvalid(BaseSpec(1) with { PayloadTransforms = [] }, "declarativeSpec.payloadTransforms");
            ExpectInvalid(BaseSpec(1, "lzss") with { CompressionParameters = new() }, "declarativeSpec.compressionParameters");
            ExpectInvalid(BaseSpec(0), "declarativeSpec.specVersion");
            ExpectInvalid(BaseSpec(3), "declarativeSpec.specVersion");

            // v2 rejects legacy XOR fields (including empty string) and non-lzss compressionParameters
            ExpectInvalid(BaseSpec(2) with { DirectoryXorHex = "" }, "declarativeSpec.directoryXorHex");
            ExpectInvalid(BaseSpec(2) with { PayloadXorHex = "aa" }, "declarativeSpec.payloadXorHex");
            ExpectInvalid(BaseSpec(2, "none") with { CompressionParameters = new() }, "declarativeSpec.compressionParameters");
            ExpectInvalid(BaseSpec(2, "zlib") with { CompressionParameters = new() }, "declarativeSpec.compressionParameters");

            // Valid v2 empty arrays & explicit nulls
            DeclarativeArchiveReader.Validate(BaseSpec(2) with { DirectoryTransforms = [], PayloadTransforms = [], DirectoryResetPerEntry = null });

            // Invalid compressionParameters bounds
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { WindowSize = 16 } }, "declarativeSpec.compressionParameters.windowSize");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { WindowSize = 48 } }, "declarativeSpec.compressionParameters.windowSize");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { WindowSize = 131072 } }, "declarativeSpec.compressionParameters.windowSize");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { WindowSize = 256, RingStart = -1 } }, "declarativeSpec.compressionParameters.ringStart");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { WindowSize = 256, RingStart = 256 } }, "declarativeSpec.compressionParameters.ringStart");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { FillByte = -1 } }, "declarativeSpec.compressionParameters.fillByte");
            ExpectInvalid(BaseSpec(2, "lzss") with { CompressionParameters = new() { FillByte = 256 } }, "declarativeSpec.compressionParameters.fillByte");

            // Step validation: unknown kind, null step, >4 steps
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "unknown" }] }, "declarativeSpec.payloadTransforms[0].kind");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [null!] }, "declarativeSpec.payloadTransforms[0]");
            ExpectInvalid(BaseSpec(2) with
            {
                PayloadTransforms = [
                    new() { Kind = "add-sub", Delta = 1 }, new() { Kind = "add-sub", Delta = 1 },
                    new() { Kind = "add-sub", Delta = 1 }, new() { Kind = "add-sub", Delta = 1 },
                    new() { Kind = "add-sub", Delta = 1 }
                ]
            }, "declarativeSpec.payloadTransforms");

            // xor-const invalid cases
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const" }] }, "declarativeSpec.payloadTransforms[0].keyHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const", KeyHex = "zz" }] }, "declarativeSpec.payloadTransforms[0].keyHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const", KeyHex = "abc" }] }, "declarativeSpec.payloadTransforms[0].keyHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const", KeyHex = new string('a', 130) }] }, "declarativeSpec.payloadTransforms[0].keyHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const", KeyHex = "aa", Offset = -1 }] }, "declarativeSpec.payloadTransforms[0].offset");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-const", KeyHex = "aa", Seed = 1 }] }, "declarativeSpec.payloadTransforms[0].seed");

            // xor-rolling invalid cases
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Step = 1 }] }, "declarativeSpec.payloadTransforms[0].seed");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 256, Step = 1 }] }, "declarativeSpec.payloadTransforms[0].seed");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 1 }] }, "declarativeSpec.payloadTransforms[0].step");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 1, Step = 256 }] }, "declarativeSpec.payloadTransforms[0].step");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 1, Step = 1, Mode = "mul" }] }, "declarativeSpec.payloadTransforms[0].mode");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-rolling", Seed = 1, Step = 1, Delta = 1 }] }, "declarativeSpec.payloadTransforms[0].delta");

            // xor-lcg invalid cases
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Mul = 1, Inc = 1 }] }, "declarativeSpec.payloadTransforms[0].seed");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Inc = 1 }] }, "declarativeSpec.payloadTransforms[0].mul");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 1 }] }, "declarativeSpec.payloadTransforms[0].inc");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 2, Inc = 3, Width = 2 }] }, "declarativeSpec.payloadTransforms[0].width");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 2, Inc = 3, Width = 4, Shift = 8 }] }, "declarativeSpec.payloadTransforms[0].shift");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 2, Inc = 3, Width = 1, Shift = -1 }] }, "declarativeSpec.payloadTransforms[0].shift");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 2, Inc = 3, Width = 1, Shift = 25 }] }, "declarativeSpec.payloadTransforms[0].shift");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 2, Inc = 3, UpdateOrder = "mid" }] }, "declarativeSpec.payloadTransforms[0].updateOrder");

            // add-sub & rot-bits invalid cases
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "add-sub", Delta = 0 }] }, "declarativeSpec.payloadTransforms[0].delta");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "add-sub", Delta = -129 }] }, "declarativeSpec.payloadTransforms[0].delta");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "add-sub", Delta = 128 }] }, "declarativeSpec.payloadTransforms[0].delta");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "rot-bits", Bits = 0, Direction = "left" }] }, "declarativeSpec.payloadTransforms[0].bits");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "rot-bits", Bits = 8, Direction = "left" }] }, "declarativeSpec.payloadTransforms[0].bits");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "rot-bits", Bits = 3, Direction = "up" }] }, "declarativeSpec.payloadTransforms[0].direction");

            // sbox-xor & sbox-sub invalid cases
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-xor", TableHex = "aa" }] }, "declarativeSpec.payloadTransforms[0].tableHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-xor", TableHex = new string('z', 512) }] }, "declarativeSpec.payloadTransforms[0].tableHex");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = 256 }] }, "declarativeSpec.payloadTransforms[0].indexBias");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-xor", TableHex = sboxHex, IndexStep = 0 }] }, "declarativeSpec.payloadTransforms[0].indexStep");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-sub", TableHex = sboxHex, IndexBias = 1 }] }, "declarativeSpec.payloadTransforms[0].indexBias");
            ExpectInvalid(BaseSpec(2) with { PayloadTransforms = [new() { Kind = "sbox-sub", TableHex = sboxHex, IndexStep = 1 }] }, "declarativeSpec.payloadTransforms[0].indexStep");
        });

        // 6. Directory transforms & reset across ALL 3 layouts (incl. NameLengthWidth=1/2/4) & ALL 7 primitives
        test("Task130 / 06 directory transforms & reset across fixed, length-prefixed(1/2/4), null-terminated & all 7 primitives", () =>
        {
            string dir = NewDir("dir-matrix");
            byte[] payload = Encoding.UTF8.GetBytes("hello v2 archive payload!\n");

            // Pair of reversible 4-step pipelines covering ALL 7 primitives!
            // Pipeline A (encode -> decode): xor-const -> xor-rolling -> xor-lcg -> add-sub (+7 encode / -7 decode)
            // Pipeline B (encode -> decode): sbox-sub (sbox encode / invSbox decode) -> rot-bits (right 3 encode / left 3 decode) -> sbox-xor
            var pipelines = new (string Name, DeclarativeTransformStep[] Encode, DeclarativeTransformStep[] Decode)[]
            {
                ("arith-lcg",
                    [
                        new() { Kind = "add-sub", Delta = 7 },
                        new() { Kind = "xor-lcg", Seed = 0x99, Mul = 1664525, Inc = 1013904223, Shift = 16, Width = 1 },
                        new() { Kind = "xor-rolling", Seed = 0x33, Step = 5, Mode = "add" },
                        new() { Kind = "xor-const", KeyHex = "5a3c" }
                    ],
                    [
                        new() { Kind = "xor-const", KeyHex = "5a3c" },
                        new() { Kind = "xor-rolling", Seed = 0x33, Step = 5, Mode = "add" },
                        new() { Kind = "xor-lcg", Seed = 0x99, Mul = 1664525, Inc = 1013904223, Shift = 16, Width = 1 },
                        new() { Kind = "add-sub", Delta = -7 }
                    ]),
                ("sbox-rot",
                    [
                        new() { Kind = "sbox-sub", TableHex = sboxHex },
                        new() { Kind = "rot-bits", Bits = 3, Direction = "right" },
                        new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = 9, IndexStep = 3 }
                    ],
                    [
                        new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = 9, IndexStep = 3 },
                        new() { Kind = "rot-bits", Bits = 3, Direction = "left" },
                        new() { Kind = "sbox-sub", TableHex = invSboxHex }
                    ])
            };

            var layouts = new (string Kind, int? Width)[]
            {
                ("fixed", null),
                ("length-prefixed", 1),
                ("length-prefixed", 2),
                ("length-prefixed", 4),
                ("null-terminated", null)
            };

            foreach (var pipe in pipelines)
            foreach (var (layoutKind, lenWidth) in layouts)
            foreach (bool reset in new[] { false, true })
            {
                string archivePath = Path.Combine(dir, $"{pipe.Name}_{layoutKind}_{lenWidth ?? 0}_{reset}.pak");
                string[] names = ["voice/a.txt", "script/b_long_name.txt"];
                using var dirMs = new MemoryStream();
                long payloadStart = 512;
                long curOff = payloadStart;
                var entryStarts = new List<long>();
                foreach (string name in names)
                {
                    entryStarts.Add(dirMs.Position);
                    byte[] nameBytes = Encoding.UTF8.GetBytes(name);
                    if (layoutKind == "fixed")
                    {
                        byte[] rec = new byte[48];
                        nameBytes.CopyTo(rec, 0);
                        BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(32, 8), (ulong)curOff);
                        BinaryPrimitives.WriteUInt64LittleEndian(rec.AsSpan(40, 8), (ulong)payload.Length);
                        dirMs.Write(rec);
                    }
                    else
                    {
                        if (layoutKind == "length-prefixed")
                        {
                            if (lenWidth == 1) dirMs.WriteByte((byte)nameBytes.Length);
                            else if (lenWidth == 2) { byte[] lb = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(lb, (ushort)nameBytes.Length); dirMs.Write(lb); }
                            else { byte[] lb = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(lb, (uint)nameBytes.Length); dirMs.Write(lb); }
                            dirMs.Write(nameBytes);
                        }
                        else
                        {
                            dirMs.Write(nameBytes);
                            dirMs.WriteByte(0);
                        }
                        byte[] meta = new byte[16];
                        BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(0, 8), (ulong)curOff);
                        BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(8, 8), (ulong)payload.Length);
                        dirMs.Write(meta);
                    }
                    curOff += payload.Length;
                }
                byte[] dirBytes = dirMs.ToArray();
                if (!reset)
                    DeclarativeTransformPipeline.TransformBytes(dirBytes, pipe.Encode, 0, CancellationToken.None);
                else
                {
                    for (int e = 0; e < entryStarts.Count; e++)
                    {
                        int s = (int)entryStarts[e];
                        int end = e + 1 < entryStarts.Count ? (int)entryStarts[e + 1] : dirBytes.Length;
                        DeclarativeTransformPipeline.TransformBytes(dirBytes.AsSpan(s, end - s), pipe.Encode, 0, CancellationToken.None);
                    }
                }

                byte[] fileBytes = new byte[payloadStart + payload.Length * names.Length];
                "V2PK"u8.CopyTo(fileBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(fileBytes.AsSpan(4, 4), (uint)names.Length);
                dirBytes.CopyTo(fileBytes, 8);
                payload.CopyTo(fileBytes, (int)payloadStart);
                payload.CopyTo(fileBytes, (int)payloadStart + payload.Length);
                File.WriteAllBytes(archivePath, fileBytes);

                var spec = new DeclarativeArchiveSpec
                {
                    SpecVersion = 2,
                    Count = new() { Offset = 4, Width = 4 },
                    DirectoryOffset = 8,
                    DirectoryTransforms = pipe.Decode,
                    DirectoryResetPerEntry = reset,
                    Entries = layoutKind == "fixed"
                        ? new() { NameKind = "fixed", RecordSize = 48, NameOffset = 0, NameLength = 32, Offset = new() { Offset = 32, Width = 8 }, StoredLength = new() { Offset = 40, Width = 8 } }
                        : new() { NameKind = layoutKind, NameLengthWidth = lenWidth, Offset = new() { Offset = 0, Width = 8 }, StoredLength = new() { Offset = 8, Width = 8 } }
                };
                DeclarativeArchiveReader.Validate(spec);
                using var fs = File.OpenRead(archivePath);
                var members = DeclarativeArchiveReader.ReadMembers(fs, dir, spec, CancellationToken.None).ToArray();
                Require(members.Length == 2 && members[0].Name == names[0] && members[1].Name == names[1],
                    $"Directory parse mismatch for {pipe.Name}/{layoutKind}/{lenWidth}/reset={reset}");
                foreach (var m in members)
                    Require(LocalEngineVerifier.ReplayBytes(m.Decode(), CancellationToken.None).SequenceEqual(payload),
                        $"Payload mismatch for {pipe.Name}/{layoutKind}");
            }
        });

        // 7. MiB-scale null-terminated directory streaming + LCG/S-Box performance guard (P2-4)
        test("Task130 / 07 MiB-scale null-terminated directory with LCG + S-Box stays fast and exact", () =>
        {
            string dir = NewDir("mib-dir");
            string archivePath = Path.Combine(dir, "bigdir.pak");
            const int entryCount = 40000; // ~1.4 MiB null-terminated directory
            byte[] payload = "OK"u8.ToArray();
            var steps = new DeclarativeTransformStep[]
            {
                new() { Kind = "xor-lcg", Seed = 0x12345678, Mul = 214013, Inc = 2531011, Width = 4, UpdateOrder = "before" },
                new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = 3, IndexStep = 5 }
            };

            using var dirMs = new MemoryStream(entryCount * 36);
            // Payload will sit at end of file; compute dir length first in 2 passes or reserve known payload offset.
            // All names have fixed formatted length: "dir/f_00000.txt" (15 bytes + 1 null + 16 meta = 32 bytes/entry => 1,280,000 bytes).
            long payloadOff = 8L + entryCount * 32L;
            byte[] meta = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(0, 8), (ulong)payloadOff);
            BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(8, 8), (ulong)payload.Length);
            for (int i = 0; i < entryCount; i++)
            {
                dirMs.Write(Encoding.ASCII.GetBytes($"dir/f_{i:D5}.txt"));
                dirMs.WriteByte(0);
                dirMs.Write(meta);
            }
            byte[] dirBytes = dirMs.ToArray();
            Require(dirBytes.Length == entryCount * 32, "Unexpected directory length.");
            DeclarativeTransformPipeline.TransformBytes(dirBytes, steps, 0, CancellationToken.None);

            using (var outFs = File.Create(archivePath))
            {
                byte[] header = new byte[8];
                "BIGD"u8.CopyTo(header);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)entryCount);
                outFs.Write(header);
                outFs.Write(dirBytes);
                outFs.Write(payload);
            }

            var spec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2,
                Count = new() { Offset = 4, Width = 4 },
                DirectoryOffset = 8,
                DirectoryTransforms = steps,
                Entries = new() { NameKind = "null-terminated", Offset = new() { Offset = 0, Width = 8 }, StoredLength = new() { Offset = 8, Width = 8 } }
            };

            var sw = Stopwatch.StartNew();
            using var fs = File.OpenRead(archivePath);
            var members = DeclarativeArchiveReader.ReadMembers(fs, dir, spec, CancellationToken.None).ToArray();
            sw.Stop();
            Require(members.Length == entryCount && members[0].Name == "dir/f_00000.txt" && members[^1].Name == $"dir/f_{entryCount - 1:D5}.txt",
                "MiB directory entry mismatch.");
            Require(sw.ElapsedMilliseconds < 2500, $"MiB null-terminated LCG+SBox directory read too slow ({sw.ElapsedMilliseconds} ms).");
        });

        // 8. LZSS CompressionParameters full matrix + v1 byte-for-byte regression
        test("Task130 / 08 LZSS WindowSize=32/256/1024/4096/65536, RingStart, FillByte, PositionThenLength, CompleteStream & v1 parity", () =>
        {
            DeclarativeArchiveSpec LzssSpec(int version, DeclarativeCompressionParameters? p = null) => new()
            {
                SpecVersion = version,
                Count = new() { Offset = 4, Width = 4 },
                DirectoryOffset = 8,
                Compression = "lzss",
                CompressionParameters = p,
                Entries = new()
                {
                    NameKind = "fixed", RecordSize = 40, NameOffset = 0, NameLength = 16,
                    Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 },
                    ExpandedLength = new() { Offset = 32, Width = 8 }
                }
            };

            // Test every WindowSize with real back-references (auto RingStart & explicit RingStart) and both PositionThenLength modes!
            foreach (int win in new[] { 32, 256, 1024, 4096, 65536 })
            foreach (bool posThenLen in new[] { false, true })
            {
                int defaultRing = Math.Min(0xFEE, win - 1);
                byte fill = (byte)(win == 32 ? 0x20 : 0x55);
                byte[] stream = EncodeLzssBackref(win, defaultRing, fill, posThenLen, out byte[] expected);
                var spec = LzssSpec(2, new() { WindowSize = win, FillByte = fill, PositionThenLength = posThenLen, CompleteStream = true });
                DeclarativeArchiveReader.Validate(spec);
                byte[] actual = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])stream.Clone(), expected.Length, spec, CancellationToken.None);
                Require(actual.SequenceEqual(expected), $"LZSS failed for win={win} posThenLen={posThenLen}.");

                // Explicit custom RingStart = 7
                byte[] customStream = EncodeLzssBackref(win, 7, 0x7A, posThenLen, out byte[] customExpected);
                var customSpec = LzssSpec(2, new() { WindowSize = win, RingStart = 7, FillByte = 0x7A, PositionThenLength = posThenLen, CompleteStream = true });
                byte[] customActual = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])customStream.Clone(), customExpected.Length, customSpec, CancellationToken.None);
                Require(customActual.SequenceEqual(customExpected), $"LZSS explicit RingStart failed for win={win}.");
            }

            // v1 default LZSS byte-for-byte parity with v2 default LZSS
            byte[] v1Stream = EncodeLzssBackref(4096, 0xFEE, 0, false, out byte[] v1Expected);
            byte[] v1Out = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])v1Stream.Clone(), v1Expected.Length, LzssSpec(1), CancellationToken.None);
            byte[] v2Out = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])v1Stream.Clone(), v1Expected.Length, LzssSpec(2), CancellationToken.None);
            Require(v1Out.SequenceEqual(v1Expected) && v1Out.SequenceEqual(v2Out), "v1/v2 default LZSS parity mismatch.");

            // Illegal streams: trailing junk with CompleteStream=true vs false, truncated backref, flag byte with no data, expected length mismatch
            byte[] withTail = [.. v1Stream, 0x00];
            void ExpectFail(byte[] data, int expLen, DeclarativeArchiveSpec s, string label)
            {
                bool failed = false;
                try { _ = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])data.Clone(), expLen, s, CancellationToken.None); }
                catch (InvalidDataException) { failed = true; }
                Require(failed, "Expected LZSS failure for: " + label);
            }
            ExpectFail(withTail, v1Expected.Length, LzssSpec(2, new() { CompleteStream = true }), "trailing junk CompleteStream=true");
            byte[] allowedTail = DeclarativeTransformPipeline.DecodePayloadSlice((byte[])withTail.Clone(), v1Expected.Length, LzssSpec(2, new() { CompleteStream = false }), CancellationToken.None);
            Require(allowedTail.SequenceEqual(v1Expected), "CompleteStream=false must allow trailing bytes.");
            ExpectFail(v1Stream[..^1], v1Expected.Length, LzssSpec(2), "truncated backref");
            ExpectFail([0xFF], 1, LzssSpec(2, new() { CompleteStream = true }), "flag byte without following data");
            ExpectFail(v1Stream, v1Expected.Length + 2, LzssSpec(2), "expected length too large");
            ExpectFail(v1Stream, v1Expected.Length - 2, LzssSpec(2, new() { CompleteStream = true }), "output overruns expected length");
        });

        // 9. verify-oracle v1 & v2, SHA-only, prefix/length mismatch, canonical specDigest (empty array == null)
        test("Task130 / 09 verify-oracle v1 parity, SHA-only, prefix/suffix mismatch & canonical specDigest", () =>
        {
            string dir = NewDir("oracle-v1");
            string pakPath = Path.Combine(dir, "v1.pak");
            byte[] plain = Encoding.ASCII.GetBytes("Single-byte XOR payload text!");
            byte[] stored = plain.Select(b => (byte)(b ^ 0x5A)).ToArray();
            byte[] dirRec = new byte[32];
            Encoding.UTF8.GetBytes("a.txt").CopyTo(dirRec, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(dirRec.AsSpan(16, 8), 40UL);
            BinaryPrimitives.WriteUInt64LittleEndian(dirRec.AsSpan(24, 8), (ulong)stored.Length);
            byte[] encDir = dirRec.Select(b => (byte)(b ^ 0x33)).ToArray();

            byte[] archive = new byte[40 + stored.Length];
            "V1PK"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1u);
            encDir.CopyTo(archive, 8);
            stored.CopyTo(archive, 40);
            File.WriteAllBytes(pakPath, archive);

            var v1Spec = new DeclarativeArchiveSpec
            {
                SpecVersion = 1,
                Count = new() { Offset = 4, Width = 4 },
                DirectoryOffset = 8,
                DirectoryXorHex = "33",
                PayloadXorHex = "5a",
                Entries = new() { NameKind = "fixed", RecordSize = 32, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };

            var svc = new AgentCommands(NewDir("home-v1"));
            string plainSha = Convert.ToHexStringLower(SHA256.HashData(plain));
            string filePrefix = Convert.ToHexStringLower(SHA256.HashData(archive))[..16];

            // v1 single-byte XOR oracle == DeclarativeArchiveReader shortcut (ResourceSlice.XorKey)
            var v1Res = svc.VerifyOracleLocalEngine(pakPath, v1Spec, [
                new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(dirRec) },
                new() { Stage = "payload", SourceOffset = 40, SourceLength = stored.Length, ExpectedSha256 = plainSha.ToUpperInvariant(), ExpectedLength = plain.Length }
            ]);
            var v1Json = JsonSerializer.SerializeToElement(v1Res.Data, DataJson.LineOptions);
            Require(v1Res.ExitCode == 0 && v1Json.GetProperty("verified").GetBoolean() &&
                v1Json.GetProperty("sourcePackageSha256Prefix").GetString() == filePrefix, "v1 verify-oracle failed.");
            using (var fs = File.OpenRead(pakPath))
            {
                var mem = DeclarativeArchiveReader.ReadMembers(fs, dir, v1Spec, CancellationToken.None).Single();
                Require(LocalEngineVerifier.ReplayBytes(mem.Decode(), CancellationToken.None).SequenceEqual(plain), "v1 shortcut diverged from oracle.");
            }

            // SHA-only mismatch must NOT emit firstMismatchOffset
            var shaBad = svc.VerifyOracleLocalEngine(pakPath, v1Spec, [
                new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(dirRec) },
                new() { Stage = "payload", SourceOffset = 40, SourceLength = stored.Length, ExpectedSha256 = new string('0', 64), ExpectedLength = plain.Length }
            ]);
            var shaCase = JsonSerializer.SerializeToElement(shaBad.Data, DataJson.LineOptions).GetProperty("cases")[1];
            Require(shaBad.ExitCode == 2 && !shaCase.GetProperty("matched").GetBoolean() && !shaCase.TryGetProperty("firstMismatchOffset", out _),
                "SHA-only mismatch must omit firstMismatchOffset.");

            // Byte-0 mismatch, prefix (expected shorter -> actualByteHex set, expectedByteHex omitted), suffix (expected longer -> expectedByteHex set, actualByteHex omitted)
            byte[] wrong0 = (byte[])plain.Clone(); wrong0[0] ^= 1;
            var mm = svc.VerifyOracleLocalEngine(pakPath, v1Spec, [
                new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(dirRec) },
                new() { Stage = "payload", SourceOffset = 40, SourceLength = stored.Length, ExpectedHex = Convert.ToHexStringLower(wrong0) },
                new() { Stage = "payload", InputHex = Convert.ToHexStringLower(stored), ExpectedHex = Convert.ToHexStringLower(plain[..5]) },
                new() { Stage = "payload", InputHex = Convert.ToHexStringLower(stored), ExpectedHex = Convert.ToHexStringLower([.. plain, 0xEE]) }
            ]);
            var mmCases = JsonSerializer.SerializeToElement(mm.Data, DataJson.LineOptions).GetProperty("cases");
            Require(mm.ExitCode == 2 &&
                mmCases[1].GetProperty("firstMismatchOffset").GetInt32() == 0 &&
                mmCases[2].GetProperty("firstMismatchOffset").GetInt32() == 5 &&
                !mmCases[2].TryGetProperty("expectedByteHex", out _) &&
                mmCases[2].GetProperty("actualByteHex").GetString() == plain[5].ToString("x2") &&
                mmCases[3].GetProperty("firstMismatchOffset").GetInt32() == plain.Length &&
                mmCases[3].GetProperty("expectedByteHex").GetString() == "ee" &&
                !mmCases[3].TryGetProperty("actualByteHex", out _),
                "Byte-0 / prefix / suffix mismatch reporting inaccurate.");

            // P2-1: canonical specDigest normalizes empty arrays [] == null and uppercase == lowercase
            var v2Null = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = null, PayloadTransforms = null,
                Entries = v1Spec.Entries
            };
            var v2Empty = v2Null with { DirectoryTransforms = [], PayloadTransforms = [], DirectoryResetPerEntry = false };
            Require(DeclarativeTransformPipeline.ComputeSpecDigest(v2Null) == DeclarativeTransformPipeline.ComputeSpecDigest(v2Empty),
                "Empty transform array [] and null must produce identical specDigest.");
        });

        // 10. verify-oracle directory relativePosition & P1-4 broken directoryStart non-bypass + fixed reset alignment/cross-record reject
        test("Task130 / 10 verify-oracle directory alignment, cross-record reject & broken directoryStart cannot be bypassed", () =>
        {
            string dir = NewDir("oracle-dirpos");
            string pakPath = Path.Combine(dir, "dirpos.pak");
            var step = new DeclarativeTransformStep[] { new() { Kind = "xor-rolling", Seed = 0x11, Step = 3, Mode = "add" } };
            byte[] rec0 = new byte[32]; Encoding.UTF8.GetBytes("a.txt").CopyTo(rec0, 0);
            byte[] rec1 = new byte[32]; Encoding.UTF8.GetBytes("b.txt").CopyTo(rec1, 0);
            byte[] encCont = [.. rec0, .. rec1];
            DeclarativeTransformPipeline.TransformBytes(encCont, step, 0, CancellationToken.None);

            byte[] pakCont = new byte[8 + 64 + 16];
            "DPOS"u8.CopyTo(pakCont);
            BinaryPrimitives.WriteUInt32LittleEndian(pakCont.AsSpan(4, 4), 2u);
            encCont.CopyTo(pakCont, 8);
            File.WriteAllBytes(pakPath, pakCont);

            var contSpec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = step, DirectoryResetPerEntry = false,
                Entries = new() { NameKind = "fixed", RecordSize = 32, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };
            var svc = new AgentCommands(NewDir("home-dirpos"));

            // Continuous mode: record 1 at offset 40 -> relativePosition auto=32 and explicit=32 both verify
            var okCont = svc.VerifyOracleLocalEngine(pakPath, contSpec, [
                new() { Stage = "directory", SourceOffset = 40, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(rec1) },
                new() { Stage = "directory", SourceOffset = 40, SourceLength = 32, RelativePosition = 32, ExpectedHex = Convert.ToHexStringLower(rec1) }
            ]);
            Require(okCont.ExitCode == 0 && JsonSerializer.SerializeToElement(okCont.Data, DataJson.LineOptions).GetProperty("verified").GetBoolean(),
                "Continuous directory relativePosition verification failed.");

            // Wrong explicit relativePosition or offset < directoryStart -> contract error (ArgumentException)
            bool threwWrongPos = false;
            try { svc.VerifyOracleLocalEngine(pakPath, contSpec, [new() { Stage = "directory", SourceOffset = 40, SourceLength = 32, RelativePosition = 0, ExpectedHex = Convert.ToHexStringLower(rec1) }]); }
            catch (ArgumentException) { threwWrongPos = true; }
            Require(threwWrongPos, "Mismatched continuous relativePosition must throw ArgumentException.");

            bool threwBeforeStart = false;
            try { svc.VerifyOracleLocalEngine(pakPath, contSpec, [new() { Stage = "directory", SourceOffset = 4, SourceLength = 8, ExpectedHex = new string('0', 16) }]); }
            catch (ArgumentException) { threwBeforeStart = true; }
            Require(threwBeforeStart, "sourceOffset < directoryStart must throw ArgumentException.");

            // P1-4: Broken directoryOffset (beyond EOF) MUST NOT be bypassed by explicit relativePosition in EITHER non-reset or reset mode!
            foreach (bool reset in new[] { false, true })
            {
                var brokenSpec = contSpec with { DirectoryOffset = 999999, DirectoryResetPerEntry = reset };
                var brokenRes = svc.VerifyOracleLocalEngine(pakPath, brokenSpec, [
                    new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, RelativePosition = 0, ExpectedHex = Convert.ToHexStringLower(rec0) }
                ]);
                var bJson = JsonSerializer.SerializeToElement(brokenRes.Data, DataJson.LineOptions);
                Require(brokenRes.ExitCode == 2 && !bJson.GetProperty("verified").GetBoolean() &&
                    bJson.GetProperty("cases")[0].GetProperty("error").GetString() == "directory-start-invalid",
                    $"Broken directoryStart was bypassed when reset={reset}!");
            }

            // Fixed reset mode: record 1 encrypted from pos 0
            string pakResetPath = Path.Combine(dir, "dirpos_reset.pak");
            byte[] enc0 = (byte[])rec0.Clone(); DeclarativeTransformPipeline.TransformBytes(enc0, step, 0, CancellationToken.None);
            byte[] enc1 = (byte[])rec1.Clone(); DeclarativeTransformPipeline.TransformBytes(enc1, step, 0, CancellationToken.None);
            byte[] pakReset = new byte[8 + 64 + 16];
            "DPR2"u8.CopyTo(pakReset);
            BinaryPrimitives.WriteUInt32LittleEndian(pakReset.AsSpan(4, 4), 2u);
            enc0.CopyTo(pakReset, 8);
            enc1.CopyTo(pakReset, 40);
            File.WriteAllBytes(pakResetPath, pakReset);

            var resetSpec = contSpec with { DirectoryResetPerEntry = true };
            // Valid record 1 full slice + mid-record slice at offset 44 (expectedInRecord = 4)
            var okReset = svc.VerifyOracleLocalEngine(pakResetPath, resetSpec, [
                new() { Stage = "directory", SourceOffset = 40, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(rec1) },
                new() { Stage = "directory", SourceOffset = 44, SourceLength = 8, RelativePosition = 4, ExpectedHex = Convert.ToHexStringLower(rec1[4..12]) }
            ]);
            Require(okReset.ExitCode == 0 && JsonSerializer.SerializeToElement(okReset.Data, DataJson.LineOptions).GetProperty("verified").GetBoolean(),
                "Fixed reset directory alignment failed.");

            // Cross-record slice (offset 36, len 8 -> crosses byte 40 boundary) MUST throw ArgumentException!
            bool threwCross = false;
            try { svc.VerifyOracleLocalEngine(pakResetPath, resetSpec, [new() { Stage = "directory", SourceOffset = 36, SourceLength = 8, ExpectedHex = new string('0', 16) }]); }
            catch (ArgumentException) { threwCross = true; }
            Require(threwCross, "Cross-record slice in fixed reset mode must be rejected.");

            // Misaligned explicit relativePosition in fixed reset mode MUST throw ArgumentException!
            bool threwMisaligned = false;
            try { svc.VerifyOracleLocalEngine(pakResetPath, resetSpec, [new() { Stage = "directory", SourceOffset = 44, SourceLength = 8, RelativePosition = 0, ExpectedHex = new string('0', 16) }]); }
            catch (ArgumentException) { threwMisaligned = true; }
            Require(threwMisaligned, "Misaligned relativePosition in fixed reset mode must be rejected.");
        });

        // 11. verify-oracle anti-circularity, schemaValid=false exit 2, decode error isolation, budget & cancellation
        test("Task130 / 11 verify-oracle anti-circularity, schemaValid=false, error isolation, 256 MiB budget & cancellation", () =>
        {
            string dir = NewDir("oracle-budget");
            string pakPath = Path.Combine(dir, "b.pak");
            byte[] payload = "HELLO_WORLD"u8.ToArray();
            byte[] stored = payload.Select(b => (byte)(b ^ 0xAA)).ToArray();
            byte[] dirRec = new byte[32];
            Encoding.UTF8.GetBytes("x.txt").CopyTo(dirRec, 0);
            byte[] encDir = dirRec.Select(b => (byte)(b ^ 0x55)).ToArray();
            byte[] archive = new byte[64 + stored.Length];
            "BDGT"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1u);
            encDir.CopyTo(archive, 8);
            stored.CopyTo(archive, 64);
            File.WriteAllBytes(pakPath, archive);

            var svc = new AgentCommands(NewDir("home-b"));
            var spec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = [new() { Kind = "xor-const", KeyHex = "55" }],
                PayloadTransforms = [new() { Kind = "xor-const", KeyHex = "aa" }],
                Entries = new() { NameKind = "fixed", RecordSize = 32, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };

            // 1) All-hex, dir-only, payload-only must NOT verify
            var allHex = svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "payload", InputHex = Convert.ToHexStringLower(stored), ExpectedHex = Convert.ToHexStringLower(payload) }]);
            var dirOnly = svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = Convert.ToHexStringLower(dirRec) }]);
            var payOnly = svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "payload", SourceOffset = 64, SourceLength = stored.Length, ExpectedHex = Convert.ToHexStringLower(payload) }]);
            Require(allHex.ExitCode == 2 && dirOnly.ExitCode == 2 && payOnly.ExitCode == 2, "Anti-circularity per-stage check failed.");

            // 2) schemaValid=false returns exit 2 with specError and empty cases
            var badSpec = spec with { SpecVersion = 3 };
            var invalidRes = svc.VerifyOracleLocalEngine(pakPath, badSpec, [new() { Stage = "payload", SourceOffset = 64, SourceLength = stored.Length, ExpectedHex = Convert.ToHexStringLower(payload) }]);
            var invJson = JsonSerializer.SerializeToElement(invalidRes.Data, DataJson.LineOptions);
            Require(invalidRes.ExitCode == 2 && !invJson.GetProperty("schemaValid").GetBoolean() &&
                !invJson.GetProperty("verified").GetBoolean() && invJson.GetProperty("cases").GetArrayLength() == 0 &&
                invJson.GetProperty("specError").GetProperty("field").GetString() == "declarativeSpec.specVersion",
                "schemaValid=false response malformed.");

            // 3) Single failing case does not abort subsequent valid cases, and emits fixed error code
            var lzssSpec = spec with
            {
                Compression = "lzss",
                PayloadTransforms = null,
                Entries = spec.Entries with { RecordSize = 40, ExpandedLength = new() { Offset = 32, Width = 8 } }
            };
            byte[] validLzss = [0xFF, .. "12345678"u8.ToArray()];
            var isoRes = svc.VerifyOracleLocalEngine(pakPath, lzssSpec, [
                new() { Stage = "payload", SourceOffset = 64, SourceLength = stored.Length, ExpectedExpandedLength = 50, ExpectedHex = Convert.ToHexStringLower(new byte[50]) },
                new() { Stage = "payload", InputHex = Convert.ToHexStringLower(validLzss), ExpectedExpandedLength = 8, ExpectedHex = Convert.ToHexStringLower("12345678"u8.ToArray()) }
            ]);
            var isoCases = JsonSerializer.SerializeToElement(isoRes.Data, DataJson.LineOptions).GetProperty("cases");
            Require(isoRes.ExitCode == 2 && isoCases[0].GetProperty("error").GetString() == "compression-failed" &&
                isoCases[1].GetProperty("matched").GetBoolean(),
                "Case-level error isolation failed.");

            // 4) Cumulative 256 MiB budget limit: 3 zstd cases expanding to 100 MiB each -> 3rd hits budget-exceeded!
            const int chunk100M = 100 * 1024 * 1024;
            byte[] zeros100M = new byte[chunk100M];
            string zerosSha = Convert.ToHexStringLower(SHA256.HashData(zeros100M));
            byte[] zstd100M;
            using (var comp = new ZstdSharp.Compressor()) zstd100M = comp.Wrap(zeros100M).ToArray();
            zeros100M = []; // release immediately
            string zstdHex = Convert.ToHexStringLower(zstd100M);
            var zstdSpec = lzssSpec with { Compression = "zstd", DirectoryTransforms = null };
            var budRes = svc.VerifyOracleLocalEngine(pakPath, zstdSpec, [
                new() { Stage = "payload", InputHex = zstdHex, ExpectedExpandedLength = chunk100M, ExpectedSha256 = zerosSha, ExpectedLength = chunk100M },
                new() { Stage = "payload", InputHex = zstdHex, ExpectedExpandedLength = chunk100M, ExpectedSha256 = zerosSha, ExpectedLength = chunk100M },
                new() { Stage = "payload", InputHex = zstdHex, ExpectedExpandedLength = chunk100M, ExpectedSha256 = zerosSha, ExpectedLength = chunk100M }
            ]);
            var budCases = JsonSerializer.SerializeToElement(budRes.Data, DataJson.LineOptions).GetProperty("cases");
            Require(budRes.ExitCode == 2 && budCases[0].GetProperty("matched").GetBoolean() &&
                budCases[1].GetProperty("matched").GetBoolean() &&
                !budCases[2].GetProperty("matched").GetBoolean() &&
                budCases[2].GetProperty("error").GetString() == "budget-exceeded",
                $"256 MiB cumulative budget check failed: {budCases.GetRawText()}");

            // 5) CancellationToken honored immediately
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool cancelled = false;
            try { svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "payload", SourceOffset = 64, SourceLength = stored.Length, ExpectedHex = Convert.ToHexStringLower(payload) }], cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled, "CancellationToken was not honored.");
        });

        // 12. Request contract errors -> CLI exit 1 & MCP -32602 (P1-3), >4 MiB --request error message (P2-5), MCP P1-2 overflow test
        test("Task130 / 12 request contract errors return CLI exit 1 & MCP -32602, >4MiB --request message & MCP P1-2", () =>
        {
            string dir = NewDir("oracle-contract");
            string pakPath = Path.Combine(dir, "c.pak");
            byte[] archive = new byte[64];
            "CNTR"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1u);
            File.WriteAllBytes(pakPath, archive);

            var spec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = [new() { Kind = "xor-const", KeyHex = "010203", Offset = 1 }],
                Compression = "lzss",
                Entries = new() { NameKind = "fixed", RecordSize = 40, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 }, ExpandedLength = new() { Offset = 32, Width = 8 } }
            };
            var camelSpec = JsonSerializer.SerializeToElement(spec, DataJson.LineOptions);

            using var mcp = new Task031McpClient(NewDir("mcp-contract"));
            mcp.Initialize();

            void ExpectMcpInvalidParams(object args, string label)
            {
                var reply = mcp.Request("tools/call", new { name = "bluebox_local_engine_verify_oracle", arguments = args });
                Require(reply.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == -32602,
                    $"Expected MCP -32602 for {label}, got: {reply.GetRawText()}");
            }

            // P1-3: ALL contract errors must return JSON-RPC -32602!
            ExpectMcpInvalidParams(new { sourcePackage = Path.Combine(dir, "missing.pak"), spec = camelSpec, cases = new object[] { new { stage = "directory", sourceOffset = 8, sourceLength = 4, expectedHex = "00000000" } } }, "missing sourcePackage");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "directory", sourceOffset = 8, sourceLength = 4, inputHex = "00000000", expectedHex = "00000000" } } }, "both slice and hex");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "directory", expectedHex = "00000000" } } }, "neither slice nor hex");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "directory", sourceOffset = 60, sourceLength = 10, expectedHex = new string('0', 20) } } }, "slice out of bounds");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "directory", inputHex = "0000", expectedHex = "0000", expectedSha256 = new string('f', 64), expectedLength = 2 } } }, "contradictory expectedHex & sha");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "payload", sourceOffset = 8, sourceLength = 4, expectedHex = "00000000" } } }, "compressed payload missing expectedExpandedLength");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "directory", sourceOffset = 8, sourceLength = 4, expectedExpandedLength = 4, expectedHex = "00000000" } } }, "directory with expectedExpandedLength");
            ExpectMcpInvalidParams(new { sourcePackage = pakPath, spec = camelSpec, cases = new object[] { new { stage = "payload", inputHex = "00", relativePosition = 0, expectedExpandedLength = 1, expectedHex = "00" } } }, "payload with relativePosition");

            // P1-2 via live MCP: relativePosition=long.MaxValue + xor-const offset=1 must NOT crash with IndexOutOfRangeException!
            int startIdx = (int)(((long.MaxValue % 3) + 1) % 3);
            byte[] key3 = [1, 2, 3];
            byte[] expMax = [key3[startIdx], key3[(startIdx + 1) % 3], key3[(startIdx + 2) % 3]];
            var maxReply = mcp.Request("tools/call", new
            {
                name = "bluebox_local_engine_verify_oracle",
                arguments = new
                {
                    sourcePackage = pakPath,
                    spec = camelSpec,
                    cases = new object[]
                    {
                        new { stage = "directory", inputHex = "000000", relativePosition = long.MaxValue, expectedHex = Convert.ToHexStringLower(expMax) }
                    }
                }
            });
            var maxStructured = maxReply.GetProperty("result").GetProperty("structuredContent");
            Require(maxStructured.GetProperty("ok").GetBoolean() &&
                maxStructured.GetProperty("data").GetProperty("cases")[0].GetProperty("matched").GetBoolean(),
                $"MCP P1-2 long.MaxValue xor-const failed: {maxReply.GetRawText()}");
            mcp.End();

            // CLI: contract error -> exit 1; >4 MiB --request file -> exit 1 with "--request" (NOT "--proposal"!)
            string badReq = Path.Combine(dir, "bad-req.json");
            File.WriteAllText(badReq, "{\"spec\":{},\"cases\":[],\"unknownField\":1}");
            var cliBad = Invoke("local-engine", "verify-oracle", pakPath, "--request", badReq);
            Require(cliBad.ExitCode == 1, $"CLI bad request expected exit 1, got {cliBad.ExitCode}.");

            string bigReq = Path.Combine(dir, "big-req.json");
            File.WriteAllBytes(bigReq, new byte[(4 * 1024 * 1024) + 16]);
            var cliBig = Invoke("local-engine", "verify-oracle", pakPath, "--request", bigReq);
            string cliBigText = Encoding.UTF8.GetString(cliBig.Stdout) + "\n" + cliBig.Stderr;
            Require(cliBig.ExitCode == 1 && !cliBigText.Contains("--proposal", StringComparison.Ordinal) &&
                cliBigText.Contains("--request", StringComparison.Ordinal),
                $"CLI >4MiB --request message misleading: {cliBigText}");
        });

        // 13. Path safety: reparse-point ancestor, hardlink, unreadable file, zero path leakage, zero home/Data/engine-library mutation
        test("Task130 / 13 path safety (reparse ancestor, hardlink, unreadable), zero path leak & byte-identical home snapshot", () =>
        {
            string dir = NewDir("oracle-safe");
            string realSub = Directory.CreateDirectory(Path.Combine(dir, "real-sub")).FullName;
            string pakPath = Path.Combine(realSub, "secret_archive.pak");
            byte[] archive = new byte[48];
            "SAFE"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1u);
            File.WriteAllBytes(pakPath, archive);

            var spec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                Entries = new() { NameKind = "fixed", RecordSize = 32, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };

            string home = NewDir("home-safe");
            string engineLib = Directory.CreateDirectory(Path.Combine(home, "Data", "engine-library")).FullName;
            File.WriteAllText(Path.Combine(engineLib, "pending.jsonl"), "existing-pending");
            File.WriteAllText(Path.Combine(engineLib, "local-engines.jsonl"), "existing-confirmed");
            var beforeHome = SnapshotTree(home);

            var svc = new AgentCommands(home);
            var ok = svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = new string('0', 64) }]);
            string okRaw = JsonSerializer.Serialize(ok.Data, DataJson.LineOptions);
            Require(ok.ExitCode == 0 && !okRaw.Contains(dir, StringComparison.OrdinalIgnoreCase) &&
                !okRaw.Contains("secret_archive.pak", StringComparison.OrdinalIgnoreCase) &&
                !okRaw.Contains(home, StringComparison.OrdinalIgnoreCase),
                "Path leaked in verify-oracle output.");

            // Unreadable (exclusively locked) file -> source-unreadable, exit 2, zero path leak
            using (var lockFs = new FileStream(pakPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var lockedRes = svc.VerifyOracleLocalEngine(pakPath, spec, [new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = new string('0', 64) }]);
                string lockedRaw = JsonSerializer.Serialize(lockedRes.Data, DataJson.LineOptions);
                Require(lockedRes.ExitCode == 2 && lockedRaw.Contains("source-unreadable") &&
                    !lockedRaw.Contains(dir, StringComparison.OrdinalIgnoreCase) &&
                    !lockedRaw.Contains("secret_archive.pak", StringComparison.OrdinalIgnoreCase),
                    $"Locked file handling failed: {lockedRaw}");
            }

            if (OperatingSystem.IsWindows())
            {
                // Reparse-point ancestor (directory junction) -> rejected with zero host path!
                string junction = Path.Combine(dir, "junc-sub");
                var mkJ = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{realSub}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                mkJ.WaitForExit();
                if (mkJ.ExitCode == 0)
                {
                    try
                    {
                        string throughJunction = Path.Combine(junction, "secret_archive.pak");
                        bool rejected = false;
                        try { svc.VerifyOracleLocalEngine(throughJunction, spec, [new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = new string('0', 64) }]); }
                        catch (ArgumentException ex)
                        {
                            rejected = !ex.Message.Contains(dir, StringComparison.OrdinalIgnoreCase) &&
                                !ex.Message.Contains("junc-sub", StringComparison.OrdinalIgnoreCase);
                        }
                        Require(rejected, "Reparse-point ancestor was not rejected cleanly without path leak.");
                    }
                    finally { Directory.Delete(junction); }
                }

                // Hardlink file -> source-hardlink-rejected, exit 2, zero path leak
                string hardPath = Path.Combine(realSub, "hard.pak");
                var mkH = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{hardPath}\" \"{pakPath}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                mkH.WaitForExit();
                if (mkH.ExitCode == 0)
                {
                    try
                    {
                        var hardRes = svc.VerifyOracleLocalEngine(hardPath, spec, [new() { Stage = "directory", SourceOffset = 8, SourceLength = 32, ExpectedHex = new string('0', 64) }]);
                        string hardRaw = JsonSerializer.Serialize(hardRes.Data, DataJson.LineOptions);
                        Require(hardRes.ExitCode == 2 && hardRaw.Contains("source-hardlink-rejected") &&
                            !hardRaw.Contains(dir, StringComparison.OrdinalIgnoreCase),
                            "Hardlink rejection failed.");
                    }
                    finally { if (File.Exists(hardPath)) File.Delete(hardPath); }
                }
            }

            // Byte-identical portable/home & Data/engine-library snapshot!
            Require(DictEquals(beforeHome, SnapshotTree(home)), "verify-oracle mutated portable/home or Data/engine-library!");
        });

        // 14. Full local lifecycle (S-Box v2 propose/confirm/dry-run/extract) + Telemetry Scheme X + P1-1 [null] NRE guard
        test("Task130 / 14 S-Box v2 full local propose/confirm/extract, telemetry blocking, CheckHex, ReadValidated & [null] guard", () =>
        {
            string dir = NewDir("sbox-e2e");
            string gameDir = Directory.CreateDirectory(Path.Combine(dir, "game")).FullName;
            string shareGameDir = Directory.CreateDirectory(Path.Combine(dir, "game-share")).FullName;
            string home = NewDir("home-sbox");
            string archivePath = Path.Combine(gameDir, "sbox_game.pak");
            byte[] png = MakeValidPng();
            var payloadSteps = new DeclarativeTransformStep[]
            {
                new() { Kind = "sbox-xor", TableHex = sboxHex, IndexBias = 5, IndexStep = 1 }
            };
            byte[] storedPng = (byte[])png.Clone();
            DeclarativeTransformPipeline.TransformBytes(storedPng, payloadSteps, 0, CancellationToken.None);

            var dirSteps = new DeclarativeTransformStep[] { new() { Kind = "xor-const", KeyHex = "a55a" } };
            byte[] dirRec = new byte[40];
            Encoding.UTF8.GetBytes("cg/hero.png").CopyTo(dirRec, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(dirRec.AsSpan(16, 8), 64UL);
            BinaryPrimitives.WriteUInt64LittleEndian(dirRec.AsSpan(24, 8), (ulong)storedPng.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(dirRec.AsSpan(32, 8), (ulong)png.Length);
            byte[] encDir = (byte[])dirRec.Clone();
            DeclarativeTransformPipeline.TransformBytes(encDir, dirSteps, 0, CancellationToken.None);

            byte[] archive = new byte[64 + storedPng.Length];
            "SBX2"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4, 4), 1u);
            encDir.CopyTo(archive, 8);
            storedPng.CopyTo(archive, 64);
            File.WriteAllBytes(archivePath, archive);

            var sboxSpec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = dirSteps, PayloadTransforms = payloadSteps,
                Entries = new() { NameKind = "fixed", RecordSize = 40, NameOffset = 0, NameLength = 16, Offset = new() { Offset = 16, Width = 8 }, StoredLength = new() { Offset = 24, Width = 8 } }
            };

            var svc = new AgentCommands(home);
            // 1) verify-oracle -> dry-run
            var oracle = svc.VerifyOracleLocalEngine(archivePath, sboxSpec, [
                new() { Stage = "directory", SourceOffset = 8, SourceLength = 40, ExpectedHex = Convert.ToHexStringLower(dirRec) },
                new() { Stage = "payload", SourceOffset = 64, SourceLength = storedPng.Length, ExpectedHex = Convert.ToHexStringLower(png) }
            ]);
            Require(oracle.ExitCode == 0, "S-Box v2 verify-oracle failed.");

            var proposal = new LocalEngineProposal
            {
                Name = "SBox V2 Local Engine", EngineId = "sbox-v2-local", ExecutionKind = "declarative-archive",
                Extensions = [".pak"], MagicOffset = 0, MagicHex = "53425832",
                Summary = "Local S-Box v2 archive.", AlgorithmNotes = "Uses 256-byte sbox-xor table.",
                DeclarativeSpec = sboxSpec
            };
            var dry = svc.DryRunLocalEngine(archivePath, proposal, 10);
            Require(dry.ExitCode == 0 && JsonSerializer.SerializeToElement(dry.Data, DataJson.LineOptions).GetProperty("summary").GetProperty("readyForProposal").GetBoolean(),
                "S-Box v2 dry-run failed.");

            // 2) Stage & ingest -> propose -> confirm -> extract (full local lifecycle with S-Box!)
            string staged = Path.Combine(dir, "staged");
            Directory.CreateDirectory(Path.Combine(staged, "cg"));
            File.WriteAllBytes(Path.Combine(staged, "cg", "hero.png"), png);
            string projectDir = Path.Combine(dir, "proj");
            var ingested = svc.Ingest(staged, projectDir, sourceRoot: gameDir);
            Require(ingested.ExitCode == 0, "Ingest for S-Box proposal failed.");

            var proposed = svc.LocalEnginePropose(archivePath, projectDir, proposal, CancellationToken.None);
            var propJson = JsonSerializer.SerializeToElement(proposed.Data, DataJson.LineOptions);
            Require(proposed.ExitCode == 0 &&
                propJson.GetProperty("submissionPreflight").GetProperty("field").GetString() == "declarativeSpec.payloadTransforms" &&
                propJson.GetProperty("submissionPreflight").GetProperty("rule").GetString() == "private-value",
                $"S-Box v2 propose failed or missing submissionPreflight: {propJson.GetRawText()}");

            var store = new LocalEngineStore(home);
            var pending = store.List(CancellationToken.None).Pending.Single();
            var confirmed = store.ConfirmProposal(pending, CancellationToken.None);
            Require(confirmed.ConfirmedUtc != null, "S-Box v2 confirm failed.");

            // Extract via confirmed local engine!
            string extractOut = Path.Combine(dir, "extracted");
            var extracted = svc.ExtractAsync(gameDir, extractOut).GetAwaiter().GetResult();
            Require(extracted.ExitCode == 0, $"S-Box v2 confirmed extract failed: rc={extracted.ExitCode}");
            string? extractedPng = Directory.EnumerateFiles(extractOut, "*.png", SearchOption.AllDirectories).FirstOrDefault();
            Require(extractedPng != null && File.ReadAllBytes(extractedPng).SequenceEqual(png), "S-Box v2 full extraction bytes mismatch.");

            // 3) CreateLocalEngineRecipe on confirmed S-Box record MUST fail with RedactionRejected!
            TelemetryRecipePreviewFailure? previewFailure = null;
            RecipePreflightIssue? preflightIssue = null;
            try { _ = TelemetrySanitizer.CreateLocalEngineRecipe(store, confirmed.Id); }
            catch (InvalidDataException ex)
            {
                previewFailure = TelemetrySanitizer.GetRecipePreviewFailure(ex);
                preflightIssue = TelemetrySanitizer.GetRecipePreflightIssue(ex);
            }
            Require(previewFailure == TelemetryRecipePreviewFailure.RedactionRejected &&
                preflightIssue?.Field == "declarativeSpec.payloadTransforms" &&
                preflightIssue?.Rule == "private-value" &&
                preflightIssue.Message.Contains("仅限本地", StringComparison.Ordinal) &&
                !preflightIssue.Message.Contains(sboxHex, StringComparison.OrdinalIgnoreCase),
                $"Expected RedactionRejected for S-Box recipe, got {previewFailure}/{preflightIssue}");

            // 4) Non-S-Box v2 recipe passes CreateLocalEngineRecipe + ValidateAndSerialize + ReadValidated roundtrip!
            string homeShare = NewDir("home-share");
            var shareSpec = new DeclarativeArchiveSpec
            {
                SpecVersion = 2, Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                DirectoryTransforms = [new() { Kind = "xor-const", KeyHex = "d3f18c29" }, new() { Kind = "xor-rolling", Seed = 7, Step = 3, Mode = "add" }],
                PayloadTransforms = [new() { Kind = "xor-lcg", Seed = 1, Mul = 214013, Inc = 2531011, Shift = 16, Width = 1 }, new() { Kind = "rot-bits", Bits = 2, Direction = "left" }],
                Entries = sboxSpec.Entries
            };
            byte[] shareStored = (byte[])png.Clone();
            DeclarativeTransformPipeline.TransformBytes(shareStored, [
                new() { Kind = "rot-bits", Bits = 2, Direction = "right" },
                new() { Kind = "xor-lcg", Seed = 1, Mul = 214013, Inc = 2531011, Shift = 16, Width = 1 }
            ], 0, CancellationToken.None);
            byte[] shareDirRec = new byte[40];
            Encoding.UTF8.GetBytes("cg/hero.png").CopyTo(shareDirRec, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(shareDirRec.AsSpan(16, 8), 64UL);
            BinaryPrimitives.WriteUInt64LittleEndian(shareDirRec.AsSpan(24, 8), (ulong)shareStored.Length);
            byte[] shareEncDir = (byte[])shareDirRec.Clone();
            DeclarativeTransformPipeline.TransformBytes(shareEncDir, shareSpec.DirectoryTransforms!, 0, CancellationToken.None);
            string sharePak = Path.Combine(shareGameDir, "share_v2.pak");
            byte[] shareArchive = new byte[64 + shareStored.Length];
            "SHR2"u8.CopyTo(shareArchive);
            BinaryPrimitives.WriteUInt32LittleEndian(shareArchive.AsSpan(4, 4), 1u);
            shareEncDir.CopyTo(shareArchive, 8);
            shareStored.CopyTo(shareArchive, 64);
            File.WriteAllBytes(sharePak, shareArchive);

            var shareSvc = new AgentCommands(homeShare);
            string shareProj = Path.Combine(dir, "proj-share");
            Require(shareSvc.Ingest(staged, shareProj, sourceRoot: shareGameDir).ExitCode == 0, "Share ingest failed.");
            var shareProp = shareSvc.LocalEnginePropose(sharePak, shareProj, new LocalEngineProposal
            {
                Name = "Shareable V2 Engine", EngineId = "shareable-v2", ExecutionKind = "declarative-archive",
                Extensions = [".pak"], MagicOffset = 0, MagicHex = "53485232",
                Summary = "Shareable v2 archive.", AlgorithmNotes = "Rolling + LCG + rot.",
                DeclarativeSpec = shareSpec
            });
            Require(shareProp.ExitCode == 0, "Shareable v2 propose failed.");
            var shareStore = new LocalEngineStore(homeShare);
            var shareConfirmed = shareStore.ConfirmProposal(shareStore.List(CancellationToken.None).Pending.Single(), CancellationToken.None);
            var env = TelemetrySanitizer.CreateLocalEngineRecipe(shareStore, shareConfirmed.Id);
            byte[] wire = TelemetrySanitizer.ValidateAndSerialize(env);
            var roundtripped = TelemetrySanitizer.ReadValidated(wire);
            Require(roundtripped.Kind == "local-engine-recipe", "ReadValidated roundtrip failed for shareable v2 recipe.");

            // 5) ReadValidated rejects tampered S-Box payload AND rejects [null] transform step WITHOUT NRE (P1-1)!
            var wireNode = JsonNode.Parse(wire)!.AsObject();
            wireNode["payload"]!["declarativeSpec"]!["payloadTransforms"] = new JsonArray(
                new JsonObject { ["kind"] = "sbox-sub", ["tableHex"] = sboxHex });
            bool sboxWireRejected = false;
            try { _ = TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(wireNode.ToJsonString())); }
            catch (InvalidDataException) { sboxWireRejected = true; }
            Require(sboxWireRejected, "ReadValidated must reject S-Box payload.");

            // P1-1 regression: [null] in directoryTransforms and payloadTransforms must throw InvalidDataException, NEVER NullReferenceException!
            foreach (string stageName in new[] { "directoryTransforms", "payloadTransforms" })
            {
                var nullNode = JsonNode.Parse(wire)!.AsObject();
                nullNode["payload"]!["declarativeSpec"]![stageName] = new JsonArray((JsonNode?)null);
                bool rejectedCleanly = false;
                try { _ = TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(nullNode.ToJsonString())); }
                catch (InvalidDataException) { rejectedCleanly = true; }
                Require(rejectedCleanly, $"ReadValidated threw unexpected exception or accepted [null] in {stageName}.");

                var badRec = shareConfirmed with
                {
                    DeclarativeSpec = stageName == "directoryTransforms"
                        ? shareSpec with { DirectoryTransforms = [null!] }
                        : shareSpec with { PayloadTransforms = [null!] }
                };
                var nullIssue = TelemetrySanitizer.CheckRecipeShareability(badRec);
                Require(nullIssue != null && nullIssue.Field == "declarativeSpec." + stageName && nullIssue.Rule == "schema",
                    $"CheckRecipeShareability [null] in {stageName} returned unexpected: {nullIssue}");
            }

            // 6) Readable ASCII keyHex in v2 xor-const is rejected by CheckHex
            var asciiKeyRec = shareConfirmed with
            {
                DeclarativeSpec = shareSpec with
                {
                    DirectoryTransforms = [new() { Kind = "xor-const", KeyHex = Convert.ToHexStringLower(Encoding.ASCII.GetBytes("SecretPassword123")) }]
                }
            };
            var asciiIssue = TelemetrySanitizer.CheckRecipeShareability(asciiKeyRec);
            Require(asciiIssue != null && asciiIssue.Field == "declarativeSpec.directoryTransforms",
                $"Readable ASCII keyHex in v2 must be rejected by CheckHex, got: {asciiIssue}");

            // 7) IssueProposalEvidence projects ALL 5 new coarse v2 fields safely without leaking tableHex
            var issueStore = new IssueProposalStore(NewDir("issues-v2"));
            string[] coarseFields =
            [
                "declarativeSpec.specVersion",
                "declarativeSpec.directoryTransforms",
                "declarativeSpec.directoryResetPerEntry",
                "declarativeSpec.payloadTransforms",
                "declarativeSpec.compressionParameters"
            ];
            foreach (string field in coarseFields)
            {
                var ev = issueStore.Prepare(JsonSerializer.SerializeToElement(new
                {
                    command = "local-engine propose",
                    data = new { submissionPreflight = new { field, stage = "payload", rule = "private-value", message = sboxHex } }
                }));
                string evJson = JsonSerializer.Serialize(ev);
                Require(ev.Facts.Any(f => f.Name == "submissionPreflight.field" && f.Value == field) &&
                    !evJson.Contains(sboxHex, StringComparison.OrdinalIgnoreCase),
                    $"IssueProposalEvidence failed to project '{field}' or leaked tableHex.");
            }
        });

        // 15. MCP tools/list Schema completeness (P2-2: specVersion default=1, step bounds/enums, $ref valid)
        test("Task130 / 15 MCP schema exposes specVersion default=1, transform bounds/enums and valid $ref", () =>
        {
            using var mcp = new Task031McpClient(NewDir("mcp-schema"));
            mcp.Initialize();
            var tools = mcp.Request("tools/list").GetProperty("result").GetProperty("tools");
            var verifyTool = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "bluebox_local_engine_verify_oracle");
            var specProps = verifyTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("spec").GetProperty("properties");
            var sv = specProps.GetProperty("specVersion");
            Require(sv.GetProperty("default").GetInt32() == 1, "specVersion schema missing default=1.");

            var dirItems = specProps.GetProperty("directoryTransforms").GetProperty("items");
            var stepProps = dirItems.GetProperty("properties");
            Require(stepProps.GetProperty("offset").GetProperty("minimum").GetInt32() == 0 &&
                stepProps.GetProperty("step").GetProperty("maximum").GetInt32() == 255 &&
                stepProps.GetProperty("shift").GetProperty("maximum").GetInt32() == 24 &&
                stepProps.GetProperty("delta").GetProperty("minimum").GetInt32() == -128 &&
                stepProps.GetProperty("delta").GetProperty("maximum").GetInt32() == 127 &&
                stepProps.GetProperty("bits").GetProperty("minimum").GetInt32() == 1 &&
                stepProps.GetProperty("bits").GetProperty("maximum").GetInt32() == 7 &&
                stepProps.GetProperty("indexBias").GetProperty("maximum").GetInt32() == 255 &&
                stepProps.GetProperty("indexStep").GetProperty("minimum").GetInt32() == 1 &&
                stepProps.GetProperty("width").GetProperty("enum").GetArrayLength() == 3,
                "Step numeric bounds/enums missing in MCP verify-oracle schema.");

            // payloadTransforms either has inline properties or valid $ref to directoryTransforms/items
            var payItems = specProps.GetProperty("payloadTransforms").GetProperty("items");
            Require(payItems.TryGetProperty("properties", out _) ||
                (payItems.TryGetProperty("$ref", out var r) && r.GetString()!.EndsWith("directoryTransforms/items", StringComparison.Ordinal)),
                "payloadTransforms items schema broken.");
            mcp.End();
        });
    }
}
