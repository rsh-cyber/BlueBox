using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadIkuraGdl(DirectoryReader reader)
    {
        var h=reader.Read(0,32).AsSpan();
        Check(At(h,"SM2MPX10"u8) && reader.Length<=uint.MaxValue && U32(h[12..])<=reader.Length);
        int count=Count(U32(h[8..]));
        var table=reader.Read(32,count*20).AsSpan();
        for(int i=0;i<count;i++)
        {
            var row=table.Slice(i*20,20);
            string name=CString(row[..12]).ToLowerInvariant();
            uint offset=U32(row[12..]),length=U32(row[16..]);
            Check(offset>=32+table.Length && offset<=reader.Length && length<=reader.Length-offset);
            bool script=Path.GetExtension(name) is ".isf" or ".snr";
            var method=script && length>16?Storage.IkuraScript:Storage.Plain;
            if(method==Storage.IkuraScript && At(reader.Read(offset+length-16L,16),"SECRETFILTER100a"u8))method=Storage.Unsupported;
            reader.Add(name,offset,length,method,role:script?"script":"");
        }
    }

    private static byte[] RestoreIkuraScript(byte[] data,CancellationToken token)
    {
        int mode=U16(data.AsSpan(4));
        byte key=data[6];
        if(mode is not (0x9795 or 0xd197 or 0xce89))return data;
        for(int i=8;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            byte value=data[i];
            data[i]=mode switch {0x9795=>(byte)((value>>2)|(value<<6)),0xd197=>(byte)~value,_=>(byte)(value^key)};
        }
        return data;
    }

    private sealed record IdaRow(string Name,uint Offset,uint Expanded,uint Flags,byte Key);

    private static void ReadIda(DirectoryReader reader)
    {
        var h=reader.Read(0,8).AsSpan();
        Check(At(h,"XAF\0"u8) && U32(h[4..])<=0x11400);
        var rows=new List<IdaRow>();
        long cursor=8,indexEnd=reader.Length;
        bool hasPacked=false;
        while(cursor<indexEnd)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(cursor<=indexEnd-4);
            uint recordSize=reader.Dword(cursor);
            if(recordSize==0)break;
            Check(recordSize>=45 && recordSize<=indexEnd-cursor && rows.Count<200000);
            var row=reader.Read(cursor,(int)Math.Min(recordSize,4096)).AsSpan();
            uint offset=U32(row[4..]),length=U32(row[8..]),flags=U32(row[20..]);
            cursor+=recordSize;
            Check(offset>=cursor && offset<=reader.Length);
            if(rows.Count==0)indexEnd=offset;
            Check(offset>=indexEnd);
            rows.Add(new(ReadIdaName(row[44..]),offset,length,flags,(byte)U32(row[24..])));
            hasPacked|=(flags&0x14)!=0;
        }
        for(int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            long next=i+1<rows.Count?rows[i+1].Offset:reader.Length;
            long stored=hasPacked?next-row.Offset:row.Expanded;
            bool transformed=(row.Flags&0x1f)!=0;
            int expected=transformed && (row.Flags&0x10)!=0 && row.Expanded!=0?OutputLength(row.Expanded):0;
            reader.Add(row.Name,row.Offset,stored,transformed?Storage.IdaMember:Storage.Plain,
                expected,row.Key,bits:unchecked((int)row.Flags));
        }
    }

    private static string ReadIdaName(ReadOnlySpan<byte> data)
    {
        int at=0;
        int size=IdaNameLength(data,ref at);
        if(size!=-1)
        {
            Check(size>0 && size<=data.Length-at);
            return CString(data.Slice(at,size));
        }
        int chars=IdaNameLength(data,ref at);
        Check(chars>0 && chars<=(data.Length-at)/2);
        return Unicode.GetString(data.Slice(at,chars*2));
    }

    private static int IdaNameLength(ReadOnlySpan<byte> bytes,ref int at)
    {
        Check(at<bytes.Length);
        int size=bytes[at++];
        if(size<255)return size;
        Check(at<=bytes.Length-2);
        size=U16(bytes[at..]);
        at+=2;
        if(size==0xfffe)return -1;
        if(size<0xffff)return size;
        Check(at<=bytes.Length-4);
        uint extended=U32(bytes[at..]);
        at+=4;
        return checked((int)extended);
    }

    private static byte[] RestoreIdaMember(byte[] data,Entry item,CancellationToken token)
    {
        uint flags=unchecked((uint)item.Bits);
        if((flags&11)!=0)
        {
            byte key=item.Key;
            for(int i=0;i<data.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                byte value=data[i];
                if((flags&8)!=0)value=unchecked((byte)(value+key));
                if((flags&2)!=0)value^=key;
                if((flags&1)!=0)value^=255;
                data[i]=key=value;
            }
        }
        if((flags&4)!=0)data=ExpandIdaRuns(data,token);
        if((flags&16)!=0)data=LegacyCompression.Inflate(data,token,item.Expanded==0?null:item.Expanded);
        return data;
    }

    private static byte[] ExpandIdaRuns(ReadOnlySpan<byte> data,CancellationToken token)
    {
        Check(data.Length>=4);
        int expected=OutputLength(U32(data));
        byte[] output=new byte[expected];
        int at=4,write=0;
        while(write<expected)
        {
            if((write&0xffff)==0)token.ThrowIfCancellationRequested();
            Check(at<data.Length);
            int command=data[at++],count=command&63;
            if((command&128)!=0)
            {
                int width=(command&3) switch {0=>1,1=>2,3=>4,_=>0};
                Check(width<=data.Length-at);
                count=width switch {1=>data[at],2=>U16(data[at..]),4=>checked((int)U32(data[at..])),_=>0};
                at+=width;
            }
            Check(count<=expected-write);
            if((command&64)!=0)
            {
                Check(at<data.Length);
                output.AsSpan(write,count).Fill(data[at++]);
            }
            else
            {
                Check(count<=data.Length-at);
                data.Slice(at,count).CopyTo(output.AsSpan(write));
                at+=count;
            }
            write+=count;
        }
        return output;
    }

    private static void ReadHypack(DirectoryReader reader)
    {
        var h=reader.Read(0,16).AsSpan();
        Check(At(h,"HyPack"u8));
        int version=U16(h[6..]);
        int rowSize=version switch {0x100=>32,0x200=>40,0x300 or 0x301=>48,_=>0};
        Check(rowSize>0);
        long indexAt=16L+U32(h[8..]);
        int count=Count(U32(h[12..]));
        var table=reader.Read(indexAt,count*rowSize).AsSpan();
        for(int i=0;i<count;i++)
        {
            var row=table.Slice(i*rowSize,rowSize);
            string name=row[0]==0?i.ToString("D5",CultureInfo.InvariantCulture):CString(row[..21]);
            if(row[21]!=0)name+="."+CString(row.Slice(21,3));
            long offset=16L+U32(row[24..]);
            uint size=U32(row[(version>=0x200?32:28)..]);
            Check(offset<=indexAt && size<=indexAt-offset);
            var mode=version>=0x200?row[36]:0;
            var codec=mode switch {
                1=>Storage.HypackMariel,2=>Storage.HypackCocotte,3=>Storage.Xor,_=>Storage.Plain
            };
            int expanded=mode is 1 or 2?OutputLength(U32(row[28..])):0;
            reader.Add(name,offset,size,codec,expanded,key:mode==3?byte.MaxValue:(byte)0);
        }
    }

    private static byte[] RestoreHypack(byte[] data,Entry entry,CancellationToken token)=>entry.Method==Storage.HypackMariel
        ? ExpandMariel(data,entry.Expanded,token) : ExpandStoredCocotte(data,entry.Expanded,token);

    private static byte[] ExpandMariel(ReadOnlySpan<byte> data,int size,CancellationToken token)
    {
        var output=new byte[size];
        uint flags=0;
        int remaining=0,source=0,write=0;
        while(write<size)
        {
            if(remaining==0)
            {
                token.ThrowIfCancellationRequested();
                Check(source<=data.Length-4);
                flags=U32(data[source..]);
                source+=4;
                remaining=32;
            }
            bool match=(flags&0x80000000u)!=0;
            flags<<=1;
            remaining--;
            Check(source<data.Length);
            int code=data[source++];
            if(!match)
            {
                output[write++]=(byte)code;
                continue;
            }
            int count=(code>>4)+1,offset=(code&15)+1;
            if(count>=15)
            {
                int width=count==15?1:2;
                Check(source<=data.Length-width);
                count=width==1?data[source]:U16(data[source..]);
                source+=width;
            }
            if(offset>=11)
            {
                Check(source<data.Length);
                offset=((offset-11)<<8)|data[source++];
            }
            Check(offset>0 && offset<=write && count>0);
            count=Math.Min(count,size-write);
            for(int i=0;i<count;i++,write++)output[write]=output[write-offset];
        }
        return output;
    }

    private static byte[] ExpandStoredCocotte(ReadOnlySpan<byte> source,int size,CancellationToken token)
    {
        Span<byte> alphabet=stackalloc byte[256];
        Span<int> frequencies=stackalloc int[256];
        for(int i=0;i<alphabet.Length;i++)alphabet[i]=(byte)i;
        var output=new byte[size];
        int read=0,at=0;
        while(read<source.Length)
        {
            token.ThrowIfCancellationRequested();
            Check(read<=source.Length-4);
            int stored=U16(source[read..]),expanded=U16(source[(read+2)..]);
            Check(expanded>0 && stored==expanded+6 && stored<=source.Length-read && expanded<=size-at);
            byte[] symbols=source.Slice(read+4,expanded+2).ToArray();
            for(int i=0;i<symbols.Length;i++)
            {
                int rank=symbols[i];
                byte value=alphabet[rank];
                alphabet[..rank].CopyTo(alphabet[1..]);
                alphabet[0]=symbols[i]=value;
            }
            var column=symbols.AsSpan(2);
            frequencies.Clear();
            foreach(byte symbol in column)frequencies[symbol]++;
            for(int i=1;i<256;i++)frequencies[i]+=frequencies[i-1];
            var positions=new int[expanded];
            for(int i=expanded-1;i>=0;i--)positions[--frequencies[column[i]]]=i;
            int origin=U16(symbols);
            Check(origin<expanded);
            for(int i=0;i<expanded;i++)
            {
                origin=positions[origin];
                output[at++]=column[origin];
            }
            read+=stored;
        }
        Check(at==size);
        return output;
    }
}
