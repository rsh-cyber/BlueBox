using System.IO.Compression;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record ListedRegion(string Name,long Offset,int Size);
    private sealed record ListedPack(string Tag,string Filename,long Length,ListedRegion[] Regions);

    private static readonly Lazy<ListedPack[]> FormatLists=new(() =>
    {
        using var stream=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.StaticArchiveLists")
            ??throw new InvalidDataException("内置封包名单缺失。");
        using var zip=new GZipStream(stream,CompressionMode.Decompress);
        return JsonSerializer.Deserialize<ListedPack[]>(zip)??[];
    });

    private static ListedPack? Listed(string tag,string filename,long length) =>
        FormatLists.Value.FirstOrDefault(p=>p.Tag==tag && p.Length==length &&
            (tag=="MBM" || p.Filename.Equals(filename,StringComparison.OrdinalIgnoreCase)));

    private static void ReadListedArchive(DirectoryReader reader,string tag)
    {
        var table=Listed(tag,reader.FileName,reader.Length)
            ??throw new InvalidDataException("没有匹配的封包长度和文件名记录。");
        foreach(var member in table.Regions)
        {
            if(tag=="PACK/BONK" && member.Size>=16 && At(reader.Read(member.Offset,4),"SLID"u8))
            {
                var head=reader.Read(member.Offset,16);
                int expanded=checked((int)U32(head.AsSpan(4)));
                int length=checked((int)U32(head.AsSpan(8)));
                int window=U16(head.AsSpan(12));
                Check(expanded>0 && expanded<=LegacyCompression.MaxOutput && length>0 && length<=member.Size-16 &&
                    window>=32 && System.Numerics.BitOperations.IsPow2(window));
                reader.Add(member.Name,member.Offset,member.Size,Storage.BonkSlid,expanded);
            }
            else reader.Add(member.Name,member.Offset,member.Size);
        }
    }

    private static byte[] DecodeBonkSlid(byte[] data,int expected,CancellationToken token)
    {
        Check(data.Length>=16 && At(data,"SLID"u8));
        int stored=checked((int)U32(data.AsSpan(8))),window=U16(data.AsSpan(12));
        Check(stored>0 && stored<=data.Length-16);
        return LegacyCompression.Lzss(data.AsSpan(16,stored),token,expected,ringStart:window-18,windowSize:window);
    }
}
