using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class MappedPayload
{
    internal const int Prime=65521;
    internal static int Boundary(uint hash)=>(int)(761+(hash&0x204));
    internal static uint Adler(ReadOnlySpan<byte> data){
        uint a=1,b=0;
        while(!data.IsEmpty){
            int n=Math.Min(5552,data.Length);
            foreach(byte x in data[..n]){a+=x;b+=a;}
            a%=Prime;b%=Prime;data=data[n..];
        }
        return (b<<16)|a;
    }

    internal static bool ValidateMedia(string name,byte[] bytes,CancellationToken token,bool allowArchivePadding=false) =>
        Path.GetExtension(name).ToLowerInvariant() switch {
            ".png" => MappedPngRepair.Validate(bytes,token,allowArchivePadding),
            ".ogg" => MappedOggRepair.Validate(bytes,token),
            _ => true
        };

    internal static bool TryDecode(string name,uint hash,byte[] buffer,CancellationToken token,MappedOggRepair.References? references=null,MappedPngRepair.References? pngReferences=null)
    {
        token.ThrowIfCancellationRequested();
        string ext=Path.GetExtension(name).ToLowerInvariant();
        if(ext==".tlg")return MappedRasterPayload.TryDecode(name,hash,buffer,token);
        int split=Math.Min(buffer.Length,Boundary(hash));
        bool png=ext==".png",ogg=ext==".ogg";
        if(!png&&!ogg)return MappedPlainPayload.TryDecode(name,hash,buffer,token);
        if(buffer.Length<(png?45:58))return false;
        byte k0,k1;
        if(png){
            k0=Vote(buffer, [137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82],12);
            k1=split==buffer.Length?k0:Vote(buffer.AsSpan(buffer.Length-12), [0,0,0,0,73,69,78,68,174,66,96,130],8);
        }else{
            k0=Vote(buffer, [79,103,103,83,0,2,0,0,0,0,0,0,0,0],10);
            k1=k0;
            if(split<buffer.Length && !OggTailKey(buffer,split,out k1))return false;
        }
        var candidate=(byte[])buffer.Clone();
        for(int i=0;i<candidate.Length;i++){
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            candidate[i]^=i<split?k0:k1;
        }
        bool ok=png?MappedPngRepair.Recover(candidate,hash,token,pngReferences):MappedOggRepair.TryRepair(candidate,hash,token,references);
        if(!ok || Adler(candidate)!=hash || (ogg && !MappedOggRepair.Validate(candidate,token)))return false;
        candidate.CopyTo(buffer,0);return true;
    }

    private static byte Vote(ReadOnlySpan<byte> data,ReadOnlySpan<byte> known,int minimum){
        Span<int> counts=stackalloc int[256];counts.Clear();
        for(int i=0;i<known.Length;i++){int key=known[i]^data[i];if(++counts[key]>=minimum)return (byte)key;}
        return 0;
    }

    private static bool OggTailKey(byte[] b,int start,out byte key){
        Span<int> counts=stackalloc int[256];counts.Clear();int best=0;key=0;
        for(int i=start;i<=b.Length-27;i++){
            byte k=(byte)(b[i]^79);
            if((b[i+1]^k)!=103||(b[i+2]^k)!=103||(b[i+3]^k)!=83||b[i+4]!=k||(b[i+5]^k)>7)continue;
            int count=++counts[k];
            if(count>best){best=count;key=k;}
            if(best>=4)break;
        }
        return best>0;
    }
}
