using System.Globalization;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static string SeraphArchiveIndex(string path)=>Path.Combine(Path.GetDirectoryName(path)!,"ScnPac.dat");

    private static void ReadSeraphImages(DirectoryReader reader)
    {
        string index=SeraphArchiveIndex(reader.PathName);
        ProjectOrganizer.CheckPath(reader.Root,index);
        using var stream=File.OpenRead(index);
        var source=new DirectoryReader(stream,reader.Cancellation,reader.Root);
        uint first=source.Dword(4);
        Check(first>=4 && first<=source.Length);
        uint position=source.Dword(first-4);
        Check(position<reader.Length);
        var head=source.Read(position,8).AsSpan();
        int groupCount=checked((int)U32(head));
        int total=Count(U32(head[4..]));
        Check(groupCount is >=1 and <=64);
        var table=source.Read(position+8L,groupCount*8).AsSpan();
        var groups=new (uint Position,int Entries)[groupCount];
        int remaining=total;
        for(int i=0;i<groupCount;i++)
        {
            var row=table[(i*8)..];
            uint offset=U32(row);
            int count=checked((int)U32(row[4..]));
            Check(offset<=reader.Length && count>0 && count<=remaining);
            remaining-=count;
            groups[i]=(offset,count);
        }
        Check(remaining==0);
        var offsets=source.Read(position+8L+table.Length,(total+groupCount)*4).AsSpan();
        int at=0;
        for(int group=groupCount-1;group>=0;group--)
        {
            var (baseOffset,count)=groups[group];
            uint start=U32(offsets[at..]);
            at+=4;
            for(int i=0;i<count;i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                uint end=U32(offsets[at..]);
                at+=4;
                long offset=baseOffset+(long)start,length=end-(long)start;
                Check(offset<=reader.Length && length>=0 && length<=reader.Length-offset);
                start=end;
                if(length==0)continue;
                string name=group.ToString(CultureInfo.InvariantCulture)+"-"+i.ToString("D5",CultureInfo.InvariantCulture)+".cts";
                byte[] sig=reader.Read(offset,(int)Math.Min(length,5));
                if(sig.Length>=2 && U16(sig)==0x9c78)reader.Add(name,offset,length,Storage.Zlib,role:"image");
                else if(sig.Length==5 && U32(sig)==1 && sig[4]==0x78)reader.Add(name,offset+4,length-4,Storage.Zlib,role:"image");
                else reader.Add(name,offset,length,role:"image");
            }
        }
    }

    private static string? LightVnArchiveRoot(string path)
    {
        string? marker=Path.GetDirectoryName(path);
        if(marker==null || Path.GetFileName(path)!="0.mcdat" || Path.GetFileName(marker)!="_")return null;
        string? data=Path.GetDirectoryName(marker);
        return data!=null && Path.GetFileName(data)=="Data"?Path.GetDirectoryName(data):null;
    }

    private sealed record LightVnItem(string Name,string Path);

    private static List<LightVnItem> ReadLightVnMap(DirectoryReader reader)
    {
        string root=LightVnArchiveRoot(reader.PathName)??throw new InvalidDataException("LightVN 索引不在 Data/_/0.mcdat");
        Check(reader.Length is >=2 and <=16*1024*1024);
        byte[] data=reader.Read(0,(int)reader.Length);
        MaskLightVn(data,data.Length,reader.Cancellation);
        int bom=data.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0;
        try
        {
            using var map=JsonDocument.Parse(data.AsMemory(bom),new JsonDocumentOptions{MaxDepth=3});
            Check(map.RootElement.ValueKind==JsonValueKind.Object);
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries=new List<LightVnItem>();
            foreach(var row in map.RootElement.EnumerateObject())
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                Check(entries.Count<200000 && row.Value.ValueKind==JsonValueKind.String);
                string name=CatalogArchives.SafeName(row.Name);
                Check(names.Add(name));
                string relative=CatalogArchives.SafeName(row.Value.GetString()!);
                string path=SafeFiles.Child(root,relative);
                ProjectOrganizer.CheckPath(reader.Root,path);
                Check(!path.Equals(reader.PathName,StringComparison.OrdinalIgnoreCase));
                entries.Add(new(name,path));
            }
            return entries;
        }
        catch(JsonException ex){throw new InvalidDataException("LightVN 的 JSON 资源索引无效",ex);}
    }

    private static void ReadLightVnArchive(DirectoryReader reader)
    {
        foreach(var row in ReadLightVnMap(reader))
        {
            var target=new FileInfo(row.Path);
            if(target.Exists)
            {
                long size=target.Length;
                Check(size<=LegacyCompression.MaxOutput);
                reader.Add(row.Name,0,size,Storage.LightVnMap,regions:[new(row.Path,0,size)]);
            }
            else reader.Add(row.Name,0,0,Storage.Unsupported);
        }
    }

    private static IEnumerable<string> LightVnCompanions(string path,string? root)
    {
        string? gameRoot=LightVnArchiveRoot(path);
        if(gameRoot==null)return [];
        using var stream=File.OpenRead(path);
        var reader=new DirectoryReader(stream,CancellationToken.None,root??gameRoot);
        return ReadLightVnMap(reader).Select(row=>row.Path).Where(File.Exists).ToArray();
    }

    private static byte[] RestoreLightVn(Entry item,CancellationToken token)
    {
        SourceRegion region=item.Regions![0];
        using var input=File.OpenRead(region.Path);
        Check(region.Offset==0 && region.Length==input.Length && region.Length<=LegacyCompression.MaxOutput);
        byte[] output=new byte[(int)region.Length];
        input.ReadExactly(output);
        MaskLightVn(output,Math.Min(output.Length,100),token);
        return output;
    }

    private static void MaskLightVn(Span<byte> data,int length,CancellationToken token)
    {
        ReadOnlySpan<byte> key="d6c5fKI3GgBWpZF3Tz6ia3kF0"u8;
        for(int i=1;i<length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[^i]^=key[i%key.Length];
        }
        for(int i=0;i<length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]^=key[i%key.Length];
        }
    }
}
