using System.Buffers.Binary;

namespace BlueBox.Core;

// Numerical profile for the mapped XP3 variant of Manakashi no Yuri wa Akaku Somaru (DL).
// The embedded 4096-byte control table is format data. See docs/Cx格式参数来源.txt.
internal static class CxMappedProfile
{
    private static readonly Lazy<CxExpression> Expression=new(Load);

    private static CxExpression Load()
    {
        using var data=typeof(CxMappedProfile).Assembly.GetManifestResourceStream("BlueBox.Cx204-2F9")
            ?? throw new InvalidDataException("缺少 Cx 格式控制表。");
        var bytes=new byte[4096];data.ReadExactly(bytes);
        if(data.ReadByte()!=-1)throw new InvalidDataException("Cx 格式控制表长度异常。");
        var words=new uint[1024];
        for(int i=0;i<words.Length;i++)words[i]=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i*4));
        return new(words,[1,2,0],[3,0,1,4,5,2],[4,7,1,0,3,5,6,2]);
    }

    internal static bool TryDecode(string name,uint hash,byte[] bytes,CancellationToken token)
    {
        if(bytes.Length==0)return false;
        int split=Math.Min(bytes.Length,MappedPayload.Boundary(hash));
        var first=Expression.Value.Evaluate(hash);
        var last=Expression.Value.Evaluate(hash^(hash>>16));
        Transform(bytes,0,split,first,token);
        Transform(bytes,split,bytes.Length,last,token);
        if(MappedPayload.Adler(bytes)==hash && MappedPayload.ValidateMedia(name,bytes,token,allowArchivePadding:true))return true;
        // Probing other variants must see the original archive bytes.
        Transform(bytes,0,split,first,token);
        Transform(bytes,split,bytes.Length,last,token);
        return false;
    }

    internal static void Transform(byte[] bytes,int start,int end,(uint Value,uint Positions) filter,CancellationToken token)
    {
        if(start==end)return;
        int high=(int)(filter.Positions>>16),low=(int)(filter.Positions&65535);
        if(high==low)low++;
        byte mask=(byte)filter.Value;
        if(mask==0)mask=1;
        if(high>=start && high<end)bytes[high]^=(byte)(filter.Value>>8);
        if(low>=start && low<end)bytes[low]^=(byte)(filter.Value>>16);
        for(int at=start;at<end;){
            token.ThrowIfCancellationRequested();
            int stop=at+Math.Min(64*1024,end-at);
            for(;at<stop;at++)bytes[at]^=mask;
        }
    }
}
