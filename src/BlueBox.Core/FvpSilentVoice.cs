using NVorbis;

namespace BlueBox.Core;

internal static class FvpSilentVoice
{
    // Fast rejection on the first nonzero sample. Only a complete, single-stream
    // decode with the expected sample count and an Ogg end page can prove silence.
    internal static long? Samples(string root,AssetRecord asset,CancellationToken token){
        if(!asset.Name.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase) || asset.DecodedSize is <=0 or >1048576)return null;
        try{
            ProjectOrganizer.CheckPath(root,asset.RawPath);
            if(!SafeFiles.Within(asset.RawPath,root))return null;
            using var file=File.OpenRead(asset.RawPath);
            if(file.Length!=asset.DecodedSize)return null;
            byte[] bytes=new byte[(int)file.Length];file.ReadExactly(bytes);
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))!=asset.Sha256 ||
               !MappedOggRepair.Validate(bytes,token))return null;
            using var input=new MemoryStream(bytes,false);
            if(!CompleteStream(input))return null;input.Position=0;
            using var reader=new VorbisReader(input,false);
            if(reader.TotalSamples<=0 || reader.TotalSamples>30L*reader.SampleRate || reader.Channels is <1 or >8)return null;
            var buffer=new float[4096*reader.Channels];long total=0;int n;
            while((n=reader.ReadSamples(buffer,0,buffer.Length))>0){
                token.ThrowIfCancellationRequested();if(buffer.AsSpan(0,n).ContainsAnyExcept(0f))return null;
                total+=n;if(total>reader.TotalSamples*reader.Channels)return null;
            }
            return total>0 && total==reader.TotalSamples*reader.Channels?total:null;
        }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException){return null;}
    }
    private static bool CompleteStream(Stream f){
        Span<byte> head=stackalloc byte[27],laces=stackalloc byte[255];int? serial=null;uint page=0;
        while(f.Position<f.Length){
            f.ReadExactly(head);if(!head[..4].SequenceEqual("OggS"u8) || head[4]!=0 || BitConverter.ToUInt32(head[18..])!=page++)return false;
            int id=BitConverter.ToInt32(head[14..]);if(serial.HasValue && serial!=id || ((head[5]&2)!=0)!=(!serial.HasValue))return false;
            serial=id;var lengths=laces[..head[26]];f.ReadExactly(lengths);long end=f.Position;foreach(byte n in lengths)end+=n;
            if(end>f.Length)return false;f.Position=end;if((head[5]&4)!=0)return end==f.Length;
        }
        return false;
    }
}