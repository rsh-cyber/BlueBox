using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

// Compares observed file versions, never promotes an external claim to independent proof.
// The local ledger is not signed. Do not follow paths contained in its prior responses.
internal sealed record ManifestReceiptChain(string State, string ManifestSha256, string? ReceiptId = null,
    string? ScriptSha256 = null, string? RecordedManifestSha256 = null)
{
    public bool IndependentlyVerified => false;
    public string Scope => State switch
    {
        "matched" => "当前清单与已核对的脚本回执所记清单摘要相同。执行和因果关系仍属自报。",
        "changed" => "清单已变化。请保留前后版本，并为实际修改脚本和最终清单补登记双文件回执。",
        "incomplete" => "回执不完整、超出检索范围或内容异常，无法确认清单关联。",
        _ => "尚无此清单的双文件回执。如由脚本生成或修改，请同时使用 --script-file 和 --manifest-file 登记。"
    };

    internal static ManifestReceiptChain Find(string root, string id, string manifest, string digest)
    {
        try
        {
            string key = AgentEvidence.ManifestPathKey(manifest);
            int current = int.Parse(id, CultureInfo.InvariantCulture);
            int floor = Math.Max(1, current - 256);
            var runtime = ExtractionSource.CurrentRuntime;
            for (int i = current - 1; i >= floor; i--)
            {
                string candidate = i.ToString("D8", CultureInfo.InvariantCulture);
                using var header = JsonDocument.Parse(Read("summary", 256 * 1024));
                var h = header.RootElement;
                if (h.GetProperty("receiptId").GetString() != candidate)
                    return new("incomplete", digest);
                if (h.GetProperty("stage").GetString() != "external-script" || h.GetProperty("state").GetString() != "self-reported")
                    continue;
                if ((h.TryGetProperty("roundId", out var round) ? round.GetString() : null) != BlindRoundPaths.Current?.RoundId ||
                    h.GetProperty("coreSha256").GetString() != runtime.CoreSha256 ||
                    h.GetProperty("entrySha256").GetString() != runtime.EntrySha256) continue;
                byte[] bytes = Read("raw", 64 * 1024);
                if (h.GetProperty("outputBytes").GetInt32() != bytes.Length ||
                    h.GetProperty("outputSha256").GetString() != Convert.ToHexString(SHA256.HashData(bytes)))
                    return new("incomplete", digest);
                using var raw = JsonDocument.Parse(bytes);
                var result = raw.RootElement;
                if (result.GetProperty("receiptId").GetString() != candidate ||
                    result.GetProperty("command").GetString() != "workspace" || !result.GetProperty("ok").GetBoolean())
                    return new("incomplete", digest);
                var data = result.GetProperty("data");
                if (!data.TryGetProperty("fileEvidence", out var evidence) || evidence.ValueKind == JsonValueKind.Null ||
                    evidence.GetProperty("manifestKey").GetString() != key) continue;
                var recorded = evidence.GetProperty("manifestSha256").GetString();
                var script = evidence.GetProperty("scriptSha256").GetString();
                if (data.GetProperty("status").GetString() != "completed" ||
                    recorded is not { Length: 64 } || !recorded.All(char.IsAsciiHexDigit) ||
                    script is not { Length: 64 } || !script.All(char.IsAsciiHexDigit))
                    return new("incomplete", digest);
                return new(digest.Equals(recorded, StringComparison.OrdinalIgnoreCase) ? "matched" : "changed",
                    digest, candidate, script, recorded);

                byte[] Read(string kind, int maxBytes)
                {
                    string file = Path.Combine(root, candidate + "." + kind + ".json");
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException();
                    using var stream = File.OpenRead(file);
                    if (stream.Length > maxBytes) throw new IOException();
                    var b = new byte[(int)stream.Length];
                    stream.ReadExactly(b);
                    return b;
                }
            }
            return new(floor == 1 ? "unrecorded" : "incomplete", digest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or KeyNotFoundException or JsonException or FormatException or OverflowException or NotSupportedException)
        {
            return new("incomplete", digest);
        }
    }
}
