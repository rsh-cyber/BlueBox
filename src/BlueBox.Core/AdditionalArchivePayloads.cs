using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] AdditionalArchivePayload(byte[] input,Entry row,CancellationToken token)
    {
        switch(row.Method)
        {
            case Storage.NegateBytes:
            case Storage.SwapNibbles:
                bool negate=row.Method==Storage.NegateBytes;
                for(int i=0;i<input.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    byte value=input[i];
                    input[i]=negate?unchecked((byte)-value):(byte)((value>>4)|(value<<4));
                }
                return input;
            case Storage.DetReferences:return DetPayload(input,row.Expanded,token);
            case Storage.WarWave:return WarRiff(input);
            case Storage.PrefixRiff:return WvbRiff(input);
            case Storage.SeraphScript:case Storage.ArchangelScript:
                return SeraphPayload(input,row.Method==Storage.SeraphScript,token);
            case Storage.MinkScript:return MinkScript(input,token);
            case Storage.PolarisRuns:return PolarisRuns(input,token);
            case Storage.CsWareWords:return CsWareWords(input,row.Buffer!,token);
            case Storage.RawDeflate:return SmallDeflate(input,LegacyCompression.MaxOutput,token);
            default:throw new InvalidDataException("封包条目缺少载荷读取方式");
        }
    }

    private static byte[] DetPayload(byte[] input,int expected,CancellationToken token)
    {
        using var output=new MemoryStream(expected>0?expected:Math.Min(65536,input.Length));
        byte[] history=new byte[256];
        int write=0;
        for(int i=0;i<input.Length;i++)
        {
            if((i&0xfff)==0)token.ThrowIfCancellationRequested();
            int code=input[i];
            if(code!=255)
            {
                Write((byte)code);continue;
            }
            Check(++i<input.Length);
            code=input[i];
            if(code==255)Write(255);
            else
            {
                int read=write-1-(code>>2),count=3+(code&3);
                for(int n=0;n<count;n++)Write(history[read++&255]);
            }
        }
        Check(expected==0 || expected==write);
        return output.ToArray();

        void Write(byte value)
        {
            Check(write<(expected>0?expected:LegacyCompression.MaxOutput));
            history[write++&255]=value;output.WriteByte(value);
        }
    }

    private static byte[] WarRiff(byte[] input)
    {
        Check(input.Length>=24);
        int format=checked((int)U32(input));
        long bytes=U32(input.AsSpan(4));
        Check(format>=16 && format<=65536 && 8L+format+bytes<=input.Length);
        byte[] output=new byte[checked(input.Length+20)];
        "RIFF"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4),(uint)(20+format+bytes));
        "WAVEfmt "u8.CopyTo(output.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16),format);
        input.AsSpan(8,format).CopyTo(output.AsSpan(20));
        "data"u8.CopyTo(output.AsSpan(20+format));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24+format),(uint)bytes);
        input.AsSpan(8+format).CopyTo(output.AsSpan(28+format));
        return output;
    }

    private static byte[] WvbRiff(byte[] input)
    {
        Check(input.Length>=28);
        byte[] output=new byte[checked(input.Length+16)];
        "RIFF"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4),input.Length+8);
        "WAVEfmt "u8.CopyTo(output.AsSpan(8));
        input.CopyTo(output,16);
        return output;
    }

    private static byte[] SeraphPayload(byte[] input,bool newer,CancellationToken token)
    {
        if(input.Length<4)return input;
        uint size=U32(input);
        if(newer && size==1 && input.Length>4 && input[4]==0x78)return LegacyCompression.Inflate(input.AsSpan(4),token);
        byte[] data=input;
        if(size<4 || size>0x00ffffff)
        {
            if(!newer || input[0]!=0x78)return input;
            data=LegacyCompression.Inflate(input,token);
        }

        try
        {
            Check(data.Length>=4);
            int n=(int)U32(data);
            Check(n>=4 && n<=LegacyCompression.MaxOutput);
            byte[] output=new byte[n];
            int pos=4,dest=0;
            while(dest<n)
            {
                if((pos&0xfff)==0)token.ThrowIfCancellationRequested();
                Check(pos<data.Length);
                int control=data[pos++];
                if(control<128)
                {
                    int copy=control+1;
                    Check(copy<=n-dest && copy<=data.Length-pos);
                    data.AsSpan(pos,copy).CopyTo(output.AsSpan(dest));pos+=copy;dest+=copy;
                }
                else
                {
                    Check(pos<data.Length);
                    int low=data[pos++],distance=1+(((control<<3)|(low>>5))&1023),copy=1+(low&31);
                    Check(distance<=dest && copy<=n-dest);
                    for(int i=0;i<copy;i++){output[dest]=output[dest-distance];dest++;}
                }
            }
            return output;
        }
        catch(InvalidDataException)
        {
            return input;
        }
    }

    private static byte[] MinkScript(byte[] input,CancellationToken token)
    {
        int key=U16(input.AsSpan(8)) switch
        {
            0x7e83=>0x66,0x9383=>0x77,0x4e83=>0x88,0xbe82=>0x99,
            0xa282=>0xaa,0xce82=>0xbb,0xad82=>0xcc,0xcd82=>0xdd,0xc282=>0xee,_=>0
        };
        for(int i=32;i<input.Length && key!=0;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            input[i]^=(byte)key;
        }
        return input;
    }

    private static byte[] PolarisRuns(byte[] input,CancellationToken token)
    {
        using var output=new MemoryStream();
        int position=4;
        Span<byte> run=stackalloc byte[127];
        while(position<input.Length)
        {
            token.ThrowIfCancellationRequested();
            int command=unchecked((sbyte)input[position++]);
            int count=Math.Abs(command);
            Check(output.Length+count<=LegacyCompression.MaxOutput);
            if(command<0)
            {
                Check(count<=input.Length-position);
                output.Write(input.AsSpan(position,count));position+=count;
            }
            else
            {
                Check(position<input.Length);
                Span<byte> part=run[..count];
                part.Fill(input[position++]);output.Write(part);
            }
        }
        return output.ToArray();
    }

    private static byte[] CsWareWords(byte[] input,byte[] key,CancellationToken token)
    {
        uint previous=U32(key),current=U32(key.AsSpan(4));
        Span<byte> tail=stackalloc byte[4];
        for(int i=0;i<input.Length;i+=4)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            uint mask=unchecked(previous+current);
            previous=current;current=mask;
            int take=Math.Min(4,input.Length-i);
            var chunk=input.AsSpan(i,take);
            tail.Clear();chunk.CopyTo(tail);
            BinaryPrimitives.WriteUInt32LittleEndian(tail,unchecked(U32(tail)-mask));
            tail[..take].CopyTo(chunk);
        }
        return input;
    }
}
