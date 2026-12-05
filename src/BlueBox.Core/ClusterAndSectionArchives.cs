using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record Caramel3Index(string Name,long Cluster);

    private static void ReadCaramel3(DirectoryReader reader)
    {
        byte[] header=reader.Read(0,32);
        long version=U32Be(header.AsSpan(4)),cluster=U32Be(header.AsSpan(8)),baseCluster=U32Be(header.AsSpan(12));
        long indexCluster=U32Be(header.AsSpan(24)),start=checked(indexCluster*cluster);
        int size=checked((int)U32Be(header.AsSpan(28)));
        Check(cluster>0 && start>=32 && size>0);
        var index=reader.Read(start,size);
        var directory=new List<Caramel3Index>();
        byte[] current=new byte[16];
        int at=0,width=0;
        while(at<index.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(directory.Count<200000);
            int op=index[at++],offset=op>>4,length=op&15;
            if(offset<15)
            {
                Check(offset+length<=current.Length && length<=index.Length-at);
                index.AsSpan(at,length).CopyTo(current.AsSpan(offset));
                width=offset+length;
                at+=length;
            }
            else if(length==15)
            {
                Check(width>0);
                current[width-1]++;
            }
            else if(length!=0)
            {
                Check(length<=index.Length-at);
                index.AsSpan(at,length).CopyTo(current);
                at+=length;
                width=length;
            }
            long entryCluster=CaramelU24(index,at);
            at+=3;
            if(offset==15 && length==0 && directory.Count>0)
            {
                var prior=directory[^1];
                directory[^1]=prior with {Cluster=Math.Min(Math.Abs(entryCluster-indexCluster),prior.Cluster)};
            }
            if(offset==15 && length is >0 and <15)at+=3;
            Check(at<=index.Length && width>0);
            string name=width>3?Japanese.GetString(current,3,width-3)+"."+Japanese.GetString(current,0,3):
                Japanese.GetString(current,0,width);
            directory.Add(new(name,entryCluster));
        }

        var rows=new List<Entry>(directory.Count);
        foreach(var item in directory)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long entryAt=checked((item.Cluster+baseCluster)*cluster);
            var attrs=reader.Read(entryAt,32);
            long length=U32Be(attrs.AsSpan(8)),payload=entryAt+32;
            bool invert=U32Be(attrs.AsSpan(20))==2;
            Check(length<=reader.Length-payload);
            byte[] prefix=reader.Read(payload,(int)Math.Min(length,6));
            if(invert)InvertBytes(prefix);
            bool packed=prefix.Length>=6 && prefix.AsSpan().StartsWith("lz"u8);
            rows.Add(new(item.Name,payload+(packed?6:0),length-(packed?6:0),
                packed?Storage.CaramelLze:invert?Storage.Xor:Storage.Plain,
                packed?checked((int)U32Be(prefix.AsSpan(2))):0,(byte)(invert?255:0)));
        }
        var names=new Dictionary<string,string>();
        if(version>1 && rows.Find(row=>row.Name=="longinfo.$$$") is {} map)
        {
            try
            {
                var data=reader.Read(map.Offset,checked((int)map.Length));
                if(map.Key!=0)InvertBytes(data);
                if(map.Method==Storage.CaramelLze)data=DecodeCaramelLze(data,map.Expanded,reader.Cancellation);
                int count=Count(U32(data)),baseAt=4+8*count;
                Check(baseAt<=data.Length);
                for(int i=0;i<count;i++)
                {
                    string from=NameAt(4+8*i),to=NameAt(8+8*i);
                    names[from]=CatalogArchives.SafeName(to.Replace('*','＊'));
                }

                string NameAt(int position)
                {
                    uint offset=U32(data.AsSpan(position));
                    Check(offset<data.Length-baseAt);
                    return CString(data.AsSpan(baseAt+(int)offset),true);
                }
            }
            catch(Exception e) when(e is InvalidDataException or IOException or ArgumentException or OverflowException)
            {
                names.Clear();
            }
        }
        foreach(var entry in rows)
        {
            string original=entry.Name.Replace('*','＊');
            string name=names.GetValueOrDefault(entry.Name,original);
            reader.Add(name,entry.Offset,entry.Length,entry.Method,entry.Expanded,entry.Key);
        }
    }

    private static byte[] RestoreCaramelLze(byte[] data,Entry entry,CancellationToken token)
    {
        if(entry.Key!=0)InvertBytes(data);
        return DecodeCaramelLze(data,entry.Expanded,token);
    }

    private static byte[] DecodeCaramelLze(ReadOnlySpan<byte> source,int size,CancellationToken token)
    {
        Check(size is >0 and <=LegacyCompression.MaxOutput);
        byte[] output=new byte[size];
        int at=0,cursor=0;
        while(cursor<size)
        {
            token.ThrowIfCancellationRequested();
            Check(at<=source.Length-4 && source[at..].StartsWith("ze"u8));
            int count=BinaryPrimitives.ReadUInt16BigEndian(source[(at+2)..]);
            Check(count>0 && count<=size-cursor);
            at+=4;
            var bits=new BurikoBits(source[at..]);
            int end=cursor+count;
            while(cursor<end)
            {
                int literal=CaramelGamma(ref bits)-1;
                Check(literal<=end-cursor);
                for(int i=0;i<literal;i++)output[cursor++]=(byte)bits.Take(8);
                if(cursor==end)break;
                int distance=CaramelGamma(ref bits),repeat=CaramelGamma(ref bits);
                Check(distance<=cursor && repeat<=end-cursor);
                for(int i=0;i<repeat;i++,cursor++)output[cursor]=output[cursor-distance];
            }
            at+=2*((bits.Consumed+15)/16);
            Check(at<=source.Length);
        }
        return output;
    }

    private static int CaramelGamma(ref BurikoBits bits)
    {
        int digits=0;
        while(digits<16 && bits.Take(1)==0)digits++;
        return (1<<digits)|bits.Take(digits);
    }

    private static void ReadCaramel4(DirectoryReader reader)
    {
        var head=reader.Read(0,48);
        Check(U32(head.AsSpan(4))==0x10000);
        long width=U32(head.AsSpan(12)),baseCluster=U32(head.AsSpan(44));
        int count=Count(U32(head.AsSpan(16))),length=checked((int)U32(head.AsSpan(8)));
        long start=U32(head.AsSpan(20)),names=U32(head.AsSpan(28))-start,table=U32(head.AsSpan(36))-start;
        Check(width>0 && start>=48 && names>=8L*count && table>=8L*count);
        byte[] directory=DecodeCaramelBlocks(reader.Read(start,length),reader.Cancellation);
        Check(names<=directory.Length && table<=directory.Length);
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int at=8*i,nameOffset=CaramelU24(directory,at)*2,bytes=directory[at+3],segments=directory[at+4];
            int position=CaramelU24(directory,at+5);
            long nameAt=names+nameOffset;
            Check(bytes>0 && nameAt<=directory.Length-bytes && segments>0);
            string name=CString(directory.AsSpan((int)nameAt,bytes));
            var regions=new List<SourceRegion>(segments);
            long stored=0;
            for(int j=0;j<segments;j++)
            {
                long sector=segments==1?position:CaramelU24(directory,checked((int)(table+3L*(position+j))));
                long h=checked((sector+baseCluster)*width);
                Check(h>=48 && h<=reader.Length-16);
                long part=U32Be(reader.Read(h+4,4));
                Check(part<=reader.Length-h-16);
                regions.Add(new(reader.PathName,h+16,part));
                stored+=part;
            }

            var first=regions.FirstOrDefault(region=>region.Length>0);
            bool packed=first!=null && first.Length>=2 && reader.Word(first.Offset)==0x5A74;
            reader.Add(name,regions[0].Offset,stored,packed?Storage.CaramelTz:Storage.Plain,regions:regions);
        }
    }

    private static byte[] RestoreCaramelParts(DirectoryReader reader,Entry entry,CancellationToken token)
    {
        Check(entry.Length is >0 and <=LegacyCompression.MaxOutput);
        byte[] full=new byte[(int)entry.Length];
        int at=0;
        foreach(var region in entry.Regions!)
        {
            token.ThrowIfCancellationRequested();
            var part=reader.Read(region.Offset,checked((int)region.Length),LegacyCompression.MaxOutput);
            part.CopyTo(full,at);
            at+=part.Length;
        }
        return DecodeCaramelBlocks(full,token);
    }

    internal static byte[] DecodeCaramelBlocks(ReadOnlySpan<byte> source,CancellationToken token)
    {
        Check(source.Length>=6 && source.StartsWith("tZ"u8));
        byte[] target=new byte[OutputLength(U32(source[2..]))];
        int at=6,done=0;
        while(done<target.Length)
        {
            token.ThrowIfCancellationRequested();
            Check(at<=source.Length-8);
            int kind=U16(source[at..]),stored=U16(source[(at+2)..]),unpacked=U16(source[(at+4)..]);
            uint key=(uint)U16(source[(at+6)..]);
            at+=8;
            Check(unpacked>0 && unpacked<=target.Length-done && stored>0 && stored<=source.Length-at);
            var bytes=source.Slice(at,stored).ToArray();
            at+=stored;
            for(int i=0;i<bytes.Length-1;i+=2)
            {
                key=unchecked(key*0x1465D9+0x0FB5);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i),unchecked((ushort)(U16(bytes.AsSpan(i))-(key>>16))));
            }
            if(kind==0x7453)
            {
                Check(unpacked<=bytes.Length);
                bytes.AsSpan(0,unpacked).CopyTo(target.AsSpan(done));
            }
            else
            {
                Check(kind==0x745A);
                ReadCaramelBlock(bytes,target,done,unpacked);
            }
            done+=unpacked;
        }
        return target;
    }

    private static void ReadCaramelBlock(ReadOnlySpan<byte> coded,Span<byte> output,int at,int size)
    {
        int end=at+size,position=0;
        while(at<end)
        {
            Check(position<coded.Length);
            int op=coded[position++];
            if(op<128)
            {
                Check(op>0 && op<=coded.Length-position && op<=end-at);
                coded.Slice(position,op).CopyTo(output.Slice(at,op));
                at+=op;
                position+=op;
                continue;
            }

            int length,distance;
            if(op<192)
            {
                length=(op&3)+2;
                distance=(op>>2)&15;
            }
            else if(op<224)
            {
                Check(position<coded.Length);
                int v=op<<8|coded[position++];
                length=(v&7)+3;
                distance=(v>>3)&1023;
            }
            else
            {
                Check(position<=coded.Length-2);
                int v=op<<16|coded[position]<<8|coded[position+1];
                position+=2;
                length=(v&63)+4;
                distance=(v>>6)&32767;
            }
            distance++;
            Check(distance<=at && length<=end-at);
            for(int i=0;i<length;i++,at++)output[at]=output[at-distance];
        }
    }

    private static void ReadKogadoArc(DirectoryReader reader)
    {
        long baseAt=reader.Dword(12),at=16;
        var names=ReadKogadoIndex(reader,ref at);
        var index=ReadKogadoIndex(reader,ref at);
        Check(baseAt<=reader.Length && index.Length>=4);
        int count=Count(U32(index)),position=4;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(position<=index.Length-16);
            int n=Count(U32(index.AsSpan(position+8))),length=checked((int)U32(index.AsSpan(position+12)));
            int end=checked(position+16+length),p=checked(position+16+4*n);
            Check(p<=end && end<=index.Length);
            var section=index.AsSpan(position,4);
            bool dds=section.SequenceEqual("DDS\0"u8),ova=section.SequenceEqual("OVA\0"u8);
            byte[][]? audioHeaders=null;
            FrameGeometry[]? imageHeaders=null;
            if(dds)
            {
                Check(p<=end-4);
                int headers=Count(U32(index.AsSpan(p)));
                p+=4;
                Check(headers<=(end-p)/12);
                imageHeaders=new FrameGeometry[headers];
                for(int j=0;j<headers;j++,p+=12)
                {
                    int w=checked((int)U32(index.AsSpan(p+4))),h=checked((int)U32(index.AsSpan(p+8)));
                    Check(w>0 && h>0 && (long)w*h<=16*1024*1024);
                    imageHeaders[j]=new(0,0,w,h,4,(int)(U32(index.AsSpan(p))&1));
                }
            }
            if(ova)
            {
                Check(p<=end-8);
                int headers=Count(U32(index.AsSpan(p+4)));
                p+=8;
                Check(headers<=(end-p)/12);
                audioHeaders=new byte[headers][];
                for(int j=0;j<headers;j++)
                {
                    Check(p<=end-12);
                    int pre=checked((int)U32(index.AsSpan(p+8)));
                    p+=12;
                    Check(pre<=end-p);
                    audioHeaders[j]=index.AsSpan(p,pre).ToArray();
                    p+=pre;
                }
            }

            int stride=dds?20:ova?12:16;
            Check(n<=(end-p)/stride);
            for(int j=0;j<n;j++,p+=stride)
            {
                int nameAt=checked((int)U32(index.AsSpan(position+16+4*j)));
                string name=ReadKogadoName(names,nameAt);
                long start=U32(index.AsSpan(p))+baseAt,stored=U32(index.AsSpan(p+4));
                Check(start>=at);
                if(ova)
                {
                    uint id=U32(index.AsSpan(p+8));
                    Check(id<audioHeaders!.Length);
                    byte[] prefix=audioHeaders[id];
                    Check(stored>=prefix.Length);
                    reader.Add(name,start,stored-prefix.Length,Storage.KogadoPrefix,mask:prefix);
                }
                else
                {
                    int expanded=OutputLength(U32(index.AsSpan(p+12)));
                    FrameGeometry? geometry=null;
                    if(dds)
                    {
                        uint id=U32(index.AsSpan(p+16));
                        Check(id<imageHeaders!.Length);
                        geometry=imageHeaders[id];
                    }
                    reader.Add(name,start,stored,dds?Storage.KogadoImage:Storage.KogadoLz,expanded,frame:geometry);
                }
            }
            position=end;
        }
    }

    private static byte[] ReadKogadoIndex(DirectoryReader reader,ref long at)
    {
        byte[] header=reader.Read(at,12);
        int size=checked((int)U32(header)),expanded=OutputLength(U32(header.AsSpan(8)));
        Check(size>12);
        var coded=reader.Read(at+12,size-12);
        at+=size;
        InvertBytes(coded);
        return LegacyCompression.Lzss(coded,reader.Cancellation,expanded);
    }

    private static string ReadKogadoName(ReadOnlySpan<byte> names,int at)
    {
        Check(at>=0 && (at&1)==0 && at<names.Length-1);
        int tail=at;
        while(tail+1<names.Length && U16(names[tail..])!=0)tail+=2;
        Check(tail>at && tail<names.Length-1);
        return System.Text.Encoding.Unicode.GetString(names[at..tail]);
    }

    private static byte[] RestoreKogado(byte[] data,Entry entry,CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]^=255;
        }
        if(entry.Method==Storage.KogadoPrefix)return PrefixedImage(data,entry.Buffer!);
        var pixels=LegacyCompression.Lzss(data,token,entry.Expanded);
        if(entry.Method==Storage.KogadoLz)return pixels;
        var frame=entry.Frame!;
        Check((long)frame.Width*frame.Height*4==pixels.Length);
        if(frame.Packing==0)
        {
            for(int i=3;i<pixels.Length;i+=4)pixels[i]=255;
        }
        return LegacyPictures.EncodeBgra(frame.Width,frame.Height,pixels,token);
    }

    private static int CaramelU24(ReadOnlySpan<byte> data,int at)
    {
        Check(at>=0 && at<=data.Length-3);
        return data[at]<<16|data[at+1]<<8|data[at+2];
    }

    private static uint U32Be(ReadOnlySpan<byte> bytes)=>BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static void InvertBytes(Span<byte> bytes)
    {
        for(int i=0;i<bytes.Length;i++)bytes[i]^=255;
    }
}
