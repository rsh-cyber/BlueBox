using System.Buffers.Binary;

namespace BlueBox.Core;

// Mapped XP3 TLG5 variant with two constant-XOR regions. The Adler checksum and
// the image's independent channel/block constraints must agree before publication.
internal static class MappedRasterPayload
{
    private const int Prime=65521;
    private static ReadOnlySpan<byte> Magic=>"TLG5.0\0raw\x1a"u8;

    internal static bool TryDecode(string name,uint hash,byte[] bytes,CancellationToken token)
    {
        if(!name.EndsWith(".tlg",StringComparison.OrdinalIgnoreCase) || bytes.Length<32 || bytes.Length>64*1024*1024)
            return false;
        Span<int> votes=stackalloc int[256];
        for(int i=0;i<Magic.Length;i++)votes[bytes[i]^Magic[i]]++;
        int key=0;
        for(int i=1;i<votes.Length;i++)if(votes[i]>votes[key])key=i;
        if(votes[key]<Magic.Length-2)return false;
        int n=bytes.Length,split=Math.Min(n,MappedPayload.Boundary(hash));
        byte[] result=(byte[])bytes.Clone();
        for(int i=0;i<split;i++) result[i]=i<Magic.Length?Magic[i]:(byte)(bytes[i]^key);
        long prefixA=1,prefixB=n;
        for(int i=0;i<split;i++){prefixA+=result[i];prefixB+=(long)(n-i)*result[i];}
        long[] freq=new long[256],weight=new long[256];
        for(int i=split;i<n;i++){
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            freq[bytes[i]]++;weight[bytes[i]]+=n-i;
        }
        var sparse=new List<(int Mask,int Delta,int First)>();
        int masks=split==n?1:256;
        for(int mask=0;mask<masks;mask++){
            long a=prefixA,b=prefixB;
            for(int v=0;v<256;v++){int value=v^mask;a+=freq[v]*value;b+=weight[v]*value;}
            int delta=Mod((hash&0xffff)-a);
            if(delta>Prime/2)delta-=Prime;
            int weighted=Mod((hash>>16)-b);
            if(delta==0){
                if(weighted!=0)continue;
                FillSuffix(bytes,result,split,mask);
                if(Valid(result,token) && MappedPayload.Adler(result)==hash){result.CopyTo(bytes,0);return true;}
            }else if(Math.Abs(delta)<=255){
                // One changed byte i contributes delta and (n-i)*delta to the two Adler sums.
                int first=Mod(n-(long)weighted*Inverse(Mod(delta)));
                if(first<n && (n-1-first)/Prime<64)sparse.Add((mask,delta,first));
            }
        }
        int acceptedMask=-1,acceptedAt=-1,acceptedValue=0;
        long work=0;
        foreach(var (mask,delta,first) in sparse){
            token.ThrowIfCancellationRequested();
            FillSuffix(bytes,result,split,mask);
            // Do not "repair" unconstrained pixels just to satisfy the checksum.
            if(Valid(result,token))continue;
            for(int i=first;i<n;i+=Prime){
                if(i<Magic.Length)continue;
                byte old=result[i];int value=old+delta;
                if((uint)value>255)continue;
                if((work+=n)>96L*1024*1024)return false;
                result[i]=(byte)value;
                if(Valid(result,token)){
                    if(acceptedAt>=0)return false;
                    acceptedMask=mask;acceptedAt=i;acceptedValue=value;
                }
                result[i]=old;
            }
        }
        if(acceptedAt<0)return false;
        FillSuffix(bytes,result,split,acceptedMask);result[acceptedAt]=(byte)acceptedValue;
        if(MappedPayload.Adler(result)!=hash)return false;
        result.CopyTo(bytes,0);return true;
    }

    private static void FillSuffix(byte[] raw,byte[] decoded,int start,int mask){
        for(int i=start;i<raw.Length;i++)decoded[i]=(byte)(raw[i]^mask);
    }
    private static int Mod(long x){int r=(int)(x%Prime);return r<0?r+Prime:r;}
    private static int Inverse(int value){
        long power=value,result=1;
        for(int exp=Prime-2;exp>0;exp>>=1){if((exp&1)!=0)result=result*power%Prime;power=power*power%Prime;}
        return (int)result;
    }
    private static bool Valid(byte[] data,CancellationToken token){
        // Verify framing and exact plane expansion without allocating any pixel planes.
        if(data[11] is not (3 or 4))return false;
        int width=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)),height=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(16));
        int span=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(20));
        if(width is <1 or >32768 || height is <1 or >32768 || (long)width*height>PgdDecoder.MaxPixels || span<1)return false;
        int blocks=1+(height-1)/span,head=24+4*blocks;if(head>data.Length)return false;
        long end=head;
        for(int i=24;i<head;i+=4){
            int len=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i));
            if(len<5*data[11] || (end+=len)>data.Length)return false;
        }
        if(end!=data.Length)return false;
        int p=head,row=0;
        for(int block=0;block<blocks;block++){
            token.ThrowIfCancellationRequested();
            int rows=Math.Min(span,height-row),pixels=width*rows;
            int stop=p+BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(24+4*block));
            for(int channel=0;channel<data[11];channel++){
                if(stop-p<5)return false;
                byte mode=data[p++];int len=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p));p+=4;
                if(len<0 || len>stop-p)return false;
                if(mode==1){if(len!=pixels)return false;}
                else if(mode!=0 || !PlaneMatches(data.AsSpan(p,len),pixels,token))return false;
                p+=len;
            }
            if(p!=stop)return false;row+=rows;
        }
        return true;
    }
    private static bool PlaneMatches(ReadOnlySpan<byte> data,int pixels,CancellationToken token){
        int pos=0,done=0,groups=0;
        while(pos<data.Length && done<pixels){
            if((groups++&4095)==0)token.ThrowIfCancellationRequested();
            int flags=data[pos++];
            for(int bit=1;bit<256 && done<pixels;bit<<=1){
                if((flags&bit)==0){if(pos>=data.Length)return false;pos++;done++;continue;}
                if(data.Length-pos<2)return false;
                int n=3+(data[pos+1]>>4);pos+=2;
                if(n==18){if(pos>=data.Length)return false;n+=data[pos++];}
                if(n>pixels-done)return false;done+=n;
            }
        }
        return pos==data.Length && done==pixels;
    }
}
