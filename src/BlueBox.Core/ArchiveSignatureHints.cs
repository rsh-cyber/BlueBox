using System.Buffers.Binary;
using System.Text.Json;

namespace BlueBox.Core;

internal static class ArchiveSignatureHints
{
    internal sealed record Hint(string Tag, string Reader);
    private static readonly Lazy<Dictionary<uint,Hint[]>> ArchiveTags = new(Load);

    internal static Hint[] Candidates(ReadOnlySpan<byte> header) =>
        header.Length < 4 ? [] : ArchiveTags.Value.GetValueOrDefault(BinaryPrimitives.ReadUInt32LittleEndian(header)) ?? [];
    internal static string? Find(ReadOnlySpan<byte> header)
    {
        var tags=Candidates(header).Select(h=>h.Tag).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return tags.Length==0 ? null : string.Join(" / ",tags.Take(4))+(tags.Length>4?" 等":"");
    }

    private static Dictionary<uint,Hint[]> Load()
    {
        var runtime=ReadCatalog(Path.Combine(AppContext.BaseDirectory,"引擎库","封包运行时签名.json"));
        if(runtime.Count>0)return runtime;
        var hints=ReadCatalog(Path.Combine(AppContext.BaseDirectory,"引擎库","封包主签名.json"));
        return hints.Count>0 ? hints : ReadCatalog(Path.Combine(AppContext.BaseDirectory,"格式兼容清单.json"));
    }

    private static Dictionary<uint,Hint[]> ReadCatalog(string path)
    {
        var rows=new Dictionary<uint,List<Hint>>();
        try {
            using var input=File.OpenRead(path);
            if(input.Length>8*1024*1024)return [];
            using var json=JsonDocument.Parse(input);
            foreach(var item in json.RootElement.GetProperty("formats").EnumerateArray()){
                if(item.GetProperty("category").GetString()!="ArchiveFormat" ||
                    !item.TryGetProperty("signatureHex",out var field) || field.GetString() is not {Length:8} hex ||
                    !item.TryGetProperty("tag",out var tag) || tag.GetString() is not {Length:>0 and <=64} name)continue;
                var bytes=Convert.FromHexString(hex);
                if(bytes.Count(b=>b>=0x20)<=1)continue;
                var key=BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                string? owner=item.TryGetProperty("owner",out var id)?id.GetString():
                    Path.GetFileNameWithoutExtension(item.GetProperty("assembly").GetString())+"|"+item.GetProperty("fullName").GetString();
                string reader=owner switch {
                    "ArcFormats|GameRes.Formats.AdvDx.PkdOpener"=>"advdx", "ArcFormats|GameRes.Formats.BGI.Arc2Opener"=>"bgi20",
                    "ArcFormats|GameRes.Formats.BGI.ArcOpener"=>"bgi1","ArcFormats|GameRes.Formats.KiriKiri.Xp3Opener"=>"xp3",_=>""};
                if(!rows.TryGetValue(key,out var group))rows[key]=group=[];
                group.Add(new(name,reader));
            }
        }catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException or FormatException or KeyNotFoundException or InvalidOperationException){return [];}
        return rows.ToDictionary(kv=>kv.Key,kv=>kv.Value.ToArray());
    }
}
