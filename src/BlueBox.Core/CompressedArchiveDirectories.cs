using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadCompressionArchive(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "NCL/URAN": ReadUranArchive(reader);break;
            case "PBX": ReadPandoraArchive(reader);break;
            case "SPC/CRI": ReadCriTextures(reader);break;
            default: ReadGraphicsContainer(reader,tag);break;
        }
    }

    private static void ReadUranArchive(DirectoryReader reader)
    {
        Check(reader.Length<=uint.MaxValue);
        for(long at=0;at<reader.Length;)
        {
            long stored=reader.Dword(at);
            if(stored==0)break;
            uint expanded=reader.Dword(at+4);
            int width=reader.Word(at+8);
            Check(width is >0 and <=256);
            string name=CString(reader.Read(at+10,width));
            long prefix=at+10+width;
            long offset=prefix+6+reader.Word(prefix+4);
            Check(offset<=reader.Length-stored);
            int codec=reader.Byte(offset)-10;
            reader.Add(name,offset+1,stored-1,codec is >=1 and <=3?Storage.UranPayload:Storage.Unsupported,
                expanded==0?0:OutputLength(expanded),key:unchecked((byte)codec));
            at=offset+stored;
        }
    }

    private static byte[] RestoreUranEntry(byte[] data, Entry entry, CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]=unchecked((byte)(data[i]-10));
        }
        int? expanded=entry.Expanded==0?null:entry.Expanded;
        return entry.Key switch
        {
            1=>data,
            2=>LegacyCompression.Inflate(data,token,expanded),
            3=>Bzip2Payload.Decode(data,token,expanded),
            _=>throw new InvalidDataException("NCL 压缩方式未知"),
        };
    }

    private static void ReadPandoraArchive(DirectoryReader reader)
    {
        long position=reader.Dword(12);
        int count=Whole(position-16,16);
        Check(position<reader.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=reader.Read(16+16L*i,16);
            long next=U32(row.AsSpan(12)),length=next-position;
            Check(length>=0 && next<=reader.Length);
            string name=CString(row.AsSpan(0,12));
            if(length>16 && At(reader.Read(position,4),"MvDc"u8))
                reader.Add(name,position+16,length-16,Storage.PandoraPayload,OutputLength(reader.Dword(position+8)));
            else reader.Add(name,position,length);
            position=next;
        }
    }

    private static byte[] RestorePandoraEntry(byte[] data,int length,CancellationToken token)
    {
        byte[] output=new byte[length];
        int read=0,written=1;
        output[0]=(byte)Read();
        while(written<length)
        {
            token.ThrowIfCancellationRequested();
            int control=Read();
            if(control<0x80)
            {
                if(control>=0x60)
                {
                    // The Pandora.box reader consumes this two-byte field before the literal run.
                    ReadBig();
                }
                int literal=control<0x40?control+1:65+((control&31)<<8)+Read();
                Check(literal<=length-written && literal<=data.Length-read);
                data.AsSpan(read,literal).CopyTo(output.AsSpan(written));
                read+=literal;
                written+=literal;
                continue;
            }

            int count,distance;
            if(control>=0xc0)
            {
                count=3;
                distance=257+((control&63)<<8)+Read();
            }
            else
            {
                count=control switch
                {
                    >=0xb0=>2067+((control&7)<<16)+ReadBig(),
                    >=0xa0=>19+((control&7)<<8)+Read(),
                    _=>3+(control&15),
                };
                int mode=control>=0xa0?8:16;
                distance=(control&mode)!=0?257+ReadBig():1+Read();
            }
            Check(distance<=written && count<=length-written);
            for(int i=0;i<count;i++,written++)output[written]=output[written-distance];
        }
        return output;

        int Read()
        {
            Check(read<data.Length);
            return data[read++];
        }

        int ReadBig()=>(Read()<<8)|Read();
    }

    private static void ReadCriTextures(DirectoryReader reader)
    {
        int size=OutputLength(reader.Dword(0));
        Check(size is >32 and <=0x5000000 && reader.Length>4);
        var data=LegacyCompression.Lzss(reader.Read(4,checked((int)reader.Length-4),LegacyCompression.MaxOutput),
            reader.Cancellation,size);
        int subfolders=0;
        Visit(0,data.Length,"",0);

        void Visit(int start,int end,string folder,int depth)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(depth<32 && start<=end-16);
            long indexLength=U32(data.AsSpan(start));
            int count=Whole(indexLength,16);
            Check(indexLength<=end-start);
            for(int i=0;i<count;i++)
            {
                var row=data.AsSpan(start+16*i,16);
                long relative=U32(row),length=U32(row[4..]);
                Check(relative>=indexLength && length>=32 && relative+length<=end-start);
                int at=checked(start+(int)relative);
                var content=data.AsSpan(at,(int)length);
                if(At(content,"xtx\0"u8))
                {
                    string name=reader.Stem+"#"+reader.Rows.Count.ToString("D4",CultureInfo.InvariantCulture)+".xtx";
                    reader.Memory(Path.Combine(folder,name),content.ToArray());
                }
                else
                {
                    Check(subfolders<200000);
                    string child=(subfolders++).ToString("D4",CultureInfo.InvariantCulture);
                    Visit(at,at+(int)length,Path.Combine(folder,child),depth+1);
                }
            }
        }
    }
}
