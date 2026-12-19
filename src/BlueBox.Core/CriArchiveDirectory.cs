using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record CriFile(string? Name,long Offset,long Stored,long Decoded);

    private static void CriDirectory(DirectoryReader file)
    {
        var header=CriTable.Read(file,0,"CPK "u8);
        Check(header.Count==1);
        long content=header.Number(0,"ContentOffset");
        Check(content>=16 && content<file.Length);
        var entries=new Dictionary<int,CriFile>();
        long toc=header.Number(0,"TocOffset",-1),itoc=header.Number(0,"ItocOffset",-1);
        Check(toc<=file.Length-16 && itoc<=file.Length-16);
        if(toc>0)
        {
            var table=CriTable.Read(file,toc,"TOC "u8);
            long baseOffset=Math.Min(content,toc);
            for(int i=0;i<table.Count;i++)
            {
                int id=checked((int)table.Number(i,"ID"));
                long size=table.Number(i,"FileSize"),raw=table.Number(i,"ExtractSize",size);
                long offset=checked(baseOffset+table.Number(i,"FileOffset"));
                var name=table.Text(i,"FileName");
                var folder=table.Text(i,"DirName","");
                if(folder.Length>0 && folder!="<NULL>")name=folder+"/"+name;
                Check(entries.TryAdd(id,new(name,offset,size,raw)));
            }
        }
        if(itoc>0)
        {
            var main=CriTable.Read(file,itoc,"ITOC"u8);
            if(main.Count==1 && (main.HasColumn("DataL") || main.HasColumn("DataH")))
            {
                long align=header.Number(0,"Align",0);
                Check(align>=0 && align<=1024*1024);
                var seen=new HashSet<int>();
                foreach(string key in new[]{"DataL","DataH"})
                {
                    var data=main.Data(0,key);
                    if(data.Length==0)continue;
                    var offsets=new CriTable(data);
                    for(int i=0;i<offsets.Count;i++)
                    {
                        int id=checked((int)offsets.Number(i,"ID"));
                        long size=offsets.Number(i,"FileSize"),raw=offsets.Number(i,"ExtractSize",size);
                        Check(seen.Add(id));entries.TryGetValue(id,out var old);
                        entries[id]=new(old?.Name,0,size,raw);
                    }
                }
                long offset=content;
                foreach(int id in entries.Keys.Order().ToArray())
                {
                    var item=entries[id];Check(item.Stored>=0 && item.Stored<=file.Length-offset);
                    entries[id]=item with {Offset=offset};
                    long residue=align==0?0:item.Stored%align;
                    offset=checked(offset+item.Stored+(residue==0?0:align-residue));
                }
            }
        }
        Check(entries.Count>0);
        foreach(var (id,item) in entries)
        {
            Check(id>=0 && item.Offset>=16 && item.Offset<=file.Length && item.Stored>=0 &&
                  item.Stored<=file.Length-item.Offset && item.Decoded>=0);
            bool compressed=item.Stored>=16 && At(file.Read(item.Offset,8),"CRILAYLA"u8);
            var mode=compressed?Storage.CriLayla:item.Stored==item.Decoded?Storage.Plain:Storage.Unsupported;
            string fallback=id.ToString("D5",System.Globalization.CultureInfo.InvariantCulture);
            string name=item.Name??(compressed?CriCompressedName(file,fallback,item):file.Auto(fallback,item.Offset,item.Stored));
            file.Add(name,item.Offset,item.Stored,mode);
        }
    }

    private static string CriCompressedName(DirectoryReader file,string name,CriFile item)
    {
        uint packed=file.Dword(item.Offset+12);
        if(16L+packed>=item.Stored)return name;
        return file.Auto(name,item.Offset+16L+packed,item.Stored-16L-packed);
    }

    internal static byte[] RestoreCriLayla(byte[] input,CancellationToken token,int? expected=null,bool standardPrefix=false)
    {
        Check(input.Length>=16 && At(input,"CRILAYLA"u8));
        int tail=checked((int)U32(input.AsSpan(8))),packed=checked((int)U32(input.AsSpan(12)));
        Check(packed<=input.Length-16);
        var prefix=input.AsSpan(16+packed);
        Check(tail<=LegacyCompression.MaxOutput-prefix.Length && (tail==0 || packed>0));
        if(standardPrefix && prefix.Length!=0x100)
            throw new InvalidDataException("CRILAYLA 原样前缀必须为 256 字节。");
        if(expected.HasValue && prefix.Length+tail!=expected.Value)
            throw new InvalidDataException("CRILAYLA 展开长度与预期不符。");
        var data=new byte[prefix.Length+tail];
        prefix.CopyTo(data);
        var stream=input.AsSpan(16,packed);
        stream.Reverse();
        var bits=new BurikoBits(stream);
        int end=prefix.Length,at=data.Length-1;
        ReadOnlySpan<int> steps=[2,3,5,8];
        while(at>=end)
        {
            if((at&0x7fff)<128)token.ThrowIfCancellationRequested();
            if(bits.Take(1)==0)
            {
                data[at--]=(byte)bits.Take(8);
                continue;
            }
            int distance=3+bits.Take(13),run=3,rank=0,delta;
            do
            {
                int n=steps[rank];delta=bits.Take(n);run+=delta;
                Check(run<=at+1-end);
                if(delta!=(1<<n)-1)break;
                rank=Math.Min(rank+1,steps.Length-1);
            }while(true);
            Check(distance<=data.Length-1-at);
            for(int i=0;i<run;i++,at--)data[at]=data[at+distance];
        }
        return data;
    }

    private sealed class CriTable
    {
        private readonly byte[] bytes;
        private readonly int rows,strings,blob,end,pitch;
        private readonly Dictionary<string,(int Offset,int Mode,int Type)> columns=new(StringComparer.Ordinal);
        internal int Count {get;}
        internal bool HasColumn(string field)=>columns.ContainsKey(field);

        private int Dword(int pos)=>BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos,4));
        private int Word(int pos)=>BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos,2));

        internal CriTable(byte[] input)
        {
            Check(input.Length>=32 && At(input,"@UTF"u8));
            bytes=input;
            end=checked(Dword(4)+8);
            rows=checked(Dword(8)+8);strings=checked(Dword(12)+8);blob=checked(Dword(16)+8);
            pitch=Word(26);Count=Dword(28);
            int fields=Word(24);
            Check(end>=32 && end<=input.Length && rows>=32 && strings>=rows && blob>=strings && blob<=end &&
                Count is >=0 and <=200000 && rows+pitch*(long)Count<=strings && fields is >0 and <=1024);
            int offset=32,datum=0;
            for(int i=0;i<fields;i++)
            {
                Check(offset<rows);
                int flags=bytes[offset++];
                if(flags==0)
                {
                    Check(offset+4<=rows);offset+=3;flags=bytes[offset++];
                }
                Check(offset<=rows-4);
                string name=String(Dword(offset));offset+=4;
                int type=flags&15,storage=flags>>4;
                int length=type switch {0 or 1=>1,2 or 3=>2,4 or 5 or 8 or 10=>4,6 or 7 or 9 or 11=>8,_=>-1};
                Check(length>0 && storage is 0 or 1 or 3 or 5);
                int at=storage==5?datum:offset;
                Check(columns.TryAdd(name,(at,storage,type)));
                if(storage==5)datum+=length;
                else if(storage==3)offset+=length;
                Check(offset<=rows && datum<=pitch);
            }
        }

        private string String(int offset)
        {
            Check(offset>=0 && offset<blob-strings);
            var part=bytes.AsSpan(strings+offset,Math.Min(1024,blob-strings-offset));
            int len=part.IndexOf((byte)0);Check(len>=0);
            return Utf8.GetString(part[..len]);
        }

        private int Locate(int row,string field,out int type)
        {
            Check((uint)row<(uint)Count);
            type=-1;
            if(!columns.TryGetValue(field,out var c) || c.Mode==0)return -1;
            type=c.Type;
            if(c.Mode==1)return -1;
            return c.Mode==3?c.Offset:rows+row*pitch+c.Offset;
        }

        internal long Number(int row,string field,long? fallback=null)
        {
            int p=Locate(row,field,out int type);
            if(p<0)
            {
                if(type>=0)return 0;
                Check(fallback.HasValue);
                return fallback.GetValueOrDefault();
            }
            return type switch
            {
                0=>bytes[p],1=>(sbyte)bytes[p],
                2=>Word(p),3=>(short)Word(p),4=>unchecked((uint)Dword(p)),5=>Dword(p),
                6=>checked((long)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(p,8))),
                7=>BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(p,8)),
                _=>throw new InvalidDataException("CRI 字段的数值类型无效")
            };
        }

        internal string Text(int row,string field,string? fallback=null)
        {
            int p=Locate(row,field,out var type);
            if(p<0){Check(fallback!=null || type==10);return fallback??"";}
            Check(type==10);
            return String(Dword(p));
        }

        internal byte[] Data(int row,string field)
        {
            int p=Locate(row,field,out var type);
            if(p<0)return [];
            Check(type==11);
            int offset=Dword(p),size=Dword(p+4);
            Check(offset>=0 && size>=0 && offset<=end-blob-size);
            return bytes.AsSpan(blob+offset,size).ToArray();
        }

        internal static CriTable Read(DirectoryReader file,long position,ReadOnlySpan<byte> stamp)
        {
            var header=file.Read(position,16);
            Check(At(header,stamp));
            long size=BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
            Check(size is >=32 and <=32*1024*1024);
            var bytes=file.Read(position+16,(int)size);
            if(!At(bytes,"@UTF"u8))
            {
                int key=0x655f;
                for(int i=0;i<bytes.Length;i++)
                {
                    if((i&0xffff)==0)file.Cancellation.ThrowIfCancellationRequested();
                    bytes[i]^=(byte)key;key=unchecked(key*0x4115);
                }
            }
            return new(bytes);
        }
    }
}
