namespace BlueBox.Core;

internal static class LocalEngineDryRun
{
    private sealed record SchemaError(string Field, string Message);
    private sealed record MagicCheck(bool Matched, string Anchor, int Offset, string? ExpectedHex, string? ActualHex, string? Message);
    private sealed record DirectoryCheck(bool Readable, string? Message);
    private sealed record Sample(int Index, string Name, long? Offset, long StoredSize, int? DecodedSize, string? HeadHex,
        bool Verified, string? VerifiedKind, string? Error);

    internal static AgentResult Run(string sourcePackage, LocalEngineProposal proposal, int sampleLimit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.ExecutionKind is not ("declarative-archive" or "reader-route"))
            throw new ArgumentException("仅机械规则支持 dry-run，请使用 declarative-archive 或 reader-route。AI 配方请先用 local-engine preflight --recipe-kind ai-recipe 预检，人工复现后提请审核。", nameof(proposal));
        if (sampleLimit is < 1 or > AgentCommands.MaxLocalEngineDryRunSamples)
            throw new ArgumentException("sampleLimit 须为 1–32。", nameof(sampleLimit));

        string source = AgentPaths.Input(sourcePackage, directory: false);
        token.ThrowIfCancellationRequested();
        var samples = new List<Sample>(sampleLimit);
        var schemaError = CheckSchema(source, proposal);
        MagicCheck? magicCheck = null;
        DirectoryCheck? directoryCheck = null;
        if (schemaError != null)
            return Finish("修正规则字段后再次试跑。", schemaError.Field + "：" + schemaError.Message);

        FileStream stream;
        try { stream = File.OpenRead(source); }
        catch (Exception error) when (ReadFailure(error))
        {
            string message = "无法打开源封包：" + error.Message;
            magicCheck = ReportMagic(message, null);
            return Finish("确认源封包可读后再次试跑。", message);
        }
        using var file = stream;
        PeImageLayout? layout = null;
        string? actualHex = null;
        string? magicError;
        try { magicError = LocalEngineMagic.Check(file, proposal, ref layout, out actualHex); }
        catch (Exception error) when (ReadFailure(error)) { magicError = error.Message; }
        magicCheck = ReportMagic(magicError, actualHex);
        if (magicError != null)
            return Finish("按实测字节、锚点和偏移复核 magicHex。", magicError);

        var budget = new LocalArchiveSampleBudget(sampleLimit);
        try
        {
            var members = LocalEngineArchiveReader.ReadMembers(file, Path.GetDirectoryName(source)!, proposal, token, sampleLimit);
            foreach (var member in members.Take(sampleLimit))
                samples.Add(ReadSample(member, budget, token));
            directoryCheck = new(true, null);
        }
        catch (Exception error) when (ReadFailure(error))
        {
            samples.Clear();
            directoryCheck = new(false, error.Message);
            return Finish("核对目录起点、条目数和条目字段。", "目录：" + error.Message);
        }

        if (samples.Any(sample => sample.Error != null))
            return Finish("按样本的 error 核对条目范围、解压方式或载荷。", "一个或多个样本未能完整读取或验真。");
        if (!samples.Any(sample => sample.Verified))
            return Finish("核对样本名称与展开字节，直至至少一个载荷可验证。", "抽样范围内没有通过验真的媒体或文本。");
        return Finish("准备已核验的项目证据，再使用 local-engine propose 提交提案。");

        MagicCheck ReportMagic(string? message, string? actual) => new(message == null, proposal.MagicAnchor ?? "head",
            proposal.MagicOffset, proposal.MagicHex?.ToUpperInvariant(), actual, message);

        AgentResult Finish(string nextStep, string? warning = null)
        {
            int verifiedCount = samples.Count(sample => sample.Verified);
            int failedCount = samples.Count(sample => sample.Error != null);
            bool readyForProposal = schemaError == null && magicCheck?.Matched == true && directoryCheck?.Readable == true &&
                verifiedCount > 0 && failedCount == 0;
            return new(new
            {
                schemaValid = schemaError == null, schemaError, magicCheck, directoryCheck, samples,
                summary = new { sampledCount = samples.Count, verifiedCount, failedCount, readyForProposal, nextStep }
            }, readyForProposal ? 0 : 2, warning == null ? [] : [warning]);
        }
    }

    private static SchemaError? CheckSchema(string source, LocalEngineProposal proposal)
    {
        string field = "extensions";
        try
        {
            if (proposal.Extensions is not { Length: <= 32 } || proposal.Extensions.Any(ext => !LocalEngineVerifier.IsExtension(ext)))
                throw new InvalidDataException("扩展名须带点号，且最多声明 32 个有效扩展名。");
            if (proposal.Extensions.Length != 0 && !proposal.Extensions.Contains(Path.GetExtension(source), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("封包扩展名与规则不符。");
            LocalEngineArchiveReader.Validate(proposal, location => field = location);
            return null;
        }
        catch (InvalidDataException error) { return new(field, error.Message); }
    }

    private static Sample ReadSample(LocalArchiveMember member, LocalArchiveSampleBudget budget, CancellationToken token)
    {
        byte[]? bytes = null;
        if (member.ExpandedSize == 0) return Result(null, "条目的展开载荷为空。");
        if (!budget.Take(member.StoredSize, member.ExpandedSize)) return Result(null, "条目超过剩余抽样读取预算。");
        try
        {
            bytes = LocalEngineVerifier.ReplayBytes(member.Decode(), token);
            if (bytes.Length != member.ExpandedSize) throw new InvalidDataException("解出字节数与条目声明不符。");
            return Result(LocalEngineVerifier.VerifiedPayloadKind(member.Name, bytes, token), null);
        }
        catch (Exception error) when (ReadFailure(error)) { return Result(null, error.Message); }

        Sample Result(string? kind, string? error) => new(member.Index, member.Name, member.Offset, member.StoredSize, bytes?.Length,
            bytes == null ? null : Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 16))), kind != null, kind, error);
    }

    private static bool ReadFailure(Exception error) =>
        ExternalIntake.IsInputFailure(error) || error is InvalidOperationException;
}
