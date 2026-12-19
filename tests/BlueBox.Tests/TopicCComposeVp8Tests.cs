using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCComposeVp8Tests
{
    // Same small WebP fixtures as WebpFolderTests. Exercise the in-process path without preview tools.
    private const string Static = "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=";
    private const string Alpha = "UklGRpIAAABXRUJQVlA4WAoAAAAQAAAAAwAAAgAAQUxQSA0AAAAA/4FAAED/gf8AQP+BAFZQOCBeAAAAsAIAnQEqBAADAAEAHCWwAnRMgF8AfqBvQANgAWbYAP7tJHg3f+/ge68SQvRoCTCV/7BOMAfHVYTcE+jUyqT/wa+byO+9sIubMx6/9HnX8nJlm/8C/8et/IpJ+8wAAA==";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-085 managed VP8 intra frame, DC coefficients and opaque BGRA", () =>
        {
            var still = PsbPimgWebp.Decode(Convert.FromBase64String(Static), default);
            Require(still is { Width: 4, Height: 4 } && still.Bgra.Length == 64 &&
                Enumerable.Range(0, 16).All(i => still.Bgra.AsSpan(i * 4, 4) is [37, 63, 200, 255]),
                "Wrong VP8 color or dimensions.");
        });
        test("TASK-085 managed VP8 odd-height crop, mixed colors and uncompressed ALPH", () =>
        {
            var image = PsbPimgWebp.Decode(Convert.FromBase64String(Alpha), default);
            byte[] expected = [255, 129, 64, 0, 64, 255, 129, 255, 0, 64, 255, 129];
            Require(image is { Width: 4, Height: 3 } && image.Bgra.Length == 48 &&
                expected.Select((a, i) => image.Bgra[i * 4 + 3] == a).All(ok => ok) &&
                image.Bgra.AsSpan(0, 3) is [47, 102, 100] && image.Bgra.AsSpan(44, 3) is [127, 66, 146],
                "Wrong VP8 edge color or alpha plane.");
        });
        test("TASK-085 VP8 rejects bad dimensions, interframes, truncated partitions and cancellation", () =>
        {
            byte[] payload = Convert.FromBase64String(Static)[20..];
            byte[] inter = payload.ToArray();
            inter[0] |= 1;
            foreach (var (bytes, width) in new[] { (payload, 3), (inter, 4), (payload[..11], 4), (payload[..25], 4) })
            {
                try { _ = PsbPimgVp8.Decode(bytes, width, 4, default); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("Invalid VP8 accepted.");
            }
            try { _ = PsbPimgVp8.Decode(payload, 4, 4, new CancellationToken(true)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidDataException("VP8 ignored cancellation.");
        });
    }
}
