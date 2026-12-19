using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static string? CanonicalTag(string tag) =>
        Readers.Select(reader => reader.Key).FirstOrDefault(key => key.Equals(tag, StringComparison.OrdinalIgnoreCase));

    internal static bool RequiresCompanion(string tag) => tag is
        "BIZ" or "GIZ/2" or "CBM" or "WBM/HYPATIA" or "DREF" or "CRXD" or "IPT" or "DZI" or
        "DIF/MnV" or "DPO" or "TXT/uGOS" or "FG/FWEI";

    internal static PgdRaster DecodeStandalone(byte[] source, string tag, string name, CancellationToken token)
    {
        Need(source.Length is > 0 and <= MaxBytes);
        token.ThrowIfCancellationRequested();
        if (RequiresCompanion(tag) || tag == "LSG" && source.Length >= 12 && I(source, 8) == 8)
            throw new InvalidDataException(tag + " 需要伴随图像或调色板，请使用原目录的扫描和提取入口。");

        if (tag == "TLG") return TlgImage.Decode(source, MaxPixels, token);
        if (tag is "PGD/00_C" or "PGD/11_C" or "PGD/TGA")
        {
            Need(PgdDecoder.ClassicTag(source) == tag);
            return PgdDecoder.DecodeClassic(source, tag, token, MaxPixels);
        }
        string extension = Path.GetExtension(name).ToLowerInvariant();
        string probeExtension = tag switch
        {
            "GPX" => ".gpx",
            "SGF/SOLFA" => ".sgf",
            "PAC/PLANTECH/IMAGE" => ".pac",
            _ => extension
        };
        if (Candidate(source, probeExtension, source.Length) != tag &&
            (probeExtension.Length == 0 || Candidate(source, "", source.Length) != tag))
            throw new InvalidDataException("文件结构与专用图像解码标识不符：" + tag);
        if (tag == "TIFF") return DecodeTiff(source, token, singleRaster: true);

        bool multiple = tag switch
        {
            "ABM" => source.Length >= 60 && U(source, 28) == 1 && U(source, 58) > 1,
            "MGR" => U(source, 0) > 1,
            "WIP" => U(source, 4) > 1,
            "CP3" => I(source, 8) > 1,
            _ => false
        };
        if (multiple) throw MultipleRasters();

        var (body, ext) = tag switch
        {
            "GAL" => ReadLiveMakerGal(source, token, singleRaster: true),
            "GAL/X200" => ReadLiveMakerGalX(source, token, singleRaster: true),
            "MNG" => ReadFirstMngPicture(source, token, singleRaster: true),
            "S25" => ReadRioStill(source, token, singleRaster: true),
            "TAN" => ReadTanStill(source, token, singleRaster: true),
            "CHR" => ReadGameSystemPicture(source, token, singleRaster: true),
            "CHR/TIGERMAN" => StandaloneTigerman(source, token),
            "DCF" => ReadAliceDcf(source, null, token),
            "GDT" => StandaloneGdt(source),
            "LMG" => ReadLmg(source, name, token),
            "BJR" => ReadLeafBjr(source, name, token),
            _ => Restore(source, tag, extension, token)
        };
        if (ext == ".png")
        {
            Need(body.Length >= 33);
            _ = PixelCount(BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(20)));
            RejectAnimatedPng(body, token);
            return WrappedPictures.DecodePngPixels(body, token);
        }

        var (width, height) = ext switch
        {
            ".bmp" => WrappedPictures.BitmapDimensions(body),
            ".jpg" => HgJpeg.Dimensions(body),
            _ => throw new InvalidDataException("无法核验专用图像解码产物。")
        };
        _ = PixelCount(width, height);
        token.ThrowIfCancellationRequested();
        return new() { Width = width, Height = height, Bgra = HgJpeg.Decode(body, width, height) };
    }

    private static InvalidDataException MultipleRasters() =>
        new("文件含多个帧或图层，无法验证为单一完整图像。请使用原目录的扫描和提取入口。");

    private static (byte[] Body, string Ext) StandaloneGdt(byte[] source)
    {
        var restored = ReadGdt(source, out _, out _, out string? baseline);
        if (baseline != null) throw new InvalidDataException("GDT 差分图像需要伴随基底。");
        return restored;
    }

    private static (byte[] Body, string Ext) StandaloneTigerman(byte[] source, CancellationToken token)
    {
        int start = I(source, 0), size = I(source, 4);
        Need(start >= 12 && size >= 16 && start <= source.Length - size);
        for (int at = 12; at <= start - 36; at += 36)
        {
            token.ThrowIfCancellationRequested();
            if (I(source, at) != 0) throw MultipleRasters();
        }
        return DecodeZit(source.AsSpan(start, size), token);
    }

    private static void RejectAnimatedPng(ReadOnlySpan<byte> png, CancellationToken token)
    {
        for (int at = 8; at <= png.Length - 12;)
        {
            token.ThrowIfCancellationRequested();
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png[at..]);
            if (length > png.Length - at - 12) break; // The full PNG validator reports invalid chunk boundaries.
            var type = png.Slice(at + 4, 4);
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                throw MultipleRasters();
            if (type.SequenceEqual("IEND"u8)) break;
            at += 12 + (int)length;
        }
    }
}
