using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalEngineOracleCase
{
    public string Stage { get; init; } = "";
    public long? SourceOffset { get; init; }
    public int? SourceLength { get; init; }
    public string? InputHex { get; init; }
    public long? RelativePosition { get; init; }
    public int? ExpectedExpandedLength { get; init; }
    public string? ExpectedHex { get; init; }
    public string? ExpectedSha256 { get; init; }
    public int? ExpectedLength { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LocalEngineOracleRequest
{
    public DeclarativeArchiveSpec Spec { get; init; } = null!;
    public LocalEngineOracleCase[] Cases { get; init; } = null!;
}

internal static class LocalEngineOracleVerifier
{
    internal const int MaxCases = 8;
    internal const int MaxSliceInputBytes = 65536;
    internal const int MaxExpectedHexBytes = 65536;
    internal const long MaxCumulativeExpandedBytes = 256L << 20;
    private const int HeadPreviewBytes = 32;

    private sealed record CaseOutcome(int Index, string Stage, string InputSource, int InputLength, string InputSha256,
        int? ActualLength, string? ActualSha256, bool Matched,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FirstMismatchOffset,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedByteHex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActualByteHex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActualHeadHex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedHeadHex,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RelativePosition,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);

    internal static AgentResult Verify(string sourcePackage, DeclarativeArchiveSpec spec, LocalEngineOracleCase[] cases,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(sourcePackage))
            throw new ArgumentException("sourcePackage 不能为空。");
        if (spec == null)
            throw new ArgumentException("spec 不能为空。");
        if (cases is not { Length: >= 1 and <= MaxCases })
            throw new ArgumentException($"cases 须包含 1–{MaxCases} 条对拍用例。");

        string path;
        try { path = AgentPaths.Input(sourcePackage, directory: false); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException("源封包路径无效或不可访问。");
        }

        var preparedCases = ValidateCasesContract(cases);
        token.ThrowIfCancellationRequested();

        // Validate spec semantics before running cases; semantic errors return exit code 2 with schemaValid=false.
        string specErrorField = "declarativeSpec";
        try { DeclarativeArchiveReader.Validate(spec, field => specErrorField = field); }
        catch (InvalidDataException error)
        {
            return new AgentResult(new
            {
                verified = false,
                schemaValid = false,
                specError = new { field = specErrorField, message = error.Message },
                specVersion = spec.SpecVersion,
                specDigest = (string?)null,
                sourcePackageSha256Prefix = (string?)null,
                realSliceCaseCount = 0,
                stageCoverage = new { directory = false, payload = false },
                cases = Array.Empty<CaseOutcome>()
            }, 2, [specErrorField + "：" + error.Message]);
        }

        string specDigest = DeclarativeTransformPipeline.ComputeSpecDigest(spec);
        FileStream file;
        try
        {
            file = File.OpenRead(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return SourceFailure(spec.SpecVersion, specDigest, "source-unreadable");
        }

        using (file)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return SourceFailure(spec.SpecVersion, specDigest, "source-reparse-rejected");
                if (OperatingSystem.IsWindows() && ProbeSource.WindowsLinkCount(file.SafeFileHandle) != 1)
                    return SourceFailure(spec.SpecVersion, specDigest, "source-hardlink-rejected");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return SourceFailure(spec.SpecVersion, specDigest, "source-unreadable");
            }

            long fileLength;
            string sourceHashPrefix;
            try
            {
                fileLength = file.Length;
                sourceHashPrefix = HashFilePrefix(file, token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return SourceFailure(spec.SpecVersion, specDigest, "source-unreadable");
            }

            // Re-validate source slice bounds against actual file length (contract error -> ArgumentException).
            foreach (var item in preparedCases)
            {
                if (item.SourceOffset is long off && item.SourceLength is int len)
                {
                    if (off > fileLength || len > fileLength - off)
                        throw new ArgumentException($"用例 {item.Index} 的源封包切片范围越界。");
                }
            }

            // Resolve directoryStart once if any real directory slice needs it.
            long? directoryStart = null;
            string? directoryStartError = null;
            if (preparedCases.Any(c => c.Stage == "directory" && c.SourceOffset.HasValue))
            {
                try { directoryStart = DeclarativeArchiveReader.ResolveDirectoryStart(file, spec, out _); }
                catch (InvalidDataException) { directoryStartError = "directory-start-invalid"; }
                catch (IOException) { directoryStartError = "source-unreadable"; }
            }

            // Validate per-case stage + spec contract (e.g. compression requires expectedExpandedLength,
            // directory slice offset/alignment must match resolved directoryStart and cannot bypass failed resolution).
            var resolvedPositions = new long?[preparedCases.Count];
            for (int i = 0; i < preparedCases.Count; i++)
            {
                var c = preparedCases[i];
                if (c.Stage == "payload")
                {
                    if (spec.Compression != "none" && !c.ExpectedExpandedLength.HasValue)
                        throw new ArgumentException($"用例 {c.Index} 的压缩载荷缺少 expectedExpandedLength。");
                }
                else
                {
                    if (c.SourceOffset is long off)
                    {
                        if (!directoryStart.HasValue)
                        {
                            // Keep resolvedPositions[i] null so execution reports directoryStartError cleanly.
                            continue;
                        }
                        if (off < directoryStart.Value)
                            throw new ArgumentException($"用例 {c.Index} 的目录切片偏移小于目录起点。");

                        bool resetPerEntry = spec.SpecVersion == 2 && spec.DirectoryResetPerEntry == true;
                        if (!resetPerEntry)
                        {
                            long expectedRel = off - directoryStart.Value;
                            if (c.RelativePosition.HasValue && c.RelativePosition.Value != expectedRel)
                                throw new ArgumentException($"用例 {c.Index} 的 relativePosition 与目录起点不符。");
                            resolvedPositions[i] = expectedRel;
                        }
                        else if (spec.Entries.RecordSize is int recSize)
                        {
                            long expectedInRecord = (off - directoryStart.Value) % recSize;
                            if (expectedInRecord + c.SourceLength!.Value > recSize)
                                throw new ArgumentException($"用例 {c.Index} 在定长重置模式下的目录切片跨越记录边界。");
                            if (c.RelativePosition.HasValue && c.RelativePosition.Value != expectedInRecord)
                                throw new ArgumentException($"用例 {c.Index} 在定长重置模式下的 relativePosition 与记录对齐不符。");
                            resolvedPositions[i] = expectedInRecord;
                        }
                        else
                        {
                            resolvedPositions[i] = c.RelativePosition ?? 0;
                        }
                    }
                    else
                    {
                        resolvedPositions[i] = c.RelativePosition ?? 0;
                    }
                }
            }

            int realSliceCount = preparedCases.Count(c => c.SourceOffset.HasValue);
            bool dirRealCovered = preparedCases.Any(c => c.Stage == "directory" && c.SourceOffset.HasValue);
            bool payloadRealCovered = preparedCases.Any(c => c.Stage == "payload" && c.SourceOffset.HasValue);
            bool needsDirReal = DeclarativeTransformPipeline.HasDirectoryTransform(spec);
            bool needsPayloadReal = DeclarativeTransformPipeline.HasPayloadTransformOrCompression(spec);

            long cumulativeExpanded = 0;
            var outcomes = new List<CaseOutcome>(preparedCases.Count);
            for (int i = 0; i < preparedCases.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var c = preparedCases[i];
                string inputSource = c.SourceOffset.HasValue ? "source-slice" : "hex";
                byte[] inputBytes;
                if (c.SourceOffset is long off && c.SourceLength is int len)
                {
                    try { inputBytes = LocalEngineArchiveReader.ReadRange(file, off, len, token); }
                    catch (Exception error) when (error is IOException or InvalidDataException)
                    {
                        outcomes.Add(new(c.Index, c.Stage, inputSource, len, "", null, null, false,
                            null, null, null, null, HeadHex(c.ExpectedBytes), resolvedPositions[i], "source-unreadable"));
                        continue;
                    }
                }
                else
                {
                    inputBytes = (byte[])c.InputBytes!.Clone();
                }

                string inputSha = Convert.ToHexStringLower(SHA256.HashData(inputBytes));
                if (c.Stage == "directory" && !resolvedPositions[i].HasValue)
                {
                    outcomes.Add(new(c.Index, c.Stage, inputSource, inputBytes.Length, inputSha, null, null, false,
                        null, null, null, null, HeadHex(c.ExpectedBytes), null, directoryStartError ?? "directory-start-invalid"));
                    continue;
                }

                long projectedSize = c.Stage == "payload"
                    ? (c.ExpectedExpandedLength ?? inputBytes.Length)
                    : inputBytes.Length;
                if (projectedSize > LegacyCompression.MaxOutput || projectedSize > MaxCumulativeExpandedBytes - cumulativeExpanded)
                {
                    outcomes.Add(new(c.Index, c.Stage, inputSource, inputBytes.Length, inputSha, null, null, false,
                        null, null, null, null, HeadHex(c.ExpectedBytes), resolvedPositions[i], "budget-exceeded"));
                    continue;
                }

                byte[] actual;
                try
                {
                    if (c.Stage == "directory")
                    {
                        actual = (byte[])inputBytes.Clone();
                        DeclarativeTransformPipeline.TransformDirectorySlice(actual, spec, resolvedPositions[i]!.Value, token);
                    }
                    else
                    {
                        byte[] work = (byte[])inputBytes.Clone();
                        actual = DeclarativeTransformPipeline.DecodePayloadSlice(work, c.ExpectedExpandedLength, spec, token);
                    }
                }
                catch (Exception error) when (error is InvalidDataException or EndOfStreamException or FormatException or OverflowException or NotSupportedException)
                {
                    outcomes.Add(new(c.Index, c.Stage, inputSource, inputBytes.Length, inputSha, null, null, false,
                        null, null, null, null, HeadHex(c.ExpectedBytes), resolvedPositions[i], MapCaseError(c.Stage, spec.Compression, error)));
                    continue;
                }

                if (actual.Length > MaxCumulativeExpandedBytes - cumulativeExpanded)
                {
                    outcomes.Add(new(c.Index, c.Stage, inputSource, inputBytes.Length, inputSha, null, null, false,
                        null, null, null, null, HeadHex(c.ExpectedBytes), resolvedPositions[i], "budget-exceeded"));
                    continue;
                }
                cumulativeExpanded += actual.Length;

                string actualSha = Convert.ToHexStringLower(SHA256.HashData(actual));
                bool matched = true;
                int? mismatchOffset = null;
                string? expectedByte = null;
                string? actualByte = null;

                if (c.ExpectedBytes is { } expBytes)
                {
                    int common = Math.Min(expBytes.Length, actual.Length);
                    for (int b = 0; b < common; b++)
                    {
                        if (expBytes[b] != actual[b])
                        {
                            matched = false;
                            mismatchOffset = b;
                            expectedByte = expBytes[b].ToString("x2");
                            actualByte = actual[b].ToString("x2");
                            break;
                        }
                    }
                    if (matched && expBytes.Length != actual.Length)
                    {
                        matched = false;
                        mismatchOffset = common;
                        if (common < expBytes.Length) expectedByte = expBytes[common].ToString("x2");
                        if (common < actual.Length) actualByte = actual[common].ToString("x2");
                    }
                }
                if (c.ExpectedSha256 != null)
                {
                    if (actual.Length != c.ExpectedLength!.Value ||
                        !string.Equals(actualSha, c.ExpectedSha256, StringComparison.Ordinal))
                        matched = false;
                }

                outcomes.Add(new(c.Index, c.Stage, inputSource, inputBytes.Length, inputSha,
                    actual.Length, actualSha, matched, mismatchOffset, expectedByte, actualByte,
                    HeadHex(actual), HeadHex(c.ExpectedBytes),
                    c.Stage == "directory" ? resolvedPositions[i] : null, null));
            }

            var warnings = new List<string>();
            bool realCoverageOk = realSliceCount >= 1 &&
                (!needsDirReal || dirRealCovered) &&
                (!needsPayloadReal || payloadRealCovered);
            if (realSliceCount == 0)
                warnings.Add("至少需要 1 条来自源封包的真实切片用例，不能仅用合成 inputHex 完成对拍。");
            else
            {
                if (needsDirReal && !dirRealCovered)
                    warnings.Add("规则包含目录变换，至少需要 1 条 directory 阶段的真实源封包切片用例。");
                if (needsPayloadReal && !payloadRealCovered)
                    warnings.Add("规则包含载荷变换或压缩，至少需要 1 条 payload 阶段的真实源封包切片用例。");
            }

            bool allMatched = outcomes.Count == preparedCases.Count && outcomes.All(o => o.Matched && o.Error == null);
            bool verified = realCoverageOk && allMatched;
            if (!verified && warnings.Count == 0)
                warnings.Add("一个或多个对拍用例未通过字节或长度校验。");

            return new AgentResult(new
            {
                verified,
                schemaValid = true,
                specVersion = spec.SpecVersion,
                specDigest,
                sourcePackageSha256Prefix = sourceHashPrefix,
                realSliceCaseCount = realSliceCount,
                stageCoverage = new { directory = dirRealCovered, payload = payloadRealCovered },
                cases = outcomes
            }, verified ? 0 : 2, warnings);
        }
    }

    internal sealed record PreparedCase(int Index, string Stage, long? SourceOffset, int? SourceLength, byte[]? InputBytes,
        long? RelativePosition, int? ExpectedExpandedLength, byte[]? ExpectedBytes, string? ExpectedSha256, int? ExpectedLength);

    internal static List<PreparedCase> ValidateCasesContract(LocalEngineOracleCase[] cases)
    {
        var list = new List<PreparedCase>(cases.Length);
        for (int i = 0; i < cases.Length; i++)
        {
            var c = cases[i] ?? throw new ArgumentException($"用例 {i} 不能为空。");
            if (c.Stage is not ("directory" or "payload"))
                throw new ArgumentException($"用例 {i} 的 stage 须为 directory 或 payload。");

            bool hasSlice = c.SourceOffset.HasValue || c.SourceLength.HasValue;
            bool hasHex = c.InputHex != null;
            if (hasSlice == hasHex)
                throw new ArgumentException($"用例 {i} 须在 sourceOffset+sourceLength 与 inputHex 中二选一。");

            byte[]? inputBytes = null;
            if (hasSlice)
            {
                if (!c.SourceOffset.HasValue || !c.SourceLength.HasValue ||
                    c.SourceOffset.Value < 0 || c.SourceLength.Value is < 1 or > MaxSliceInputBytes)
                    throw new ArgumentException($"用例 {i} 的 sourceOffset 或 sourceLength 超出允许范围。");
            }
            else
            {
                inputBytes = DecodeHexStrict(c.InputHex!, 1, MaxSliceInputBytes, $"用例 {i} 的 inputHex");
            }

            if (c.RelativePosition is < 0)
                throw new ArgumentException($"用例 {i} 的 relativePosition 不能为负。");
            if (c.Stage == "directory" && c.ExpectedExpandedLength != null)
                throw new ArgumentException($"用例 {i} 的 directory 阶段不接受 expectedExpandedLength。");
            if (c.Stage == "payload" && c.RelativePosition != null)
                throw new ArgumentException($"用例 {i} 的 payload 阶段不接受 relativePosition。");
            if (c.ExpectedExpandedLength is < 1 or > LegacyCompression.MaxOutput)
                throw new ArgumentException($"用例 {i} 的 expectedExpandedLength 超出范围。");

            bool hasExpHex = c.ExpectedHex != null;
            bool hasExpSha = c.ExpectedSha256 != null || c.ExpectedLength != null;
            if (!hasExpHex && !hasExpSha)
                throw new ArgumentException($"用例 {i} 须至少提供 expectedHex 或 expectedSha256+expectedLength。");

            byte[]? expectedBytes = hasExpHex
                ? DecodeHexStrict(c.ExpectedHex!, 1, MaxExpectedHexBytes, $"用例 {i} 的 expectedHex")
                : null;
            string? expectedSha = null;
            int? expectedLen = null;
            if (hasExpSha)
            {
                if (c.ExpectedSha256 is not { Length: 64 } || !c.ExpectedSha256.All(char.IsAsciiHexDigit))
                    throw new ArgumentException($"用例 {i} 的 expectedSha256 须为 64 位十六进制摘要。");
                if (c.ExpectedLength is null or < 1 or > LegacyCompression.MaxOutput)
                    throw new ArgumentException($"用例 {i} 的 expectedLength 须为 1–{LegacyCompression.MaxOutput}。");
                expectedSha = c.ExpectedSha256.ToLowerInvariant();
                expectedLen = c.ExpectedLength.Value;
            }
            if (expectedBytes != null && expectedSha != null)
            {
                if (expectedBytes.Length != expectedLen!.Value ||
                    !string.Equals(Convert.ToHexStringLower(SHA256.HashData(expectedBytes)), expectedSha, StringComparison.Ordinal))
                    throw new ArgumentException($"用例 {i} 的 expectedHex 与 expectedSha256/expectedLength 自相矛盾。");
            }

            list.Add(new(i, c.Stage, c.SourceOffset, c.SourceLength, inputBytes, c.RelativePosition,
                c.ExpectedExpandedLength, expectedBytes, expectedSha, expectedLen));
        }
        return list;
    }

    private static byte[] DecodeHexStrict(string value, int minBytes, int maxBytes, string label)
    {
        if (value.Length % 2 != 0 || value.Length / 2 < minBytes || value.Length / 2 > maxBytes)
            throw new ArgumentException($"{label} 须为 {minBytes}–{maxBytes} 字节的偶数十六进制文本。");
        try { return Convert.FromHexString(value); }
        catch (FormatException) { throw new ArgumentException($"{label} 包含无效十六进制字符。"); }
    }

    private static string HashFilePrefix(FileStream file, CancellationToken token)
    {
        file.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        byte[] digest = hash.GetHashAndReset();
        return Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }

    private static string? HeadHex(byte[]? bytes) =>
        bytes == null ? null : Convert.ToHexStringLower(bytes.AsSpan(0, Math.Min(bytes.Length, HeadPreviewBytes)));

    private static string MapCaseError(string stage, string compression, Exception error)
    {
        if (stage == "payload" && compression == "none" && error is InvalidDataException &&
            error.Message.Contains("长度", StringComparison.Ordinal))
            return "length-mismatch";
        if (stage == "payload" && compression != "none")
            return "compression-failed";
        return "decode-failed";
    }

    private static AgentResult SourceFailure(int specVersion, string specDigest, string code) => new(new
    {
        verified = false,
        schemaValid = true,
        specVersion,
        specDigest,
        sourcePackageSha256Prefix = (string?)null,
        realSliceCaseCount = 0,
        stageCoverage = new { directory = false, payload = false },
        cases = Array.Empty<CaseOutcome>(),
        sourceError = code
    }, 2, [code]);
}
