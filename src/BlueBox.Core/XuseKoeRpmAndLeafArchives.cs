using System.Buffers.Binary;
using System.Numerics;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool IsXuseMediaArchive(string key)=>key is "KOTORI/Xuse" or "WAG" or "KOE" or "ARC/RPM" or "VIDEO/LEAF";

    private static bool XuseMediaCandidate(ReadOnlySpan<byte> header,long length,string key)=>key switch {
        "KOTORI/Xuse"=>header.Length>=0x18 && KotoriStamp(header,"KOTORI"u8),
        "WAG"=>header.Length>=0x4a && (At(header,"WAG@"u8) || At(header,"GAF4"u8)),
        "KOE"=>header.Length>=32,
        "ARC/RPM"=>header.Length>=8 && U32(header) is >0 and <=200000 && 4+28L*U32(header)<length,
        "VIDEO/LEAF"=>LeafVideoExtension(header,length)!=null,
        _=>false
    };

    private static void ReadXuseMediaArchive(DirectoryReader reader,string key)
    {
        switch(key)
        {
            case "KOTORI/Xuse": ReadKotori(reader);break;
            case "WAG": ReadXuseWag(reader);break;
            case "KOE": ReadKoeArchive(reader);break;
            case "ARC/RPM": ReadRpmArchive(reader);break;
            case "VIDEO/LEAF": ReadLeafVideo(reader);break;
        }
    }

    private static bool KotoriStamp(ReadOnlySpan<byte> data,ReadOnlySpan<byte> stamp)=>
        At(data,stamp) && U32(data[6..])==0x1a1a00 && U32(data[0x10..])==0x0100a618;

    private static void ReadKotori(DirectoryReader reader)
    {
        Check(KotoriStamp(reader.Read(0,0x18),"KOTORI"u8));
        int count=Count(reader.Word(0x14));
        byte[] table=reader.Read(0x18,count*6);
        long minimum=0x18+table.Length,offset=U32(table);
        for(int i=0;i<count;i++)
        {
            long next=i+1==count?reader.Length:U32(table.AsSpan((i+1)*6));
            Check(offset>=minimum && next>=offset && next<=reader.Length);
            long length=next-offset;
            string name=AssetOrdinal(reader.Stem,i,4)+".ogg";
            if(length>=0x32 && KotoriStamp(reader.Read(offset,0x14),"KOTORi"u8))
                reader.Add(name,offset+0x32,length-0x32,Storage.RepeatingMask,mask:reader.Read(offset+0x20,16));
            else reader.Add(name,offset,length);
            offset=next;
        }
    }

    private static void ReadXuseWag(DirectoryReader reader)
    {
        var header=reader.Read(0,0x4a).AsSpan();
        int version=U16(header[4..]);
        Check((At(header,"WAG@"u8) || At(header,"GAF4"u8)) && version is 0x200 or 0x300 && reader.Length<=uint.MaxValue);
        int count=Count(U32(header[0x46..]));
        string filename=version==0x200?reader.FileName:reader.FileName.ToLowerInvariant();
        string stem=Path.GetFileNameWithoutExtension(filename);
        byte[] filenameKey=XuseWagKey(Japanese.GetBytes(filename));
        uint position=0x200;
        foreach(byte b in filenameKey)position+=b;
        for(int round=0;round<2;round++)
            foreach(byte b in filenameKey)position=BitOperations.RotateRight(position^b,1);
        long indexOffset=0x4a+position%0x401;
        byte[] indexKey=new byte[count*4-1];
        for(int i=0;i<indexKey.Length;i++)
            indexKey[i]=(byte)(count+(filenameKey[(i+1)%filenameKey.Length]^(filenameKey[i%filenameKey.Length]+i)));
        byte[] index=ReadXuseWagBytes(reader,indexOffset,count*4,indexKey);
        var title=header.Slice(6,64);
        int end=title.IndexOf((byte)0);
        byte[] key=XuseWagKey(end<0?title:title[..end])[..^1];
        long offset=U32(index),minimum=indexOffset+index.Length;
        for(int i=0;i<count;i++)
        {
            long next=i+1==count?reader.Length:U32(index.AsSpan((i+1)*4));
            Check(offset>=minimum && next<=reader.Length && next-offset>=(version==0x200?16:10));
            string fallback=AssetOrdinal(stem,i,4);
            if(version==0x200)ReadXuseWagV2(reader,offset,next,fallback,key);
            else ReadXuseWagV3(reader,offset,next,fallback,key);
            offset=next;
        }
    }

    private static byte[] XuseWagKey(ReadOnlySpan<byte> word)
    {
        Check(!word.IsEmpty);
        int value=0;
        for(int i=0;i<word.Length;i++)value=(((sbyte)word[i]+i)^value)+word.Length;
        var key=new byte[(value&255)+64];
        foreach(byte b in word)value+=(sbyte)b;
        key[1]=(byte)(value>>8);
        value&=15;
        key[0]=(byte)value;
        key[2]=0x46;
        key[3]=0x88;
        for(int i=4;i<key.Length-1;i++)
        {
            value+=(((sbyte)word[i%word.Length]^value)+i)&255;
            key[i]=(byte)value;
        }
        return key;
    }

    private static byte[] ReadXuseWagBytes(DirectoryReader reader,long offset,int count,byte[] key)=>
        MaskArchiveBytes(reader.Read(offset,count),key,(int)(offset%key.Length),reader.Cancellation);

    private static void ReadXuseWagV2(DirectoryReader reader,long start,long end,string name,byte[] key)
    {
        var row=ReadXuseWagBytes(reader,start,8,key).AsSpan();
        long offset=start+16,length=U32(row);
        int nameLength=unchecked((int)U32(row[4..]));
        Check(length<=end-offset && nameLength<=1024 && (nameLength<=0 || nameLength<=end-offset-length));
        if(nameLength>0)
        {
            var bytes=ReadXuseWagBytes(reader,offset+length,nameLength,key).AsSpan();
            if(bytes[^1]=='|')bytes=bytes[..^1];
            if(!bytes.IsEmpty)name=Japanese.GetString(bytes);
        }
        reader.Add(name,offset,length,Storage.XuseWag,mask:key);
    }

    private static void ReadXuseWagV3(DirectoryReader reader,long start,long end,string name,byte[] key)
    {
        var row=ReadXuseWagBytes(reader,start,10,key).AsSpan();
        Check(At(row,"DSET"u8));
        uint count=U32(row[4..]);
        Check(count<=200000 && count<=(end-start-10)/10);
        long cursor=start+10,offset=start,length=end-start;
        bool picture=false,named=false;
        for(int i=0;i<count;i++)
        {
            Check(cursor<=end-10);
            row=ReadXuseWagBytes(reader,cursor,8,key);
            long size=U32(row[4..]),data=cursor+10;
            Check(size>0 && size<=end-data);
            if(!picture && At(row,"PICT"u8))
            {
                Check(size>=6);
                offset=data+6;
                length=size-6;
                picture=true;
            }
            else if(!named && At(row,"FTAG"u8))
            {
                Check(size is >=2 and <=1026);
                var filename=Japanese.GetString(ReadXuseWagBytes(reader,data,(int)size-2,key));
                filename=Regex.Replace(filename,@"^(?:.+:|\.\.)?\\+","");
                if(filename.Length>0)name=filename;
                named=true;
            }
            cursor=data+size;
        }
        reader.Add(name,offset,length,Storage.XuseWag,mask:key,role:picture?"image":"");
    }

    private static byte[] RestoreXuseWag(byte[] data,Entry entry,CancellationToken token)=>
        MaskArchiveBytes(data,entry.Buffer!,(int)(entry.Offset%entry.Buffer!.Length),token);

    private static void ReadKoeArchive(DirectoryReader reader)
    {
        var h=reader.Read(0,32).AsSpan();
        Check(At(h,"KOEPAC\0"u8));
        int count=Count(U32(h[16..]));
        uint rate=U32(h[24..]);
        Check(rate<=int.MaxValue/4);
        if(rate==0)rate=22050;
        var table=reader.Read(32,count*8).AsSpan();
        for(int i=0;i<count;i++)
        {
            var row=table[(i*8)..];
            uint offset=U32(row[4..]);
            int chunks=U16(row[2..]);
            Check(offset>=32+table.Length && chunks<=(LegacyCompression.MaxOutput-44)/4096);
            var lengths=reader.Read(offset,chunks*2).AsSpan();
            int length=lengths.Length;
            for(int c=0;c<chunks;c++)
            {
                int size=U16(lengths[(c*2)..]);
                Check(size==0 || size is >=512 and <=1536);
                length+=size;
            }
            reader.Add(AssetOrdinal(reader.Stem,U16(row),4)+".wav",offset,length,Storage.KoeArchive,
                expanded:(int)rate,channels:chunks,role:"audio");
        }
    }

    private static byte[] RestoreKoeArchive(ReadOnlySpan<byte> data,Entry entry,CancellationToken token)
    {
        int count=entry.Channels;
        var pcm=new byte[count*4096];
        int next=count*2,written=0;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            int bytes=U16(data[(i*2)..]);
            if(bytes==0)continue;
            var input=data.Slice(next,bytes);
            next+=bytes;
            var output=pcm.AsSpan(i*4096,4096);
            if(bytes==1024)
            {
                for(int sample=0;sample<1024;sample++)WriteKoeStereo(output[(sample*4)..],input[sample]);
            }
            else
            {
                int cursor=0,nibble=0;
                byte sample=0;
                for(int j=0;j<1024;j++)
                {
                    int code=NextKoeNibble(input,ref cursor,ref nibble);
                    if(code==15)
                    {
                        int lower=NextKoeNibble(input,ref cursor,ref nibble);
                        code=lower|(NextKoeNibble(input,ref cursor,ref nibble)<<4);
                    }
                    int delta=(code&1)==0?code/2:-(code/2)-1;
                    sample=unchecked((byte)(sample-delta));
                    WriteKoeStereo(output[(j*4)..],sample);
                }
            }
            written=(i+1)*4096;
        }
        byte[] wave=GameAudioPorts.MakeWave(pcm,2,entry.Expanded,16);
        // Original WAV streams seek over silence. A final seek does not extend the returned stream.
        if(written<pcm.Length)Array.Resize(ref wave,44+written);
        return wave;
    }

    private static int NextKoeNibble(ReadOnlySpan<byte> input,ref int cursor,ref int shift)
    {
        Check(cursor<input.Length);
        int code=(input[cursor]>>shift)&15;
        shift^=4;
        if(shift==0)cursor++;
        return code;
    }

    private static void WriteKoeStereo(Span<byte> output,int index)
    {
        int delta=index-128;
        int value=index switch {
            0=>short.MinValue,128=>0,255=>short.MaxValue,
            _=>(2*delta*delta-1)*Math.Sign(delta)
        };
        BinaryPrimitives.WriteInt16LittleEndian(output,(short)value);
        BinaryPrimitives.WriteInt16LittleEndian(output[2..],(short)value);
    }

    private static readonly int[] RpmNameWidths=[32,24,16];

    // Zenos uses the original RPM index cipher and compression with 16-byte names and no flags field.
    private static void ReadRpmZenos(DirectoryReader reader) => ReadRpmArchive(reader, zenos: true);

    private static void ReadRpmArchive(DirectoryReader reader,bool zenos=false)
    {
        int count=Count(reader.Dword(0));
        Check(4+28L*count<reader.Length);
        int indexOffset=4;
        bool packed=true;
        ReadOnlySpan<int> widths=zenos ? [16] : RpmNameWidths;
        var scheme=FindRpmArchiveKey(reader,count,indexOffset,widths);
        if(scheme.Key==null && !zenos)
        {
            uint flag=reader.Dword(4);
            Check(flag<=1);
            packed=flag!=0;
            indexOffset=8;
            scheme=FindRpmArchiveKey(reader,count,indexOffset,widths);
        }
        byte[] key=scheme.Key??throw new InvalidDataException("无法从 RPM 索引恢复旋转密钥");
        int width=scheme.Width,rowLength=width+12;
        var table=reader.Read(indexOffset,count*rowLength);
        long minimum=indexOffset+table.Length;
        for(int i=0;i<table.Length;i++)
        {
            if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
            table[i]=(byte)(table[i]+key[i%key.Length]);
        }
        Check(U32(table.AsSpan(width+8))==minimum);
        var names=zenos?new HashSet<string>(StringComparer.OrdinalIgnoreCase):null;
        for(int i=0;i<count;i++)
        {
            var row=table.AsSpan(i*rowLength,rowLength);
            string name=CString(row[..width],terminated:zenos);
            long length=U32(row[(width+4)..]),offset=U32(row[(width+8)..]);
            Check(length==0 || offset>=minimum);
            int expanded=0;
            if(zenos)
            {
                Check(names!.Add(CatalogArchives.SafeName(name)));
                if(length>0)
                {
                    Check(length<=LegacyCompression.MaxOutput);
                    expanded=OutputLength(U32(row[width..]));
                }
            }
            reader.Add(name,length==0?minimum:offset,length,length>0 && packed?Storage.Lzss:Storage.Plain,expanded);
        }
    }

    private static (int Width,byte[]? Key) FindRpmArchiveKey(
        DirectoryReader reader,int count,int indexOffset,ReadOnlySpan<int> widths)
    {
        int firstLength=widths[0]+12;
        if(reader.Length<indexOffset+firstLength)return default;
        var first=reader.Read(indexOffset,firstLength).AsSpan();
        Span<byte> pattern=stackalloc byte[4];
        foreach(int width in widths)
        {
            int firstOffset=indexOffset+count*(width+12);
            if(firstOffset>=reader.Length)continue;
            BinaryPrimitives.WriteInt32LittleEndian(pattern,firstOffset);
            for(int j=0;j<pattern.Length;j++)pattern[j]=(byte)(first[width+8+j]-pattern[j]);
            int last=first[..width].LastIndexOf(pattern);
            if(last<4)continue;
            int previous=first[..last].LastIndexOf(pattern);
            if(previous<=0)continue;
            var key=new byte[last-previous];
            for(int j=previous;j<last;j++)key[j%key.Length]=(byte)-first[j];
            if(key.All(b=>b is >=0x21 and <=0x7e))return(width,key);
        }
        return default;
    }

    private static string? LeafVideoExtension(ReadOnlySpan<byte> h,long length)
    {
        if(h.Length<16 || length>uint.MaxValue)return null;
        if(BinaryPrimitives.ReadUInt64LittleEndian(h)==0x11cf668e75b22630)return ".wmv";
        if(At(h,"RIFF"u8) && At(h[8..],"AVI "u8))return ".avi";
        return U32(h)==0xba010000?".mpg":null;
    }

    private static void ReadLeafVideo(DirectoryReader reader)
    {
        var extension=LeafVideoExtension(reader.Read(0,16),reader.Length);
        Check(extension!=null);
        reader.Add(reader.Stem+extension,0,reader.Length,role:"video");
    }
}
