namespace BlueBox.Core;

// Read-only evidence for a single export. A matching witness says nothing about engine or archive coverage.
internal static class AgentMediaVerification
{
    internal static AgentResult Probe(string path, string mode, string? reference, long offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode == "manifest")
        {
            var report = IngestPreflight.Inspect(path, token);
            return new(report, report.DialogueReview?.CanProceed == false ? 2 : 0, report.Warnings)
                { Issues = report.DialogueReview?.Issues };
        }
        path = AgentPaths.Input(path, directory: false);
        if (reference != null)
        {
            reference = AgentPaths.Input(reference, directory: false);
            if (string.Equals(reference, path, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请提供独立的参照文件。");
        }
        return mode switch
        {
            "pixels" => Pixels(path, reference, token),
            "range" => Range(path, reference ?? throw new ArgumentException("range 需要 --reference 源文件。"), offset, token),
            _ => throw new ArgumentException("无效的核验模式。")
        };
    }

    private static AgentResult Range(string path, string reference, long offset, CancellationToken token)
    {
        using var source = File.OpenRead(reference);
        using var sample = File.OpenRead(path);
        long length = sample.Length;
        if (length == 0 || offset < 0 || offset > source.Length - length)
            throw new ArgumentException("样本为空或区段超出源文件范围。");
        source.Position = offset;
        ProbeSource.RequireDistinct(source,sample);
        long compared = 0;
        long? firstMismatch = CompareBytes(source,sample,new byte[65536],new byte[65536],token,ref compared);
        return new(new { mode = "range", path, reference, offset, length, firstMismatch, matches = firstMismatch == null,
            scope = "仅对照指定源区段的字节。未检查成员身份或音轨与台词的关联。" });
    }

    internal static long? CompareBytes(Stream source, Stream sample, byte[] a, byte[] b, CancellationToken token,
        ref long compared, System.Diagnostics.Stopwatch? timer = null)
    {
        long length = sample.Length;
        for (long position = 0; position < length; position += a.Length)
        {
            token.ThrowIfCancellationRequested();
            if (timer?.ElapsedMilliseconds >= 15_000) throw new TimeoutException();
            int count = (int)Math.Min(a.Length, length - position);
            sample.ReadExactly(a.AsSpan(0,count));
            source.ReadExactly(b.AsSpan(0,count));
            compared += count;
            if (a.AsSpan(0,count).SequenceEqual(b.AsSpan(0,count))) continue;
            int i = 0;
            while (a[i] == b[i]) i++;
            return position + i;
        }
        return null;
    }

    private static PgdRaster ReadPixels(Stream file, CancellationToken token)
    {
        if (file.Length is < 33 or > 64 * 1024 * 1024)
            throw new InvalidDataException("仅支持不超过 64 MiB 的有效静态 PNG。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return WrappedPictures.DecodePngPixels(bytes, token);
    }

    private static AgentResult Pixels(string path, string? reference, CancellationToken token)
    {
        const string mode = "pixels";
        using var exported = File.OpenRead(path);
        var image = ReadPixels(exported, token);
        if (reference == null)
            return new(new { mode, path, image.Width, image.Height, status = "unverified", difference = "unverified" },
                Warnings: ["没有可信参照。能打开图像仍不能确认颜色和透明度。"]);
        using var original = File.OpenRead(reference);
        ProbeSource.RequireDistinct(original,exported);
        var expected = ReadPixels(original, token);
        if (image.Width != expected.Width || image.Height != expected.Height)
            return new(new { mode, path, reference, image.Width, image.Height, referenceWidth = expected.Width,
                referenceHeight = expected.Height, status = "dimension-mismatch", difference = "dimensions", matches = false,
                scope = "尺寸不一致，未进行颜色或透明度比较。" });

        int differentPixels = 0, alphaMismatchPixels = 0, redBlueSwappedPixels = 0, colorMismatchPixels = 0;
        int? firstAlpha = null, firstColor = null;
        var a = image.Bgra;
        var b = expected.Bgra;
        for (int i = 0; i < a.Length; i += 4)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            bool alpha = a[i+3] != b[i+3];
            bool rgb = a[i] != b[i] || a[i+1] != b[i+1] || a[i+2] != b[i+2];
            if (alpha || rgb) differentPixels++;
            if (alpha) { alphaMismatchPixels++; firstAlpha ??= i / 4; }
            if (rgb) { colorMismatchPixels++; firstColor ??= i / 4; }
            if (rgb && a[i] == b[i+2] && a[i+1] == b[i+1] && a[i+2] == b[i]) redBlueSwappedPixels++;
        }
        bool matches = differentPixels == 0;
        string difference = (firstColor.HasValue, firstAlpha.HasValue) switch
        {
            (true, true) => "color-and-alpha",
            (true, false) => "color-only",
            (false, true) => "alpha-only",
            _ => "none"
        };
        object? Point(int? position) => position is int index
            ? new { x = index % image.Width, y = index / image.Width, alpha = a[index * 4 + 3], referenceAlpha = b[index * 4 + 3] }
            : null;
        return new(new { mode, path, reference, image.Width, image.Height, matches,
            status = matches ? "match" : "mismatch", differentPixels, colorMismatchPixels, alphaMismatchPixels, redBlueSwappedPixels,
            difference, firstAlphaMismatch = Point(firstAlpha), firstColorMismatch = Point(firstColor),
            scope = "只比较所给 PNG 解码后的像素。各类差异可能重叠。参照是否可信、图层是否完整仍需核对。" });
    }
}
