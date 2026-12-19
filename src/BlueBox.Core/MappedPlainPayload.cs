using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static class MappedPlainPayload
{
    private const int Prime = MappedPayload.Prime;
    private static readonly byte[] LoopHeader = Encoding.UTF8.GetBytes(KirikiriSoundLoop.Header);

    // The Adler low half is a byte sum; its high half is a position-weighted byte sum.
    // Flipping a key bit contributes an independent signed delta to each sum.
    private sealed class Segment
    {
        internal readonly int[] A = new int[256], B = new int[256];
        internal Segment(byte[] bytes, int start, int end, CancellationToken token)
        {
            var count = new int[256];
            var weight = new long[256];
            for (int i=start; i<end; i++) {
                if ((i & 0xffff)==0) token.ThrowIfCancellationRequested();
                int x=bytes[i]; count[x]++; weight[x]+=bytes.Length-i;
            }
            long allWeight=0, sum=0, weightedSum=0;
            var bitCount=new long[8]; var bitWeight=new long[8];
            for (int x=0;x<256;x++) {
                sum+=(long)x*count[x]; weightedSum+=x*(weight[x]%Prime); allWeight+=weight[x];
                for(int bit=0;bit<8;bit++) if((x & (1<<bit))!=0){
                    bitCount[bit]+=count[x]; bitWeight[bit]+=weight[x];
                }
            }
            A[0]=Mod(sum); B[0]=Mod(weightedSum);
            for(int bit=0;bit<8;bit++){
                bitCount[bit]=Mod((end-start-2*bitCount[bit])*(1L<<bit));
                bitWeight[bit]=Mod(((allWeight-2*bitWeight[bit])%Prime)*(1L<<bit));
            }
            for(int k=1;k<256;k++) {
                int prev=k&(k-1),bit=BitOperations.TrailingZeroCount((uint)k);
                A[k]=Mod(A[prev]+bitCount[bit]); B[k]=Mod(B[prev]+bitWeight[bit]);
            }
        }
    }

    private static int Mod(long n) { int r=(int)(n%Prime); return r<0?r+Prime:r; }
    private static int Inverse(int n){
        int x=1,p=Prime-2;
        while(p>0){if((p&1)!=0)x=Mod((long)x*n); n=Mod((long)n*n); p>>=1;}
        return x;
    }

    internal static bool TryDecode(string name,uint hash,byte[] bytes,CancellationToken token)
    {
        string ext=Path.GetExtension(name).ToLowerInvariant();
        if(bytes.Length==0 || ext is not (".sli" or ".scn" or ".pimg" or ".pbd" or ".tjs" or ".ks" or ".asd"
            or ".txt" or ".ini" or ".func" or ".csv" or ".ttf" or ".otf" or ".amv" or ".mpg" or ".mpeg"))return false;
        int split=Math.Min(bytes.Length,MappedPayload.Boundary(hash));
        if(ext==".sli" && TryLoop(bytes,hash,split,token))return true;
        var first=new Segment(bytes,0,split,token);
        var second=new Segment(bytes,split,bytes.Length,token);
        int a=Mod((hash&65535)-1L), b=Mod((hash>>16)-(long)bytes.Length);
        int keys=split==bytes.Length?1:256;
        byte[]? result=null;
        for(int k0=0;k0<256;k0++){
            token.ThrowIfCancellationRequested();
            for(int k1=0;k1<keys;k1++){
                if((first.A[k0]+second.A[k1])%Prime!=a || (first.B[k0]+second.B[k1])%Prime!=b)continue;
                byte[] candidate=Transform(bytes,split,k0,k1,token);
                if(!Valid(ext,candidate)||MappedPayload.Adler(candidate)!=hash)continue;
                if(result!=null)return false;
                result=candidate;
            }
        }
        if(result==null)return false;
        result.CopyTo(bytes,0);
        return true;
    }

    private static byte[] Transform(byte[] src,int split,int k0,int k1,CancellationToken token){
        var data=new byte[src.Length];
        for(int i=0;i<data.Length;i++){
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]=(byte)(src[i]^(i<split?k0:k1));
        }
        return data;
    }

    private static bool TryLoop(byte[] bytes,uint hash,int split,CancellationToken token){
        if(bytes.Length<LoopHeader.Length || bytes.Length>8192)return false;
        // Generated loop records share this literal header. Accept other SLI writers in the exact path.
        Span<int> votes=stackalloc int[256]; votes.Clear();
        int k0=0;
        for(int i=0;i<LoopHeader.Length;i++){int k=bytes[i]^LoopHeader[i];votes[k]++;if(votes[k]>votes[k0])k0=k;}
        if(votes[k0]<LoopHeader.Length-3)return false;
        byte[]? result=null;
        int keys=split==bytes.Length?1:256;
        for(int k1=0;k1<keys;k1++){
            var candidate=Transform(bytes,split,k0,k1,token);
            LoopHeader.CopyTo(candidate,0);
            var actual=MappedPayload.Adler(candidate);
            if(actual!=hash && !RepairSingle(candidate,hash,actual,LoopHeader.Length))continue;
            if(!Valid(".sli",candidate)||MappedPayload.Adler(candidate)!=hash)continue;
            if(result!=null)return false;
            result=candidate;
        }
        if(result==null)return false;
        result.CopyTo(bytes,0);return true;
    }
    private static bool RepairSingle(byte[] candidate,uint expected,uint actual,int minimumPosition){
        int delta=Mod((expected&65535)-(long)(actual&65535));
        if(delta>Prime/2)delta-=Prime;
        if(delta is 0 or < -255 or >255 || candidate.Length>=Prime)return false;
        int weighted=Mod((expected>>16)-(long)(actual>>16));
        int pos=candidate.Length-Mod((long)weighted*Inverse(Mod(delta)));
        if(pos<minimumPosition || pos>=candidate.Length || candidate[pos]+delta is <0 or >255)return false;
        candidate[pos]=(byte)(candidate[pos]+delta);return true;
    }

    internal static bool HasExplicitHeader(string extension,byte[] bytes)
    {
        var data=bytes.AsSpan();
        return extension switch {
            ".scn" or ".pimg" or ".pbd" or ".sli" or ".otf" or ".ttf" or ".amv" or ".mpg" or ".mpeg" =>
                Valid(extension,bytes),
            ".tjs" when data.StartsWith("TJS2"u8) => data.Length>=24 && Valid(extension,bytes),
            ".tjs" or ".ks" or ".asd" or ".txt" or ".ini" or ".func" or ".csv" =>
                (data.StartsWith("\uFEFF"u8) || data.StartsWith(new byte[]{255,254}) ||
                    data.StartsWith(new byte[]{254,255}) || data.StartsWith(new byte[]{254,254})) && Valid(extension,bytes),
            _=>false
        };
    }

    private static bool Valid(string ext,byte[] data){
        var bytes=data.AsSpan();
        if(ext is ".scn" or ".pimg" or ".pbd"){
            if(bytes.Length<40||!bytes.StartsWith("PSB\0"u8)||bytes[4] is not (2 or 3)||bytes[5]!=0||U16(bytes[6..])!=0)return false;
            int header=bytes[4]==3?44:40;
            if(bytes.Length<=header||U32(bytes[8..])!=header||U32(bytes[12..])!=header)return false;
            for(int offset=12;offset<=36;offset+=4){uint position=U32(bytes[offset..]);if(position<header||position>data.Length)return false;}
            return header==40 || U32(bytes[40..])==MappedPayload.Adler(bytes.Slice(8,32));
        }
        if(ext is ".otf" or ".ttf"){
            if(bytes.Length<28||(!bytes.StartsWith("OTTO"u8)&&!bytes.StartsWith(new byte[]{0,1,0,0})))return false;
            int count=BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
            if(count is <1 or >4096 || 12+16*count>bytes.Length)return false;
            uint prev=0;
            for(int i=0;i<count;i++){
                var row=bytes[(12+i*16)..]; uint tag=BinaryPrimitives.ReadUInt32BigEndian(row);
                uint start=BinaryPrimitives.ReadUInt32BigEndian(row[8..]),n=BinaryPrimitives.ReadUInt32BigEndian(row[12..]);
                if(tag<=prev || (ulong)start+n>(ulong)data.Length)return false;prev=tag;
            }
            return true;
        }
        if(ext==".amv")return bytes.Length>=40&&bytes.StartsWith("AJPM"u8)&&U32(bytes[4..])==bytes.Length
            &&U32(bytes[12..])>=40&&U32(bytes[12..])<bytes.Length&&U16(bytes[32..])>0&&U16(bytes[34..])>0;
        if(ext is ".mpg" or ".mpeg")return bytes.Length>=20&&bytes.StartsWith(new byte[]{0,0,1,0xba}) &&
            (bytes[4]&0xf1)==0x21 && bytes.Slice(12,4).SequenceEqual(new byte[]{0,0,1,0xbb});
        if(ext==".tjs"&&bytes.Length>=24&&bytes.StartsWith("TJS2"u8))return bytes.StartsWith("TJS2100\0"u8)
            &&U32(bytes[8..])==bytes.Length&&bytes.Slice(12,4).SequenceEqual("DATA"u8)&&U32(bytes[16..])<=bytes.Length-12;
        try {
            if(ext==".sli")return KirikiriSoundLoop.Matches(bytes);
            string body=KagScript.Decode(data,out _);
            if(body.Length==0 || body.Contains('\ufffd'))return false;
            return ext switch{
                ".txt"=>body.Length>=4 && (body.Contains('\n')||data.AsSpan().StartsWith(new byte[]{255,254})||
                    data.AsSpan().StartsWith(new byte[]{254,255})), ".csv"=>body.Contains(','), ".ini"=>body.Contains('=')||body.Contains('['),
                ".ks"=>body.IndexOfAny(['[','@','*',';'])>=0, ".tjs"=>body.IndexOfAny([';','{','/','='])>=0,
                ".asd"=>body.IndexOfAny(['@',';', '=','['])>=0, ".func"=>body.Contains(','), _=>false
            };
        } catch(Exception e) when(e is InvalidDataException or DecoderFallbackException or EndOfStreamException){return false;}
    }
    private static uint U32(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadUInt32LittleEndian(b);
    private static int U16(ReadOnlySpan<byte> b)=>BinaryPrimitives.ReadUInt16LittleEndian(b);
}
