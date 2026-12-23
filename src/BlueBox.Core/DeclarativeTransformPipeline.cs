using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal static class DeclarativeTransformPipeline
{
    private const int SboxLength = 256;
    private const int CancelMask = 0xFFFF;
    private static readonly JsonSerializerOptions CanonicalJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static void ValidateTransforms(DeclarativeTransformStep[]? steps, string stageField, Action<string>? invalidField)
    {
        if (steps == null) return;
        if (steps.Length > DeclarativeArchiveSpec.MaxTransformsPerStage)
        {
            invalidField?.Invoke("declarativeSpec." + stageField);
            throw new InvalidDataException($"声明式变换步骤超过 {DeclarativeArchiveSpec.MaxTransformsPerStage} 项上限。");
        }
        for (int i = 0; i < steps.Length; i++)
        {
            string prefix = $"declarativeSpec.{stageField}[{i}]";
            var step = steps[i];
            if (step == null)
            {
                invalidField?.Invoke(prefix);
                throw new InvalidDataException("声明式变换步骤不能为空。");
            }
            ValidateStep(step, prefix, invalidField);
        }
    }

    internal static void ValidateCompressionParameters(DeclarativeCompressionParameters p, Action<string>? invalidField)
    {
        const string prefix = "declarativeSpec.compressionParameters";
        int window = p.WindowSize ?? 4096;
        if (p.WindowSize is int w && (w is < 32 or > 65536 || !BitOperations.IsPow2(w)))
        {
            invalidField?.Invoke(prefix + ".windowSize");
            throw new InvalidDataException("LZSS 窗口大小须为 32–65536 的 2 的幂。");
        }
        if (p.RingStart is int rs && (rs < 0 || rs >= window))
        {
            invalidField?.Invoke(prefix + ".ringStart");
            throw new InvalidDataException("LZSS 环形字典起点超出窗口范围。");
        }
        if (p.FillByte is int fb && fb is < 0 or > 255)
        {
            invalidField?.Invoke(prefix + ".fillByte");
            throw new InvalidDataException("LZSS 填充字节须为 0–255。");
        }
    }

    internal static bool HasDirectoryTransform(DeclarativeArchiveSpec spec) =>
        spec.SpecVersion == 1 ? !string.IsNullOrEmpty(spec.DirectoryXorHex) : spec.DirectoryTransforms is { Length: > 0 };

    internal static bool HasPayloadTransformOrCompression(DeclarativeArchiveSpec spec) =>
        spec.Compression != "none" ||
        (spec.SpecVersion == 1 ? !string.IsNullOrEmpty(spec.PayloadXorHex) : spec.PayloadTransforms is { Length: > 0 });

    internal static bool HasSbox(DeclarativeArchiveSpec spec, out string? stageField)
    {
        if (spec.DirectoryTransforms?.Any(IsSbox) == true)
        {
            stageField = "declarativeSpec.directoryTransforms";
            return true;
        }
        if (spec.PayloadTransforms?.Any(IsSbox) == true)
        {
            stageField = "declarativeSpec.payloadTransforms";
            return true;
        }
        stageField = null;
        return false;
    }

    internal static bool IsSbox(DeclarativeTransformStep? step) =>
        step != null && (step.Kind is "sbox-xor" or "sbox-sub" || step.TableHex != null);

    internal static DirectoryTransformSession CreateDirectorySession(DeclarativeArchiveSpec spec) => new(spec);

    internal sealed class DirectoryTransformSession
    {
        private readonly byte[]? v1Key;
        private readonly CompiledStep[]? v2Steps;

        private sealed class CompiledStep
        {
            internal required DeclarativeTransformStep Step;
            internal byte[]? Bytes;
            internal bool HasLcgCursor;
            internal long NextBytePos;
            internal ulong CachedBlock;
            internal uint CachedState;
        }

        internal DirectoryTransformSession(DeclarativeArchiveSpec spec)
        {
            if (spec.SpecVersion == 1)
            {
                byte[] key = LocalEngineArchiveReader.ParseHex(spec.DirectoryXorHex, "directoryXorHex");
                if (key.Length > 0) v1Key = key;
            }
            else if (spec.DirectoryTransforms is { Length: > 0 } steps)
            {
                v2Steps = new CompiledStep[steps.Length];
                for (int i = 0; i < steps.Length; i++)
                {
                    var s = steps[i];
                    byte[]? bytes = s.Kind switch
                    {
                        "xor-const" => Convert.FromHexString(s.KeyHex!),
                        "sbox-xor" or "sbox-sub" => Convert.FromHexString(s.TableHex!),
                        _ => null
                    };
                    v2Steps[i] = new CompiledStep { Step = s, Bytes = bytes };
                }
            }
        }

        internal void Transform(Span<byte> buffer, long relativePosition, CancellationToken token)
        {
            if (relativePosition < 0) throw new InvalidDataException("目录变换偏移无效。");
            if (buffer.IsEmpty) return;
            if (v1Key != null)
            {
                LocalEngineArchiveReader.ApplyXor(buffer, v1Key, token, (int)(relativePosition % v1Key.Length));
                return;
            }
            if (v2Steps == null) return;
            for (int i = 0; i < v2Steps.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var compiled = v2Steps[i];
                var step = compiled.Step;
                switch (step.Kind)
                {
                    case "xor-const":
                        ApplyXorConstBytes(buffer, compiled.Bytes!, step.Offset ?? 0, relativePosition, token);
                        break;
                    case "xor-rolling":
                        ApplyXorRolling(buffer, step, relativePosition, token);
                        break;
                    case "xor-lcg":
                        ApplyXorLcgCached(buffer, compiled, relativePosition, token);
                        break;
                    case "add-sub":
                        ApplyAddSub(buffer, (sbyte)step.Delta!.Value, token);
                        break;
                    case "rot-bits":
                        ApplyRotBits(buffer, step.Bits!.Value, step.Direction == "left", token);
                        break;
                    case "sbox-xor":
                        ApplySboxXorBytes(buffer, compiled.Bytes!, step.IndexBias ?? 0, step.IndexStep ?? 1, relativePosition, token);
                        break;
                    case "sbox-sub":
                        ApplySboxSubBytes(buffer, compiled.Bytes!, token);
                        break;
                    default:
                        throw new InvalidDataException("未登记的声明式变换类型：" + step.Kind);
                }
            }
        }

        private static void ApplyXorLcgCached(Span<byte> buffer, CompiledStep compiled, long baseOffset, CancellationToken token)
        {
            var step = compiled.Step;
            uint seed = step.Seed!.Value;
            uint mul = step.Mul!.Value;
            uint inc = step.Inc!.Value;
            int width = step.Width ?? 1;
            bool before = (step.UpdateOrder ?? "before") == "before";

            if (width == 1)
            {
                int shift = step.Shift ?? 16;
                uint state = compiled.HasLcgCursor && compiled.NextBytePos == baseOffset
                    ? compiled.CachedState
                    : AdvanceLcg(seed, mul, inc, (ulong)baseOffset + (before ? 1UL : 0UL));
                for (int i = 0; i < buffer.Length; i++)
                {
                    if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
                    buffer[i] ^= (byte)(state >> shift);
                    state = unchecked(state * mul + inc);
                }
                compiled.HasLcgCursor = true;
                compiled.NextBytePos = baseOffset + buffer.Length;
                compiled.CachedState = state;
                return;
            }

            ulong block = (ulong)(baseOffset / 4);
            int lane = (int)(baseOffset & 3);
            uint blockState = compiled.HasLcgCursor && compiled.CachedBlock == block
                ? compiled.CachedState
                : AdvanceLcg(seed, mul, inc, block + (before ? 1UL : 0UL));
            for (int i = 0; i < buffer.Length; i++)
            {
                if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
                buffer[i] ^= (byte)(blockState >> (lane * 8));
                if (++lane == 4)
                {
                    lane = 0;
                    block++;
                    blockState = unchecked(blockState * mul + inc);
                }
            }
            compiled.HasLcgCursor = true;
            compiled.CachedBlock = block;
            compiled.CachedState = blockState;
        }
    }

    internal static void TransformDirectorySlice(Span<byte> buffer, DeclarativeArchiveSpec spec,
        long relativePosition, CancellationToken token)
    {
        if (relativePosition < 0) throw new InvalidDataException("目录变换偏移无效。");
        if (buffer.IsEmpty) return;
        if (spec.SpecVersion == 1)
        {
            byte[] key = LocalEngineArchiveReader.ParseHex(spec.DirectoryXorHex, "directoryXorHex");
            if (key.Length > 0)
                LocalEngineArchiveReader.ApplyXor(buffer, key, token, (int)(relativePosition % key.Length));
            return;
        }
        if (spec.DirectoryTransforms is { Length: > 0 } steps)
            TransformBytes(buffer, steps, relativePosition, token);
    }

    internal static byte[] DecodePayloadSlice(byte[] stored, int? expectedExpandedLength,
        DeclarativeArchiveSpec spec, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (spec.SpecVersion == 1)
        {
            byte[] key = LocalEngineArchiveReader.ParseHex(spec.PayloadXorHex, "payloadXorHex");
            if (key.Length > 0) LocalEngineArchiveReader.ApplyXor(stored, key, token);
        }
        else if (spec.PayloadTransforms is { Length: > 0 } steps)
        {
            TransformBytes(stored, steps, 0, token);
        }

        if (spec.Compression == "none")
        {
            if (expectedExpandedLength.HasValue && expectedExpandedLength.Value != stored.Length)
                throw new InvalidDataException("未压缩载荷长度与预期展开长度不符。");
            return stored;
        }
        if (!expectedExpandedLength.HasValue)
            throw new InvalidDataException("压缩载荷缺少预期展开长度。");
        return Expand(stored, expectedExpandedLength.Value, spec.Compression, spec.CompressionParameters, token);
    }

    internal static void TransformBytes(Span<byte> buffer, IReadOnlyList<DeclarativeTransformStep> steps,
        long baseOffset, CancellationToken token)
    {
        if (baseOffset < 0) throw new InvalidDataException("变换基准偏移不能为负。");
        if (buffer.IsEmpty || steps.Count == 0) return;

        for (int s = 0; s < steps.Count; s++)
        {
            token.ThrowIfCancellationRequested();
            var step = steps[s];
            switch (step.Kind)
            {
                case "xor-const":
                    ApplyXorConst(buffer, step, baseOffset, token);
                    break;
                case "xor-rolling":
                    ApplyXorRolling(buffer, step, baseOffset, token);
                    break;
                case "xor-lcg":
                    ApplyXorLcg(buffer, step, baseOffset, token);
                    break;
                case "add-sub":
                    ApplyAddSub(buffer, (sbyte)step.Delta!.Value, token);
                    break;
                case "rot-bits":
                    ApplyRotBits(buffer, step.Bits!.Value, step.Direction == "left", token);
                    break;
                case "sbox-xor":
                    ApplySboxXor(buffer, step, baseOffset, token);
                    break;
                case "sbox-sub":
                    ApplySboxSub(buffer, step, token);
                    break;
                default:
                    throw new InvalidDataException("未登记的声明式变换类型：" + step.Kind);
            }
        }
    }

    internal static byte[] Expand(byte[] stored, int length, string codec,
        DeclarativeCompressionParameters? lzssParams, CancellationToken token)
    {
        if (codec == "none") return stored;
        if (codec == "zstd")
        {
            byte[] output = new byte[length];
            LegacyCompression.Zstandard(stored, output, token);
            return output;
        }
        if (codec == "lzss")
        {
            int window = lzssParams?.WindowSize ?? 4096;
            int ringStart = lzssParams?.RingStart ?? Math.Min(0xFEE, window - 1);
            byte fill = (byte)(lzssParams?.FillByte ?? 0);
            bool posThenLen = lzssParams?.PositionThenLength ?? false;
            bool completeStream = lzssParams?.CompleteStream ?? true;
            return LegacyCompression.Lzss(stored, token, length, fill: fill, ringStart: ringStart,
                budget: LegacyCompression.MaxOutput, positionThenLength: posThenLen, windowSize: window,
                stopAtExpected: true, preset: default, completeStream: completeStream);
        }
        return LegacyCompression.DecodeStream(stored, codec, length, token);
    }

    internal static string ComputeSpecDigest(DeclarativeArchiveSpec spec)
    {
        var normalized = new
        {
            specVersion = spec.SpecVersion,
            byteOrder = spec.ByteOrder,
            count = spec.Count,
            directoryOffset = spec.DirectoryOffset,
            directoryOffsetField = spec.DirectoryOffsetField,
            directoryOffsetFromEnd = spec.DirectoryOffsetFromEnd,
            entries = spec.Entries,
            payloadOffsetBase = spec.PayloadOffsetBase,
            directoryXorHex = string.IsNullOrEmpty(spec.DirectoryXorHex) ? null : spec.DirectoryXorHex.ToLowerInvariant(),
            payloadXorHex = string.IsNullOrEmpty(spec.PayloadXorHex) ? null : spec.PayloadXorHex.ToLowerInvariant(),
            directoryTransforms = spec.DirectoryTransforms is { Length: > 0 } dt ? dt.Select(NormalizeStep).ToArray() : null,
            directoryResetPerEntry = spec.SpecVersion == 2 ? (bool?)(spec.DirectoryResetPerEntry ?? false) : null,
            payloadTransforms = spec.PayloadTransforms is { Length: > 0 } pt ? pt.Select(NormalizeStep).ToArray() : null,
            compression = spec.Compression,
            compressionParameters = spec.SpecVersion == 2 && spec.Compression == "lzss"
                ? NormalizeLzss(spec.CompressionParameters) : null
        };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(normalized, CanonicalJson);
        return Convert.ToHexStringLower(SHA256.HashData(json));
    }

    private static object NormalizeLzss(DeclarativeCompressionParameters? p)
    {
        int window = p?.WindowSize ?? 4096;
        return new
        {
            windowSize = window,
            ringStart = p?.RingStart ?? Math.Min(0xFEE, window - 1),
            fillByte = p?.FillByte ?? 0,
            positionThenLength = p?.PositionThenLength ?? false,
            completeStream = p?.CompleteStream ?? true
        };
    }

    private static object NormalizeStep(DeclarativeTransformStep s) => s.Kind switch
    {
        "xor-const" => new { kind = s.Kind, keyHex = s.KeyHex!.ToLowerInvariant(), offset = s.Offset ?? 0 },
        "xor-rolling" => new { kind = s.Kind, seed = s.Seed!.Value, step = s.Step!.Value, mode = s.Mode ?? "add" },
        "xor-lcg" => (s.Width ?? 1) == 4
            ? (object)new { kind = s.Kind, seed = s.Seed!.Value, mul = s.Mul!.Value, inc = s.Inc!.Value, width = 4, updateOrder = s.UpdateOrder ?? "before" }
            : new { kind = s.Kind, seed = s.Seed!.Value, mul = s.Mul!.Value, inc = s.Inc!.Value, shift = s.Shift ?? 16, width = 1, updateOrder = s.UpdateOrder ?? "before" },
        "add-sub" => new { kind = s.Kind, delta = s.Delta!.Value },
        "rot-bits" => new { kind = s.Kind, bits = s.Bits!.Value, direction = s.Direction! },
        "sbox-xor" => new { kind = s.Kind, tableHex = s.TableHex!.ToLowerInvariant(), indexBias = s.IndexBias ?? 0, indexStep = s.IndexStep ?? 1 },
        "sbox-sub" => new { kind = s.Kind, tableHex = s.TableHex!.ToLowerInvariant() },
        _ => new { kind = s.Kind }
    };

    private static void ValidateStep(DeclarativeTransformStep s, string prefix, Action<string>? invalidField)
    {
        InvalidDataException Fail(string field, string message)
        {
            invalidField?.Invoke(prefix + "." + field);
            return new(message);
        }

        void RejectAllExcept(params string[] allowed)
        {
            static bool Has(string[] list, string name) => list.Contains(name, StringComparer.Ordinal);
            if (s.KeyHex != null && !Has(allowed, "keyHex")) throw Fail("keyHex", "当前变换类型不支持 keyHex。");
            if (s.Offset != null && !Has(allowed, "offset")) throw Fail("offset", "当前变换类型不支持 offset。");
            if (s.Seed != null && !Has(allowed, "seed")) throw Fail("seed", "当前变换类型不支持 seed。");
            if (s.Step != null && !Has(allowed, "step")) throw Fail("step", "当前变换类型不支持 step。");
            if (s.Mode != null && !Has(allowed, "mode")) throw Fail("mode", "当前变换类型不支持 mode。");
            if (s.Mul != null && !Has(allowed, "mul")) throw Fail("mul", "当前变换类型不支持 mul。");
            if (s.Inc != null && !Has(allowed, "inc")) throw Fail("inc", "当前变换类型不支持 inc。");
            if (s.Shift != null && !Has(allowed, "shift")) throw Fail("shift", "当前变换类型不支持 shift。");
            if (s.Width != null && !Has(allowed, "width")) throw Fail("width", "当前变换类型不支持 width。");
            if (s.UpdateOrder != null && !Has(allowed, "updateOrder")) throw Fail("updateOrder", "当前变换类型不支持 updateOrder。");
            if (s.Delta != null && !Has(allowed, "delta")) throw Fail("delta", "当前变换类型不支持 delta。");
            if (s.Bits != null && !Has(allowed, "bits")) throw Fail("bits", "当前变换类型不支持 bits。");
            if (s.Direction != null && !Has(allowed, "direction")) throw Fail("direction", "当前变换类型不支持 direction。");
            if (s.TableHex != null && !Has(allowed, "tableHex")) throw Fail("tableHex", "当前变换类型不支持 tableHex。");
            if (s.IndexBias != null && !Has(allowed, "indexBias")) throw Fail("indexBias", "当前变换类型不支持 indexBias。");
            if (s.IndexStep != null && !Has(allowed, "indexStep")) throw Fail("indexStep", "当前变换类型不支持 indexStep。");
        }

        switch (s.Kind)
        {
            case "xor-const":
                RejectAllExcept("keyHex", "offset");
                if (string.IsNullOrEmpty(s.KeyHex)) throw Fail("keyHex", "xor-const 缺少 keyHex。");
                invalidField?.Invoke(prefix + ".keyHex");
                if (LocalEngineArchiveReader.ParseHex(s.KeyHex, "keyHex").Length == 0)
                    throw Fail("keyHex", "xor-const 的 keyHex 不能为空。");
                if (s.Offset is < 0) throw Fail("offset", "xor-const 的 offset 不能为负。");
                break;

            case "xor-rolling":
                RejectAllExcept("seed", "step", "mode");
                if (s.Seed is null or > 255) throw Fail("seed", "xor-rolling 的 seed 须为 0–255。");
                if (s.Step is null or < 0 or > 255) throw Fail("step", "xor-rolling 的 step 须为 0–255。");
                if (s.Mode is not (null or "add" or "sub")) throw Fail("mode", "xor-rolling 的 mode 须为 add 或 sub。");
                break;

            case "xor-lcg":
                RejectAllExcept("seed", "mul", "inc", "shift", "width", "updateOrder");
                if (s.Seed == null) throw Fail("seed", "xor-lcg 缺少 seed。");
                if (s.Mul == null) throw Fail("mul", "xor-lcg 缺少 mul。");
                if (s.Inc == null) throw Fail("inc", "xor-lcg 缺少 inc。");
                int width = s.Width ?? 1;
                if (width is not (1 or 4)) throw Fail("width", "xor-lcg 的 width 须为 1 或 4。");
                if (width == 4)
                {
                    if (s.Shift != null) throw Fail("shift", "xor-lcg 在 width=4 时不接受 shift。");
                }
                else if (s.Shift is < 0 or > 24) throw Fail("shift", "xor-lcg 的 shift 须为 0–24。");
                if (s.UpdateOrder is not (null or "before" or "after"))
                    throw Fail("updateOrder", "xor-lcg 的 updateOrder 须为 before 或 after。");
                break;

            case "add-sub":
                RejectAllExcept("delta");
                if (s.Delta is null or 0 or < -128 or > 127)
                    throw Fail("delta", "add-sub 的 delta 须为 -128–127 且非 0。");
                break;

            case "rot-bits":
                RejectAllExcept("bits", "direction");
                if (s.Bits is null or < 1 or > 7) throw Fail("bits", "rot-bits 的 bits 须为 1–7。");
                if (s.Direction is not ("left" or "right"))
                    throw Fail("direction", "rot-bits 的 direction 须为 left 或 right。");
                break;

            case "sbox-xor":
                RejectAllExcept("tableHex", "indexBias", "indexStep");
                ValidateTableHex(s.TableHex, prefix, invalidField);
                if (s.IndexBias is < 0 or > 255) throw Fail("indexBias", "sbox-xor 的 indexBias 须为 0–255。");
                if (s.IndexStep is < 1 or > 255) throw Fail("indexStep", "sbox-xor 的 indexStep 须为 1–255。");
                break;

            case "sbox-sub":
                RejectAllExcept("tableHex");
                ValidateTableHex(s.TableHex, prefix, invalidField);
                break;

            default:
                throw Fail("kind", "未登记的声明式变换类型。");
        }
    }

    private static byte[] ValidateTableHex(string? tableHex, string prefix, Action<string>? invalidField)
    {
        if (tableHex is not { Length: SboxLength * 2 })
        {
            invalidField?.Invoke(prefix + ".tableHex");
            throw new InvalidDataException("S-Box tableHex 须为精确 256 字节（512 个十六进制字符）。");
        }
        try { return Convert.FromHexString(tableHex); }
        catch (FormatException error)
        {
            invalidField?.Invoke(prefix + ".tableHex");
            throw new InvalidDataException("S-Box tableHex 不是有效的十六进制字符串。", error);
        }
    }

    private static void ApplyXorConst(Span<byte> buffer, DeclarativeTransformStep step, long baseOffset, CancellationToken token) =>
        ApplyXorConstBytes(buffer, Convert.FromHexString(step.KeyHex!), step.Offset ?? 0, baseOffset, token);

    private static void ApplyXorConstBytes(Span<byte> buffer, byte[] key, int stepOffset, long baseOffset, CancellationToken token)
    {
        int keyLen = key.Length;
        long pos = baseOffset % keyLen;
        long off = stepOffset % keyLen;
        int idx = (int)((pos + off) % keyLen);
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] ^= key[idx];
            if (++idx == keyLen) idx = 0;
        }
    }

    private static void ApplyXorRolling(Span<byte> buffer, DeclarativeTransformStep step, long baseOffset, CancellationToken token)
    {
        byte seed = (byte)step.Seed!.Value;
        byte delta = (byte)step.Step!.Value;
        bool sub = step.Mode == "sub";
        byte posByte = (byte)(baseOffset & 0xFF);
        byte mask = sub
            ? unchecked((byte)(seed - (byte)(posByte * delta)))
            : unchecked((byte)(seed + (byte)(posByte * delta)));
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] ^= mask;
            mask = sub ? unchecked((byte)(mask - delta)) : unchecked((byte)(mask + delta));
        }
    }

    /// <summary>
    /// Evaluates f^n(seed) in O(log n) where f(s) = (s * mul + inc) mod 2^32,
    /// using binary exponentiation of the affine map (a, b) -> (a*s + b).
    /// </summary>
    internal static uint AdvanceLcg(uint seed, uint mul, uint inc, ulong steps)
    {
        uint accA = 1;
        uint accB = 0;
        uint curA = mul;
        uint curB = inc;
        ulong n = steps;
        while (n != 0)
        {
            if ((n & 1) != 0)
            {
                // compose cur after acc: cur(acc(s)) = curA * (accA*s + accB) + curB
                accB = unchecked(curA * accB + curB);
                accA = unchecked(curA * accA);
            }
            curB = unchecked(curA * curB + curB);
            curA = unchecked(curA * curA);
            n >>= 1;
        }
        return unchecked(accA * seed + accB);
    }

    private static void ApplyXorLcg(Span<byte> buffer, DeclarativeTransformStep step, long baseOffset, CancellationToken token)
    {
        uint seed = step.Seed!.Value;
        uint mul = step.Mul!.Value;
        uint inc = step.Inc!.Value;
        int width = step.Width ?? 1;
        bool before = (step.UpdateOrder ?? "before") == "before";

        if (width == 1)
        {
            int shift = step.Shift ?? 16;
            ulong initialSteps = (ulong)baseOffset + (before ? 1UL : 0UL);
            uint state = AdvanceLcg(seed, mul, inc, initialSteps);
            for (int i = 0; i < buffer.Length; i++)
            {
                if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
                buffer[i] ^= (byte)(state >> shift);
                state = unchecked(state * mul + inc);
            }
            return;
        }

        // width == 4: block = pos / 4, byte index within block = pos % 4 (little-endian).
        ulong block = (ulong)(baseOffset / 4);
        int lane = (int)(baseOffset & 3);
        uint blockState = AdvanceLcg(seed, mul, inc, block + (before ? 1UL : 0UL));
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] ^= (byte)(blockState >> (lane * 8));
            if (++lane == 4)
            {
                lane = 0;
                blockState = unchecked(blockState * mul + inc);
            }
        }
    }

    private static void ApplyAddSub(Span<byte> buffer, sbyte delta, CancellationToken token)
    {
        byte d = unchecked((byte)delta);
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] = unchecked((byte)(buffer[i] + d));
        }
    }

    private static void ApplyRotBits(Span<byte> buffer, int bits, bool left, CancellationToken token)
    {
        int other = 8 - bits;
        if (left)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
                byte b = buffer[i];
                buffer[i] = (byte)((b << bits) | (b >> other));
            }
        }
        else
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
                byte b = buffer[i];
                buffer[i] = (byte)((b >> bits) | (b << other));
            }
        }
    }

    private static void ApplySboxXor(Span<byte> buffer, DeclarativeTransformStep step, long baseOffset, CancellationToken token) =>
        ApplySboxXorBytes(buffer, Convert.FromHexString(step.TableHex!), step.IndexBias ?? 0, step.IndexStep ?? 1, baseOffset, token);

    private static void ApplySboxXorBytes(Span<byte> buffer, byte[] table, int bias, int stride, long baseOffset, CancellationToken token)
    {
        int idx = (int)(((baseOffset & 0xFF) * stride + bias) & 0xFF);
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] ^= table[idx];
            idx = (idx + stride) & 0xFF;
        }
    }

    private static void ApplySboxSub(Span<byte> buffer, DeclarativeTransformStep step, CancellationToken token) =>
        ApplySboxSubBytes(buffer, Convert.FromHexString(step.TableHex!), token);

    private static void ApplySboxSubBytes(Span<byte> buffer, byte[] table, CancellationToken token)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & CancelMask) == 0) token.ThrowIfCancellationRequested();
            buffer[i] = table[buffer[i]];
        }
    }
}
