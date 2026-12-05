using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static readonly Lazy<byte[]> FcdTables=new(()=>{
        using var file=typeof(LegacyAudio).Assembly.GetManifestResourceStream("BlueBox.FcdTables")
            ??throw new InvalidDataException("找不到 AGES Mk2 FCD 的格式参数");
        byte[] table=new byte[4168+16384];file.ReadExactly(table);
        return table;
    });

    private static Output AnchorAudio(byte[] data,CancellationToken token)
    {
        Require(B16(data,4)==2);
        int mode=B16(data,6),offset=B32(data,8);
        if(mode==0 && offset==12)return Ogg(data[offset..],token);
        Require(mode==1 && offset==28 && B32(data,12)==2 && data.Length>offset && (data.Length-offset)%8==0);
        var table=FcdTables.Value;
        uint[] state=new uint[286];
        for(int i=0;i<18;i++)state[i]=Word(table,i*4);
        for(int box=0;box<4;box++)
        for(int i=0;i<256;i++)
            state[18+box*4+i]=Word(table,4*(18+box*256+i));

        using var md5=IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(data.AsSpan(16,12));
        md5.AppendData(table.AsSpan(4168,16384));
        byte[] key=md5.GetHashAndReset();
        for(int i=0;i<18;i++)state[i]^=Word(key,(i%4)*4);
        uint l=0,r=0;
        for(int i=0;i<18;i+=2)
        {
            (l,r)=Encrypt(state,l,r);
            state[i]=l;state[i+1]=r;
        }
        for(int b=0;b<4;b++)
        for(int i=0;i<256;i+=2)
        {
            (l,r)=Encrypt(state,l,r);
            int at=18+4*b+i;
            state[at]=l;state[at+1]=r;
        }
        var body=data[offset..];
        for(int i=0;i<body.Length;i+=8)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            l=Word(body,i);r=Word(body,i+4);
            for(int j=17;j>=2;j--)
            {
                l^=state[j];
                (l,r)=(r^Mix(state,l),l);
            }
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(i),r^state[0]);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(i+4),l^state[1]);
        }

        if(BurikoArchive.VorbisPages(body,token))return new(body,".ogg");
        int end=body.Length;
        for(int trim=0;trim<7 && end>0 && body[end-1]==0;)
        {
            trim++;end--;
            if(BurikoArchive.VorbisPages(body.AsSpan(0,end),token))return new(body[..end],".ogg");
        }
        throw new InvalidDataException("FCD 展开后未通过 Ogg 页校验");

        static uint Word(ReadOnlySpan<byte> bytes,int at)=>BinaryPrimitives.ReadUInt32BigEndian(bytes[at..]);
        static uint Mix(uint[] t,uint v)=>unchecked((t[18+(v>>24)]+t[22+((v>>16)&255)])^t[26+((v>>8)&255)]^t[30+(v&255)]);
        static (uint,uint) Encrypt(uint[] t,uint a,uint b)
        {
            for(int j=0;j<16;j++)
            {
                a^=t[j];
                (a,b)=(b^Mix(t,a),a);
            }
            return (b^t[17],a^t[16]);
        }
    }
}
