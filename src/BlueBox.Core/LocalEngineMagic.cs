namespace BlueBox.Core;

internal static class LocalEngineMagic
{
    private const int MaxBytes = 64;

    internal static void Validate(LocalEngineProposal proposal, Action<string>? invalidField = null)
    {
        string? anchor = proposal.MagicAnchor;
        string? hex = proposal.MagicHex;
        if (anchor is not (null or "head" or "tail" or "pe-overlay"))
        {
            invalidField?.Invoke("magicAnchor");
            throw new InvalidDataException("magicAnchor 必须是 head、tail 或 pe-overlay。");
        }
        const string error = "提案魔数必须为 1 至 64 字节的十六进制，且偏移须符合所选锚点。";
        if (hex == null ? anchor is "tail" or "pe-overlay"
            : hex.Length < 2 || hex.Length > MaxBytes * 2 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit))
        {
            invalidField?.Invoke("magicHex");
            throw new InvalidDataException(error);
        }
        if (proposal.MagicOffset < 0 || (hex == null && proposal.MagicOffset != 0) ||
            (anchor == "tail" && proposal.MagicOffset < hex!.Length / 2))
        {
            invalidField?.Invoke("magicOffset");
            throw new InvalidDataException(error);
        }
    }

    internal static string? Check(FileStream source, LocalEngineProposal proposal, ref PeImageLayout? layout) =>
        Check(source, proposal, ref layout, captureActual: false, out _);

    internal static string? Check(FileStream source, LocalEngineProposal proposal, ref PeImageLayout? layout, out string? actualHex) =>
        Check(source, proposal, ref layout, captureActual: true, out actualHex);

    private static string? Check(FileStream source, LocalEngineProposal proposal, ref PeImageLayout? layout,
        bool captureActual, out string? actualHex)
    {
        actualHex = null;
        string? hex = proposal.MagicHex;
        if (hex == null || (proposal.MagicAnchor is null or "head") && proposal.MagicOffset == 0 &&
            hex.StartsWith("4D5A", StringComparison.OrdinalIgnoreCase))
        {
            if (Path.GetExtension(source.Name).ToLowerInvariant() is ".exe" or ".dll" ||
                (layout ??= PeImageLayout.Inspect(source)).HasValidHeader)
                return "可执行程序类封包请显式指定 magicAnchor: \"pe-overlay\" 或 \"tail\" 与实际封包签名，不能使用通用 MZ 文件头。";
            if (hex == null) return null;
        }

        byte[] bytes = Convert.FromHexString(hex);
        long length = source.Length;
        long offset = proposal.MagicOffset;
        switch (proposal.MagicAnchor)
        {
            case "tail":
                offset = length - offset;
                break;
            case "pe-overlay":
                long imageEnd = (layout ??= PeImageLayout.Inspect(source)).RawSectionEnd;
                if (imageEnd <= 0 || imageEnd >= length)
                    return "源封包没有有效的 PE Overlay。";
                if (offset > length - imageEnd - bytes.Length)
                    return "源封包魔数范围超出 PE Overlay。";
                offset += imageEnd;
                break;
        }
        if (offset < 0 || offset > length - bytes.Length)
            return "源封包魔数范围超出文件。";
        Span<byte> buffer = stackalloc byte[MaxBytes];
        var probe = buffer[..bytes.Length];
        source.Position = offset;
        source.ReadExactly(probe);
        if (captureActual) actualHex = Convert.ToHexString(probe);
        return probe.SequenceEqual(bytes) ? null : "源封包魔数与提案不一致。";
    }
}
