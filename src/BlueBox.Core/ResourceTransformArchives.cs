using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ApplyMasysNameMask(Span<byte> label)
    {
        ReadOnlySpan<byte> key="Powerd by Masys"u8;
        for(int i=0;i<label.Length;i++)label[i]^=key[i%key.Length];
    }

    private static void ReadMasysMgs(DirectoryReader reader)
    {
        int count=Count(reader.Word(32));
        Check(count<=short.MaxValue);
        bool masked=reader.Word(3)==100;
        long at=34,first=reader.Length;
        for(int i=0;i<count;i++)
        {
            var fields=reader.Read(at,10);
            int width=fields[9],format=fields[0];
            Check(width>0);
            byte[] label=reader.Read(at+10,width);
            if(masked)ApplyMasysNameMask(label);
            string name=CString(label);
            var entry=reader.Read(at+10+width,8);
            long length=U32(entry),start=U32(entry.AsSpan(4));
            first=Math.Min(first,start);
            if(format==0)
            {
                int layout=U16(fields.AsSpan(1)),channels=layout&0x7fff,rate=checked((int)U32(fields.AsSpan(3))),size=U16(fields.AsSpan(7));
                Check(channels is >=1 and <=8 && rate is >0 and <=384000);
                bool adp=(layout&0x8000)!=0;
                reader.Add(Path.ChangeExtension(name,".wav"),start,length,adp?Storage.MasysAdp:Storage.Pcm,rate,channels:channels,bits:size);
            }
            else reader.Add(Path.ChangeExtension(name,format==1?".mid":null),start,length);
            at+=18+width;
        }
        Check(first>=at);
    }

    private static void ReadDaiPac(DirectoryReader reader)
    {
        var h=reader.Read(0,22);
        Check(At(h,"DAI_SYSTEM_01000"u8));
        int count=Count(BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(16))),size=BigInt(h.AsSpan(18));
        Check(size>0);
        byte[] index=reader.Read(22,size);
        for(int i=0;i<index.Length;i++)
        {
            if((i&65535)==0)reader.Cancellation.ThrowIfCancellationRequested();
            index[i]=(byte)(index[i]-i-40);
        }
        int at=0;
        var entries=new (string Name,long Offset)[count];
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int comma=Array.IndexOf(index,(byte)',',at);
            Check(comma>at && comma<=index.Length-6);
            string name=Japanese.GetString(index,at,comma-at);
            long position=BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(comma+1));
            Check(position>=22L+size && position<reader.Length && (i==0 || position>entries[i-1].Offset));
            entries[i]=(name,position);
            at=comma+6;
        }
        Check(at==index.Length);
        for(int i=0;i<count;i++)
        {
            var item=entries[i];
            long length=(i+1<count?entries[i+1].Offset:reader.Length)-item.Offset;
            var prefix=reader.Read(item.Offset,(int)Math.Min(length,16));
            bool wrapped=prefix.Length==16 && At(prefix,"HA0"u8) && 16+prefix[3]<length;
            string name=Path.GetExtension(item.Name).Length==0 && !wrapped?
                reader.Auto(item.Name,item.Offset,length):item.Name;
            reader.Add(name,item.Offset,length,wrapped?Storage.DaiWrapper:Storage.Plain);
        }
    }

    private static int BigInt(ReadOnlySpan<byte> data)=>BinaryPrimitives.ReadInt32BigEndian(data);

    private static byte[] RestoreDaiWrapper(byte[] data,CancellationToken token)
    {
        int header=16+data[3],expanded=BigInt(data.AsSpan(4));
        uint modes=U32(data.AsSpan(8));
        Check(header<data.Length);
        byte[] bytes=data[header..];
        for(;modes!=0;modes<<=8)
        {
            token.ThrowIfCancellationRequested();
            switch(modes>>24)
            {
                case 0: break;
                case 2:
                    byte[] reordered=new byte[bytes.Length];
                    for(int c=0,src=0;c<3;c++)
                    {
                        for(int dst=c;dst<reordered.Length;dst+=3)reordered[dst]=bytes[src++];
                    }
                    bytes=reordered;
                    break;
                case 3:
                    for(int i=1;i<bytes.Length;i++)
                    {
                        if((i&65535)==0)token.ThrowIfCancellationRequested();
                        bytes[i]=(byte)(bytes[i]+bytes[i-1]);
                    }
                    break;
                case 4: bytes=ExpandDaiBlocks(bytes,token);break;
                default: throw new InvalidDataException("DAI 包内 HA0 使用了待核的转换编号。");
            }
        }
        // The field is unused by the original for untransformed HA0 data.
        Check(expanded==0 || expanded==bytes.Length);
        return bytes;
    }

    private static byte[] ExpandDaiBlocks(byte[] input,CancellationToken token)
    {
        Check(input.Length>=13);
        int size=BigInt(input),control=12,body=checked(12+BigInt(input.AsSpan(8)));
        Check(size is >0 and <=LegacyCompression.MaxOutput && body>12 && body<=input.Length);
        byte[] output=new byte[size];
        int current=body,flags=0;
        for(int dest=0;dest<size;)
        {
            if((flags&256)==0)
            {
                token.ThrowIfCancellationRequested();
                Check(control<body);
                flags=input[control++]|0xff00;
            }
            Check(current<input.Length);
            if((flags&1)==0)output[dest++]=input[current++];
            else
            {
                Check(current<input.Length-1);
                int distance=input[current++],count=input[current++];
                Check(distance>0 && distance<=dest && count>0 && count<=size-dest);
                for(int i=0;i<count;i++,dest++)output[dest]=output[dest-distance];
            }
            flags>>=1;
        }
        return output;
    }

    private static string[] OzListFiles(string path)
    {
        string standalone=Path.ChangeExtension(path,".lst");
        if(File.Exists(standalone))return [standalone];
        string directory=Path.GetDirectoryName(path)!;
        string list=Path.Combine(directory,"lists.lst"),bank=Path.Combine(directory,"lists.bin");
        return File.Exists(list) && File.Exists(bank)?[list,bank]:[];
    }

    private static void ReadPatisserieOz(DirectoryReader reader)
    {
        Check(At(reader.Read(0,8),[79,90,0,1,79,70,83,84]));
        int count=Whole(reader.Dword(8),4);
        long start=12+4L*count;
        byte[] table=reader.Read(12,4*count);
        string stem=reader.Stem;
        string suffix=stem.EndsWith("flac",StringComparison.OrdinalIgnoreCase)?".flac":
            stem.EndsWith("ogg",StringComparison.OrdinalIgnoreCase)?".ogg":"";
        if(suffix.Length>0)stem=stem[..^(suffix.Length-1)];
        string[] names=ReadOzNames(reader);
        for(int i=0;i<count;i++)
        {
            long offset=U32(table.AsSpan(i*4)),end=i+1==count?reader.Length:U32(table.AsSpan(i*4+4));
            Check(offset>=start && end>=offset && end<=reader.Length);
            string name=i<names.Length?names[i]:stem+"#"+i.ToString("D5",CultureInfo.InvariantCulture);
            if(suffix.Length>0)name=Path.ChangeExtension(name,suffix);
            var h=reader.Read(offset,(int)Math.Min(end-offset,12));
            if(At(h,"DFLT"u8))
            {
                Check(h.Length==12);
                long size=U32(h.AsSpan(4));
                Check(size>0 && size<=end-offset-12);
                reader.Add(name,offset+12,size,Storage.Zlib,checked((int)U32(h.AsSpan(8))));
                continue;
            }
            if(At(h,"DATA"u8))
            {
                Check(h.Length>=8);
                long size=U32(h.AsSpan(4));
                Check(size<=end-offset-8);
                offset+=8;
                if(suffix.Length==0)
                {
                    if(size>=4 && At(reader.Read(offset,4),"fLaC"u8))name=Path.ChangeExtension(name,".flac");
                    else name=reader.Auto(name,offset,size);
                }
                end=offset+size;
            }
            reader.Add(name,offset,end-offset);
        }
    }

    private static string[] ReadOzNames(DirectoryReader reader)
    {
        string[] files=OzListFiles(reader.PathName);
        if(files.Length==0)return [];
        byte[] raw=Sidecar(reader,Path.GetFileName(files[0]));
        if(files.Length==1)return OzLines(raw,trim:false);
        string[] volumes=OzLines(raw,trim:false);
        int volume=Array.FindIndex(volumes,n=>n.Equals(reader.Stem,StringComparison.OrdinalIgnoreCase));
        if(volume<0)return [];
        byte[] bank=Sidecar(reader,"lists.bin");
        Check(bank.Length>=16 && At(bank,[79,90,0,1,79,70,83,84]));
        int count=Whole(U32(bank.AsSpan(8)),4);
        Check(volume<count && 12+4L*count<=bank.Length);
        int at=checked((int)U32(bank.AsSpan(12+4*volume)));
        Check(at>=12+4*count && at<=bank.Length-8);
        var entry=bank.AsSpan(at);
        int size=checked((int)U32(entry[4..]));
        if(At(entry,"DATA"u8))
        {
            Check(size<=entry.Length-8);
            return OzLines(entry.Slice(8,size),trim:true);
        }
        Check(At(entry,"DFLT"u8) && size>0 && size<=entry.Length-12);
        return OzLines(LegacyCompression.Inflate(entry.Slice(12,size),reader.Cancellation,checked((int)U32(entry[8..]))),trim:true);
    }

    private static string[] OzLines(ReadOnlySpan<byte> data,bool trim)
    {
        var names=new List<string>();
        using var input=new StringReader(Japanese.GetString(data));
        while(input.ReadLine() is {} line)
        {
            Check(names.Count<200000);
            names.Add(trim?line.Trim():line);
        }
        return names.ToArray();
    }

    private static void ReadNekoGpc7(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long start=8+4L*count;
        byte[] table=reader.Read(8,4*count);
        for(int i=0;i<count;i++)
        {
            long at=U32(table.AsSpan(i*4)),end=i+1<count?U32(table.AsSpan(i*4+4)):reader.Length;
            Check(at>=start && end>=at+8 && end<=reader.Length);
            byte[] head=reader.Read(at,8);
            long packed=U32(head),expanded=U32(head.AsSpan(4)),length=packed!=0?packed:expanded;
            Check(length>0 && length<=end-at-8);
            at+=8;
            string name=reader.Stem+"#"+i.ToString("D4",CultureInfo.InvariantCulture);
            if(packed>0 && (expanded<=0 || expanded>LegacyCompression.MaxOutput))
            {
                reader.Add(name,at,length,Storage.Unsupported);
                continue;
            }
            if(length>=16)
            {
                var inspect=reader.Read(at,(int)Math.Min(length,192));
                try
                {
                    if(packed!=0)inspect=ExpandNekoCommands(inspect,(int)Math.Min(expanded,16),reader.Cancellation);
                    name=GpcPreviewName(name,inspect);
                }
                catch(InvalidDataException){ }
            }
            bool decode=packed>0 || length is >4 and <65536 && reader.Word(at+2)==length-4;
            reader.Add(name,at,length,decode?Storage.NekoGpc7:Storage.Plain,
                decode?checked((int)expanded):0,packed!=0?(byte)1:(byte)0);
        }
    }

    private static string GpcPreviewName(string name,byte[] data)
    {
        if(data.Length>=4 && (U32(data)==0x020000 || U32(data)==0x0a0000))return Path.ChangeExtension(name,".tga");
        if(data.Length>=4 && At(data,[255,216,255]))return Path.ChangeExtension(name,".jpg");
        return DecodedMediaName(name,data);
    }

    private static byte[] RestoreNekoGpc7(byte[] data,int size,bool packed,CancellationToken token)
    {
        if(packed)data=ExpandNekoCommands(data,size,token);
        if(data.Length is <=4 or >=65536 || U16(data.AsSpan(2))!=data.Length-4)return data;
        int count=U16(data);
        Check(count>0);
        byte[] result=new byte[count];
        int at=4,flags=0,mask=0;
        for(int dst=0;dst<count;)
        {
            if(mask==0)
            {
                token.ThrowIfCancellationRequested();
                flags=Take();
                mask=128;
            }
            if((flags&mask)==0)result[dst++]=(byte)Take();
            else
            {
                int v=Take(),offset=(Take()<<4)+(v>>4)+1,copy=Math.Min((v&15)+3,count-dst);
                Check(offset<=dst);
                for(int j=0;j<copy;j++,dst++)result[dst]=result[dst-offset];
            }
            mask>>=1;
        }
        return result;

        int Take(){Check(at<data.Length);return data[at++];}
    }

    private static byte[] ExpandNekoCommands(byte[] data,int size,CancellationToken token)
    {
        Check(size is >0 and <=LegacyCompression.MaxOutput);
        byte[] result=new byte[size];
        int at=0;
        for(int dest=0;dest<size;)
        {
            token.ThrowIfCancellationRequested();
            int command=Take();
            if(command<32)
            {
                long literal=command switch
                {
                    <29=>command+1,29=>Take()+30,30=>(Take()<<8)+Take()+286,_=>LongCount()
                };
                int count=(int)Math.Min(size-dest,literal);
                Check(count>0 && count<=data.Length-at);
                data.AsSpan(at,count).CopyTo(result.AsSpan(dest));
                at+=count;
                dest+=count;
                continue;
            }
            int sub=command&0x60;
            bool shortCopy=command<128 && sub==0x20;
            int distance=(shortCopy?(command>>2)&7:((command&31)<<8)|Take())+1;
            long length=command>=128?(command>>5)&3:sub switch
            {
                0x20=>command&3,0x40=>Take()+4,_=>LongCount()
            };
            int copies=(int)Math.Min(size-dest,length+3);
            Check(distance<=dest && copies>0);
            for(int n=0;n<copies;n++,dest++)result[dest]=result[dest-distance];
        }
        return result;

        int Take(){Check(at<data.Length);return data[at++];}
        long LongCount()=>((long)Take()<<24)|((long)Take()<<16)|((long)Take()<<8)|(uint)Take();
    }
}
