using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record NexasEntry(string Name,long Offset,long Size,int Expanded);

    private static void ReadNexasPac(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4)),packing=checked((int)reader.Dword(8));
        Check(packing is >=0 and <=4);
        List<NexasEntry>? entries=OldTable(32)??OldTable(64);
        if(entries==null)
        {
            int expanded=count*76;
            long packed=reader.Dword(reader.Length-4),at=reader.Length-4-packed;
            Check(packed>0 && packed<=2L*expanded && at>=12);
            var data=reader.Read(at,(int)packed);
            for(int i=0;i<data.Length;i++)data[i]^=255;
            entries=NexasTable(LegacyCompression.Huffman(data,expanded,reader.Cancellation),count,64,12,at);
        }
        foreach(var row in entries)
        {
            var method=packing switch
            {
                0=>Storage.Plain,
                1=>Storage.Lzss,
                2=>Storage.Huffman,
                4 when row.Size==row.Expanded=>Storage.Plain,
                _=>Storage.Zlib
            };
            reader.Add(row.Name,row.Offset,row.Size,method,row.Expanded);
        }

        List<NexasEntry>? OldTable(int nameWidth)
        {
            int length=count*(nameWidth+12);
            long first=12L+length;
            if(first>=reader.Length)return null;
            try{return NexasTable(reader.Read(12,length),count,nameWidth,first,reader.Length);}
            catch(Exception e) when(e is InvalidDataException or OverflowException or DecoderFallbackException){return null;}
        }
    }

    private static List<NexasEntry> NexasTable(byte[] data,int count,int width,long minimum,long maximum)
    {
        List<NexasEntry> result=new(count);
        int rowLength=width+12;
        for(int i=0;i<count;i++)
        {
            var row=data.AsSpan(rowLength*i,rowLength);
            string name=CatalogArchives.SafeName(CString(row[..width]));
            var values=row[width..];
            long at=U32(values),bytes=U32(values[8..]);
            int expanded=checked((int)U32(values[4..]));
            Check(at>=minimum && at<=maximum && bytes<=maximum-at);
            result.Add(new(name,at,bytes,expanded));
        }
        return result;
    }

    private static void ReadDpm(DirectoryReader reader)
    {
        bool appended=At(reader.Read(0,4),"MZ"u8);
        long start=appended?PeOverlayStart(reader):0;
        var header=reader.Read(start,16);
        Check(At(header,"DPMX"u8));
        int count=Count(U32(header.AsSpan(8)));
        long indexAt=start+16+U32(header.AsSpan(12)),dataAt=start+U32(header.AsSpan(4));
        var index=reader.Read(indexAt,32*count);
        long indexEnd=indexAt+index.Length;
        Check(dataAt>=indexEnd && dataAt<=reader.Length);
        uint remainder=unchecked((uint)(reader.Length-indexEnd));
        uint archiveKey=appended?DpmProgramKey(reader,start):0;
        byte alpha=appended?(byte)(((archiveKey>>16&255)*(archiveKey&255)/3)^remainder):(byte)0xaa;
        byte beta=appended?(byte)(((archiveKey>>8&255)*(archiveKey>>24)/5)^remainder^0xaa):(byte)0x55;
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(32*i,32);
            uint entryKey=U32(row[20..]);
            byte[]? mask=entryKey==0?null:
                [(byte)(alpha+((entryKey>>16)^(entryKey+0x5a))),(byte)(beta+((entryKey>>24)^((entryKey>>8)+0xa5)))];
            reader.Add(CString(row[..16]),dataAt+U32(row[24..]),U32(row[28..]),entryKey==0?Storage.Plain:Storage.DpmBytes,mask:mask);
        }
    }

    private static uint DpmProgramKey(DirectoryReader reader,long start)
    {
        try
        {
            using var file=File.OpenRead(reader.PathName);
            using var pe=new PEReader(file);
            string text=unchecked((uint)(start-0x10000L)).ToString(CultureInfo.InvariantCulture)+'\0';
            byte[] mark=Encoding.ASCII.GetBytes(text);
            foreach(string name in new[]{".rdata",".data"})
            {
                foreach(var section in pe.PEHeaders.SectionHeaders.Where(s=>s.Name==name && s.SizeOfRawData>0))
                {
                    var bytes=reader.Read(section.PointerToRawData,section.SizeOfRawData);
                    int at=bytes.AsSpan().IndexOf(mark);
                    if(at>=0)
                    {
                        Check(at<=bytes.Length-27);
                        return U32(bytes.AsSpan(at+23));
                    }
                }
            }
            return 0xac52ae58;
        }
        catch(BadImageFormatException e){throw new InvalidDataException("DPM 附带区的 PE 段表无效。",e);}
    }

    private static byte[] RestoreDpm(byte[] data,byte[] key,CancellationToken token)
    {
        byte previous=0;
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]=previous=(byte)(previous+(key[0]^data[i])-key[1]);
        }
        return data;
    }

    private static void ReadSpack(DirectoryReader reader)
    {
        var head=reader.Read(0,24);
        Check(At(head,"SPack\0"u8) && U16(head.AsSpan(6))==1);
        int count=Count(U32(head.AsSpan(16)));
        long boundary=24L+U32(head.AsSpan(8));
        var index=reader.Read(boundary,56*count);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(56*i,56);
            long at=24L+U32(row[32..]),size=U32(row[40..]);
            int length=checked((int)U32(row[36..]));
            Check(at<=boundary && size<=boundary-at);
            var storage=row[44] switch
            {
                0=>Storage.Plain,
                1=>Storage.Xor,
                2=>Storage.SpackLz,
                _=>Storage.Unsupported
            };
            reader.Add(CString(row[..32]),at,size,storage,length,key:255);
        }
    }

    private static byte[] RestoreSpack(byte[] input,int length,CancellationToken token)
    {
        Check(length>0 && length<=LegacyCompression.MaxOutput);
        byte[] output=new byte[length];
        uint mask=0,flags=0;
        int pos=0,at=0;
        while(at<length)
        {
            if(mask==0)
            {
                token.ThrowIfCancellationRequested();
                Check(pos<=input.Length-4);
                flags=U32(input.AsSpan(pos));
                pos+=4;
                mask=0x80000000;
            }
            Check(pos<input.Length);
            int value=input[pos++];
            if((flags&mask)==0)
                output[at++]=(byte)value;
            else
            {
                int n=value>>4,back=value&15;
                if(n==15)
                {
                    Check(pos<=input.Length-2);
                    n=U16(input.AsSpan(pos));
                    pos+=2;
                }
                else if(n==14)
                {
                    Check(pos<input.Length);
                    n=input[pos++];
                }
                else n++;
                if(back<10)back++;
                else
                {
                    Check(pos<input.Length);
                    back=((back-10)<<8)|input[pos++];
                }
                Check(back>0 && back<=at && n>0);
                n=Math.Min(n,length-at);
                for(int i=0;i<n;i++,at++)output[at]=output[at-back];
            }
            mask>>=1;
        }
        return output;
    }

    private static void ReadOmi(DirectoryReader reader)
    {
        const int window=4096;
        long consumed=0;
        byte[] buffer=[];
        int cursor=0;
        uint key=7654321;
        var names=new List<(string Name,uint Size)>();
        var lineBuffer=new byte[1024];
        string number=Line();
        Check(int.TryParse(number,NumberStyles.Integer,CultureInfo.InvariantCulture,out int count));
        Count(count);
        for(int i=0;i<count;i++)
        {
            string name=CatalogArchives.SafeName(Line());
            string field=Line();
            Check(uint.TryParse(field,NumberStyles.Integer,CultureInfo.InvariantCulture,out uint size));
            names.Add((name,size));
        }
        foreach(var (name,size) in names)
        {
            var kind=AssetKinds.Classify(name,reader.FileName);
            reader.Add(name,consumed,size,Storage.OmiPayload,key:kind.Kind=="image"?(byte)1:(byte)0);
            consumed+=size;
        }

        string Line()
        {
            int used=0;
            while(consumed<reader.Length)
            {
                if(cursor==buffer.Length)
                {
                    reader.Cancellation.ThrowIfCancellationRequested();
                    buffer=reader.Read(consumed,(int)Math.Min(window,reader.Length-consumed));
                    cursor=0;
                }
                consumed++;
                byte item=(byte)(RotateArchiveByte(buffer[cursor++],7)-key);
                key=unchecked(5*key-3);
                if(item==10)return Japanese.GetString(lineBuffer,0,used).TrimEnd('\r');
                Check(used<lineBuffer.Length);
                lineBuffer[used++]=item;
            }
            throw new InvalidDataException("OMI 名表行未完整结束。");
        }
    }

    private static byte[] RestoreOmi(byte[] body,Entry entry,CancellationToken token)
    {
        uint key=7654321,scale=5,add=unchecked((uint)-3);
        for(long offset=entry.Offset;offset>0;offset>>=1)
        {
            if((offset&1)!=0)key=unchecked(scale*key+add);
            add=unchecked(add*(scale+1));
            scale=unchecked(scale*scale);
        }
        for(int i=0;i<body.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            body[i]=(byte)(RotateArchiveByte(body[i],7)-key);
            key=unchecked(5*key-3);
        }
        if(entry.Key==0)return body;
        Check(body.Length>=6);
        uint words=U32(body);
        Check(words>0 && words<=LegacyCompression.MaxOutput/2);
        int marker=U16(body.AsSpan(4)),src=6,outAt=0;
        var output=new byte[(int)words*2];
        while(outAt<output.Length)
        {
            if((outAt&65535)==0)token.ThrowIfCancellationRequested();
            Check(src<=body.Length-2);
            int value=U16(body.AsSpan(src)),count=1;
            src+=2;
            if(value==marker)
            {
                Check(src<=body.Length-4);
                value=U16(body.AsSpan(src));
                count=Math.Max(1,(int)U16(body.AsSpan(src+2)));
                src+=4;
            }
            Check(count<=(output.Length-outAt)/2);
            for(int i=0;i<count;i++)
            {
                output[outAt++]=(byte)value;
                output[outAt++]=(byte)(value>>8);
            }
        }
        return output;
    }

    private static void ReadPcs(DirectoryReader reader)
    {
        var h=reader.Read(0,16);
        int version=U16(h.AsSpan(4)),count=Count(U32(h.AsSpan(8)));
        long start=U32(h.AsSpan(12));
        Check(version is >=1 and <=6 && start>16 && start<=reader.Length);
        var index=reader.Read(16,checked((int)(start-16)));
        if(version==6)index=UnshufflePcs(index,(uint)U16(h.AsSpan(6)));
        int at=0;
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            if(version>1)
            {
                int optional=StringBytes();
                if(optional==0)break;
                at+=optional;
            }
            int size=StringBytes();
            if(size==0)break;
            int end=index.AsSpan(at,size).IndexOf((byte)0);
            if(end<0)end=size;
            int checksum=0;
            for(int j=0;j<end;j++)
            {
                byte value=(byte)RotateArchiveByte(index[at+j],4);
                index[at+j]=value;
                checksum=(checksum+value)&255;
            }
            string name=Japanese.GetString(index,at,end);
            uint hash=version==6?System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(
                SHA1.HashData(index.AsSpan(at,size-1))):0;
            at+=size;
            Check(at<=index.Length-16);
            if(version>=4)
            {
                for(int j=0;j<4;j++)
                {
                    int key=(-1-checksum)+((checksum+(17<<j))&0x33);
                    index[at+j]=(byte)(key-index[at+j]);
                    index[at+j+4]=(byte)(key-index[at+j+4]);
                }
            }
            reader.Add(name,start+U32(index.AsSpan(at)),U32(index.AsSpan(at+4)),
                version>=4?Storage.PcsPrefix:Storage.Plain,unchecked((int)hash),(byte)checksum,bits:version);
            at+=16;
        }

        int StringBytes()
        {
            Check(at<=index.Length-4);
            int size=checked((int)U32(index.AsSpan(at)));
            if(size==0)return 0;
            Check(size<=1024 && size<=index.Length-at-5);
            at+=5;
            return size;
        }
    }

    private static byte[] UnshufflePcs(byte[] data,uint seed)
    {
        const int parts=32;
        int size=data.Length/parts;
        if(size==0)return data;
        byte[] output=new byte[data.Length];
        uint used=0;
        var twist=new ArchiveTwister(seed);
        for(int part=0;part<parts;part++)
        {
            int from=(int)(twist.Next()&31);
            while((used&(1u<<from))!=0)from=(from+1)&31;
            used|=1u<<from;
            data.AsSpan(from*size,size).CopyTo(output.AsSpan(part*size));
        }
        data.AsSpan(parts*size).CopyTo(output.AsSpan(parts*size));
        return output;
    }

    private static byte[] RestorePcs(byte[] data,Entry entry)
    {
        int head=Math.Min(512,data.Length);
        var prefix=data.AsSpan(0,head);
        if(entry.Bits==6)UnshufflePcs(prefix.ToArray(),unchecked((uint)entry.Expanded)).CopyTo(prefix);
        for(int i=0;i<head;i++)prefix[i]=(byte)(entry.Key-1-prefix[i]);
        return data;
    }
}
