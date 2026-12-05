using System.Reflection.PortableExecutable;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly UnicodeEncoding StackText=new(false,false,true);

    private static bool StackTail(ReadOnlySpan<byte> footer)=>footer.Length==32 &&
        footer[..12].SequenceEqual("STKFile0PIDX"u8) && footer[16..].SequenceEqual("STKFile0PACKFILE"u8);

    private static bool HasStackTail(string path,long length)
    {
        if(length<=40)return false;
        try
        {
            using var file=File.OpenRead(path);
            Span<byte> footer=stackalloc byte[32];
            file.Position=length-footer.Length;
            file.ReadExactly(footer);
            return StackTail(footer);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){return false;}
    }

    private static IEnumerable<(string Path,byte[] Key)> StackKeys(string archive,string root)
    {
        string folder=Path.GetDirectoryName(archive)!;
        string? parent=Path.GetDirectoryName(folder);
        foreach(string directory in new[]{parent,folder}.OfType<string>())
        {
            if(!SafeFiles.Within(directory,root) && !Path.TrimEndingDirectorySeparator(directory)
                    .Equals(Path.TrimEndingDirectorySeparator(root),StringComparison.OrdinalIgnoreCase))
                continue;
            foreach(string path in Directory.EnumerateFiles(directory,"*.exe").Order(StringComparer.OrdinalIgnoreCase))
            {
                byte[]? key=StackExecutableKey(path,root);
                if(key!=null)yield return (path,key);
            }
        }
    }

    private static byte[]? StackExecutableKey(string path,string root)
    {
        try
        {
            ProjectOrganizer.CheckPath(root,path);
            using var file=File.OpenRead(path);
            using var pe=new PEReader(file);
            var resource=pe.PEHeaders.PEHeader?.ResourceTableDirectory;
            if(resource==null || resource.Value.RelativeVirtualAddress<=0 || resource.Value.Size is <24 or >16*1024*1024)
                return null;
            var section=pe.GetSectionData(resource.Value.RelativeVirtualAddress);
            if(section.Length<resource.Value.Size)return null;
            var data=section.GetContent(0,resource.Value.Size).AsSpan();
            int type=FindStackResource(data,0,"CODE");
            int name=type<0?-1:FindStackResource(data,type,"CIPHERCODE");
            if(name<0 || name>data.Length-24 || U16(data[(name+14)..])==0)return null;
            int language=U16(data[(name+12)..])*8+name+16;
            if(language>data.Length-8)return null;
            uint content=U32(data[(language+4)..]);
            if(content>data.Length-16)return null;
            var entry=data[(int)content..];
            int offset=checked((int)U32(entry)),size=checked((int)U32(entry[4..]));
            if(offset<=0 || size is <1 or >256)return null;
            var bytes=pe.GetSectionData(offset);
            if(bytes.Length<size)return null;
            return size==20?bytes.GetContent(4,16).ToArray():bytes.GetContent(0,size).ToArray();
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException or BadImageFormatException or
            OverflowException or ArgumentOutOfRangeException or DecoderFallbackException){return null;}
    }

    private static int FindStackResource(ReadOnlySpan<byte> data,int start,string name)
    {
        if(start<0 || start>data.Length-16)return -1;
        int names=U16(data[(start+12)..]);
        int at=start+16;
        if(names>(data.Length-at)/8)return -1;
        for(int i=0;i<names;i++,at+=8)
        {
            uint id=U32(data[at..]),dir=U32(data[(at+4)..]);
            if((id&dir&0x80000000)==0)continue;
            int offset=(int)(id&0x7fffffff);
            if(offset>data.Length-2)continue;
            int length=U16(data[offset..]);
            if(length!=name.Length || length>(data.Length-offset-2)/2)continue;
            if(StackText.GetString(data.Slice(offset+2,2*length)).Equals(name,StringComparison.OrdinalIgnoreCase))
                return (int)(dir&0x7fffffff);
        }
        return -1;
    }

    private static void ReadStackDirectory(DirectoryReader reader)
    {
        Check(reader.Length>=40);
        var footer=reader.Read(reader.Length-32,32);
        Check(StackTail(footer));
        int size=checked((int)U32(footer.AsSpan(12)));
        long indexAt=reader.Length-32-size;
        Check(indexAt>0 && size>=10);
        byte[] data=reader.Read(indexAt,size);
        List<StackEntry>? verified=null;
        foreach(var candidate in StackKeys(reader.PathName,reader.Root).DistinctBy(x=>Convert.ToHexString(x.Key)))
        {
            var bytes=data.ToArray();
            for(int i=4;i<bytes.Length;i++)bytes[i]^=candidate.Key[i%candidate.Key.Length];
            if((bytes[4]&15)!=8 || ((bytes[4]<<8)|bytes[5])%31!=0)continue;
            List<StackEntry> members;
            try
            {
                var index=LegacyCompression.Inflate(bytes.AsSpan(4),reader.Cancellation);
                members=ReadStackMembers(index,indexAt);
            }
            catch(Exception e) when(e is InvalidDataException or IOException or OverflowException or DecoderFallbackException){continue;}
            if(verified!=null)throw new InvalidDataException("多个同作程序提供不同参数，Stack 目录待核。");
            verified=members;
        }
        if(verified==null)throw new InvalidDataException("缺少可核实的同作 CIPHERCODE，或 Stack 尾部索引校验失败。");
        foreach(var entry in verified)
            reader.Add(entry.Name,entry.Offset,entry.Length,entry.Expanded!=0 || entry.Head.Length!=0?Storage.StackMember:Storage.Plain,
                entry.Expanded,mask:entry.Head);
    }

    private sealed record StackEntry(string Name,long Offset,long Length,int Expanded,byte[] Head);

    private static List<StackEntry> ReadStackMembers(byte[] index,long indexAt)
    {
        var rows=new List<StackEntry>();
        for(int at=0;at<index.Length;)
        {
            Check(at<=index.Length-2);
            int length=2*U16(index.AsSpan(at));
            at+=2;
            if(length==0)
            {
                Check(index.AsSpan(at).IndexOfAnyExcept((byte)0)<0);
                break;
            }
            Check(length<=2048 && length<=index.Length-at-23 && rows.Count<200000);
            string name=CatalogArchives.SafeName(StackText.GetString(index,at,length));
            at+=length;
            long pos=U32(index.AsSpan(at+6)),size=U32(index.AsSpan(at+10));
            int expand=checked((int)U32(index.AsSpan(at+18))),prefix=index[at+22];
            at+=23;
            Check(pos<=indexAt && size<=indexAt-pos && prefix<=index.Length-at && expand<=LegacyCompression.MaxOutput);
            rows.Add(new(name,pos,size,expand,index.AsSpan(at,prefix).ToArray()));
            at+=prefix;
        }
        Check(rows.Count>0);
        return rows;
    }

    private static byte[] RestoreStackMember(byte[] body,Entry entry,CancellationToken token)
    {
        byte[] merged=entry.Buffer!.Length==0?body:[..entry.Buffer!,..body];
        return entry.Expanded==0?merged:LegacyCompression.Inflate(merged,token,entry.Expanded);
    }
}
