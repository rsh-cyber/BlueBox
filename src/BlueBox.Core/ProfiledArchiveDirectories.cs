using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Regex LazyVolumeNames = new(@"^(?:0(?<number>\d{3})\.dat|data(?<number>\d+)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static void ReadProfiledContainer(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ASAR":AsarIndex(r);break;
            case "PAK/MAGI":MagiIndex(r);break;
            case "VFS/VNSYSTEM":VnSystemIndex(r);break;
            case "PKG":case "PKG/2":PackageIndex(r,tag=="PKG/2");break;
            case "DAT/LAZYCREW":LazyIndex(r);break;
            case "DAT/ACTGS":case "CG/ACTGS":case "CG/ACTGS/2":ActressIndex(r,tag);break;
            default:ReadLegacyPack(r,tag);break;
        }
    }

    private static void AsarIndex(DirectoryReader r)
    {
        byte[] head=r.Read(0,16);
        long header=U32(head.AsSpan(4)),json=U32(head.AsSpan(12));
        long data=8+header;
        Check(U32(head)==4 && header>=8 && header<=32*1024*1024 && U32(head.AsSpan(8))+4L==header &&
            8+((json+3)&~3)==header && data<=r.Length);
        try
        {
            using var index=JsonDocument.Parse(r.Read(16,(int)json),new(){MaxDepth=64});
            Check(index.RootElement.ValueKind==JsonValueKind.Object && index.RootElement.TryGetProperty("files",out _));
            Walk(index.RootElement.GetProperty("files"),"");
        }
        catch(JsonException e){throw new InvalidDataException("ASAR 索引不是有效的 JSON",e);}

        void Walk(JsonElement entries,string prefix)
        {
            Check(entries.ValueKind==JsonValueKind.Object);
            foreach(var item in entries.EnumerateObject())
            {
                r.Cancellation.ThrowIfCancellationRequested();
                string name=CatalogArchives.SafeName(prefix+item.Name);
                var fields=item.Value;
                Check(fields.ValueKind==JsonValueKind.Object);
                if(fields.TryGetProperty("files",out var nested)){Walk(nested,name+"/");continue;}
                if(fields.TryGetProperty("link",out _) || fields.TryGetProperty("unpacked",out var unpacked) && unpacked.ValueKind==JsonValueKind.True)
                {
                    r.Add(name,0,0,Storage.Unsupported);
                    continue;
                }
                Check(fields.TryGetProperty("offset",out var offset) && offset.ValueKind==JsonValueKind.String &&
                    fields.TryGetProperty("size",out var count) && count.ValueKind==JsonValueKind.Number);
                Check(long.TryParse(offset.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out long relative));
                Check(fields.GetProperty("size").TryGetInt64(out long size));
                r.Add(name,checked(data+relative),size);
            }
        }
    }

    private static void MagiIndex(DirectoryReader r)
    {
        uint version=r.Dword(0);Check(version is 3 or 4);
        int count=Count(r.Dword(4)),bytes=checked((int)r.Dword(12));
        const int first=0x118;
        Check(bytes>=2 && first+(long)bytes<r.Length && r.Byte(first)==0x78);
        long payload=first+(long)bytes;
        byte[] index=LegacyCompression.Inflate(r.Read(first,bytes),r.Cancellation);
        using var input=new MemoryStream(index,false);
        using var reader=new BinaryReader(input);
        string folder="";
        for(int i=0;i<count;i++)
        {
            r.Cancellation.ThrowIfCancellationRequested();
            int size=reader.ReadInt32();
            Check(size is >0 and <=1024 && input.Position+size<=input.Length);
            string name=CString(reader.ReadBytes(size));
            if(version==4)
            {
                int isDirectory=reader.ReadInt32();
                Check(isDirectory is 0 or 1);
                if(isDirectory!=0)
                {
                    folder=CatalogArchives.SafeName(name);
                    Check(input.Position+20<=input.Length);input.Position+=20;
                    continue;
                }
                if(folder.Length>0)name=folder+"/"+name;
            }
            long position=payload+reader.ReadUInt32();
            uint expanded=reader.ReadUInt32();
            _=reader.ReadUInt32();
            uint packedFlag=reader.ReadUInt32(),packedSize=reader.ReadUInt32();
            bool compressed=packedFlag!=0 && packedSize!=0;
            Check(!compressed || expanded<=LegacyCompression.MaxOutput);
            r.Add(name,position,compressed?packedSize:expanded,compressed?Storage.Zlib:Storage.Plain,
                compressed?(int)expanded:0);
        }
    }

    private static void VnSystemIndex(DirectoryReader r)
    {
        bool compressed=r.Dword(8)!=0;
        int count=Count(r.Dword(12));
        long data=16+28L*count;
        Check(data<r.Length);
        for(long row=16;row<data;row+=28)
        {
            string name=CString(r.Read(row,20));
            long offset=data+r.Dword(row+20),size=r.Dword(row+24);
            if(!compressed){r.Add(name,offset,size);continue;}
            Check(size>=4 && offset<=r.Length-size);
            int expanded=checked((int)r.Dword(offset));
            Check(expanded is >0 and <=LegacyCompression.MaxOutput);
            r.Add(name,offset+4,size-4,Storage.VnDictionary,expanded);
        }
    }

    private static void PackageIndex(DirectoryReader r,bool modern)
    {
        if(modern)
        {
            uint seed=r.Dword(0)^(uint)r.Length;
            foreach(byte[] key in ProfiledKeys.Value.Pkg2)
            {
                if(U32(key)!=seed)continue;
                try{Parse(key,128,116);return;}
                catch(Exception error) when(error is InvalidDataException or DecoderFallbackException or EndOfStreamException)
                {r.Rows.Clear();}
            }
            throw new InvalidDataException("PKG2 没有可验证的目录参数");
        }
        byte[] classic=r.Read(0x84,4);
        Check(U32(classic)==r.Dword(0x10c));
        Parse(classic,136,128);

        void Parse(byte[] mask,int width,int nameBytes)
        {
            int count=Count(r.Dword(4)^U32(mask));
            long data=8+(long)width*count;
            Check(data<r.Length);
            for(int i=0;i<count;i++)
            {
                byte[] row=r.Read(8+(long)i*width,width);
                int inputPosition=i*width;
                for(int k=0;k<row.Length;k++)row[k]^=mask[(inputPosition+k)%mask.Length];
                string name=CString(row.AsSpan(0,nameBytes));
                long size=U32(row.AsSpan(nameBytes)),offset=U32(row.AsSpan(nameBytes+4));
                Check(offset>=data);
                if(!modern){r.Add(name,offset,size,Storage.RepeatingMask,mask:mask);continue;}
                uint limit=U32(row.AsSpan(nameBytes+8));
                int encrypted=checked((int)(limit==0 || limit>size?size:limit));
                r.Add(name,offset,size,Storage.PackageWords,encrypted,mask:mask);
            }
        }
    }

    private static int LazyVolumeId(string name)
    {
        var match=LazyVolumeNames.Match(name);
        if(!match.Success)return 0;
        if(!match.Groups["number"].Success)return 1;
        return int.TryParse(match.Groups["number"].Value,out int id) && id is >0 and <=65535?id:0;
    }

    private static string? LazyIndexPath(string path)
    {
        return LazyVolumeId(Path.GetFileName(path))>1?
            Path.Combine(Path.GetDirectoryName(path)!,Path.HasExtension(path)?"0001.dat":"data"):null;
    }

    private static void LazyIndex(DirectoryReader r)
    {
        int number=LazyVolumeId(r.FileName);Check(number>0);
        string? companion=LazyIndexPath(r.PathName);
        var source=companion==null?null:new FileInfo(companion);
        Check(source==null || source.Exists && (source.Attributes&FileAttributes.ReparsePoint)==0);
        using var external=source?.OpenRead();
        var index=external==null?r:new DirectoryReader(external,r.Cancellation);
        int dirs=Count(index.Dword(0));
        long begin=4+16L*dirs;
        Check(dirs<=20 && begin<index.Length);
        long firstPayload=r.Length;
        var catalog=new List<(string Name,long Position,int Count)>(dirs);
        for(int i=0;i<dirs;i++)
        {
            long header=4+16L*i;
            string group=CString(index.Read(header,8));
            long table=index.Dword(header+8);
            int size=Count(index.Dword(header+12));
            Check(table>=begin && table+10L*size<=index.Length);
            catalog.Add((group,table,size));
        }
        foreach(var directory in catalog)
        {
            bool audio=directory.Name.Equals("sound",StringComparison.OrdinalIgnoreCase);
            for(int i=0;i<directory.Count;i++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                long item=directory.Position+10L*i;
                if(index.Word(item)!=number)continue;
                long offset=index.Dword(item+2),length=index.Dword(item+6);
                Check(length>0 && offset<=r.Length-length);
                firstPayload=Math.Min(firstPayload,offset);
                string name=$"{directory.Name}/{i:D5}";
                if(!audio || length<4){r.Add(name,offset,length);continue;}
                switch(r.Dword(offset))
                {
                    case 0:case 0x10000:r.Add(name,offset,length,Storage.LazyPcm);break;
                    case 1:case 0x10001:r.Add(name,offset+4,length-4);break;
                    default:r.Add(name,offset,length);break;
                }
            }
        }
        if(number==1)Check(catalog.All(row=>row.Position+10L*row.Count<=firstPayload));
    }

    private sealed record ArchiveProfiles(byte[][] Actgs,byte[][] Pkg2);
    private static readonly Lazy<ArchiveProfiles> ProfiledKeys=new(()=>{
        using var resource=typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.ArchiveProfiles")
            ??throw new InvalidDataException("缺少原生格式配置");
        var values=JsonSerializer.Deserialize<ArchiveProfiles>(resource,new JsonSerializerOptions{PropertyNameCaseInsensitive=true});
        if(values==null || values.Actgs.Any(b=>b.Length<4) || values.Pkg2.Any(b=>b.Length<32))
            throw new InvalidDataException("原生格式配置无法载入");
        return values;
    });

    private static void ActressIndex(DirectoryReader r,string tag)
    {
        bool chained=tag=="CG/ACTGS/2";
        byte[]? mask=null;
        int count;
        if(chained)
        {
            count=Count(r.Dword(0));
            Check(r.Length>0x1020);
            mask=FindActressMask(24,r.Read(0x1018,8));
        }
        else if(tag=="CG/ACTGS")
        {
            mask=FindActressMask(4,r.Read(4,8));
            count=Count(r.Dword(0)^U32(mask));
        }
        else
        {
            count=Count(r.Dword(0));
            Check(r.Dword(4)==0 && r.Dword(8)==0 && r.Dword(12)==0);
            uint first=checked((uint)(16+32L*count));
            uint key=r.Dword(16)^first;
            if(key!=0)mask=FindActressMask(0,BitConverter.GetBytes(key));
        }

        if(!chained)
        {
            long end=16+32L*count;
            Check(end<r.Length);
            for(int i=0;i<count;i++)
            {
                byte[] row=r.Read(16+32L*i,32);
                if(mask!=null)
                    for(int j=0;j<row.Length;j++)row[j]^=mask[(i*32+j)%mask.Length];
                long offset=U32(row),length=U32(row.AsSpan(4));
                Check(offset>=end);
                r.Add(CString(row.AsSpan(8,24)),offset,length,mask==null?Storage.Plain:Storage.ActressPayload,mask:mask);
            }
            return;
        }

        for(long position=0x1000;position<r.Length; )
        {
            byte[] row=r.Read(position,32);
            for(int j=0;j<row.Length;j++)row[j]^=mask![j%mask.Length];
            long size=U32(row);
            string name=CString(row.AsSpan(4,28));
            Check(size>0);
            r.Add(name,position+32,size,Storage.ActressChain,mask:mask);
            position+=32+((size+15)&~15);
        }
        Check(r.Rows.Count==count);
    }

    private static bool HasActressHeader(ReadOnlySpan<byte> header)
    {
        foreach(byte[] profile in ProfiledKeys.Value.Actgs)
        {
            bool match=true;
            for(int i=0;i<header.Length && match;i++)match=header[i]==profile[(4+i)%profile.Length];
            if(match)return true;
        }
        return false;
    }

    private static byte[] FindActressMask(int start,byte[] pattern)
    {
        foreach(byte[] profile in ProfiledKeys.Value.Actgs)
        {
            bool match=true;
            for(int j=0;j<pattern.Length && match;j++)match=profile[(start+j)%profile.Length]==pattern[j];
            if(match)return profile;
        }
        throw new InvalidDataException("ACTGS 目录未找到可验证的格式参数");
    }
}
