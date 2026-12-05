using System.Buffers.Binary;
using System.IO.Compression;
namespace BlueBox.Core;

internal static class TrialExtractor
{
    // Conservative signature carving: require the complete object inside the read window.
    public static IEnumerable<ResourceSlice> Read(GameCandidate game,List<string> notes,CancellationToken token)
    {
        long budget=256L*1024*1024;
        int checkedFiles=0,found=0;
        long inflateBudget=128L*1024*1024;
        foreach(var path in SafeFiles.EnumerateFiles(game.Root)){
            token.ThrowIfCancellationRequested();
            if(game.IndependentSources.ContainsKey(path) || ScanInventory.IsBackupDistribution(game.Root,path))continue;
            if(budget<=0 || checkedFiles>=4096 || found>=2048)break;
            var ext=Path.GetExtension(path).ToLowerInvariant();
            if(ext is ".dll" or ".cab" or ".txt" or ".md")continue;
            using var input=File.OpenRead(path);
            int length=(int)Math.Min(Math.Min(input.Length,8*1024*1024),budget);
            if(length<12)continue;
            byte[] bytes=new byte[length];input.ReadExactly(bytes);budget-=length;checkedFiles++;
            if(bytes.AsSpan().StartsWith("PK\x03\x04"u8) && length==input.Length){
                using var memory=new MemoryStream(bytes,false);
                ZipArchive? archive=null;
                try {archive=new ZipArchive(memory,ZipArchiveMode.Read);_ = archive.Entries.Count;}
                catch(InvalidDataException){
                    archive?.Dispose();archive=null;
                    notes.Add("ZIP 目录未通过校验："+Path.GetFileName(path));
                }
                using(archive){
                    if(archive!=null){
                        foreach(var entry in archive.Entries.Take(4096)){
                            token.ThrowIfCancellationRequested();
                            if(entry.Length<12||entry.Length>8*1024*1024||entry.Length>inflateBudget||found>=2048)continue;
                            inflateBudget-=entry.Length;
                            byte[] plain=new byte[(int)entry.Length];
                            try{
                                using var decoded=entry.Open();decoded.ReadExactly(plain);
                                if(decoded.ReadByte()!=-1||Crc(plain)!=entry.Crc32)continue;
                            }catch(Exception ex) when(ex is IOException or InvalidDataException){continue;}
                            string extOut=WholeMedia(plain,token,allowAlignedZeroPadding:true);
                            if(extOut=="")continue;
                            found++;
                            yield return new(path,$"zip_{found:D4}_"+SafeFiles.Slug(Path.GetFileNameWithoutExtension(entry.Name))+extOut,-1,entry.CompressedLength,plain);
                        }
                        continue;
                    }
                }
            }
            if(HasZlibHeader(bytes) && length==input.Length && inflateBudget>0){
                int allowance=(int)Math.Min(8*1024*1024,inflateBudget);
                byte[]? plain=null;
                using var expanded=new MemoryStream();
                try{
                    using var source=new ZlibEnvelope(bytes);
                    using var zip=new ZLibStream(source,CompressionMode.Decompress);
                    byte[] buffer=new byte[32768];
                    while(expanded.Length<=allowance){
                        token.ThrowIfCancellationRequested();
                        int n=zip.Read(buffer,0,Math.Min(buffer.Length,allowance+1-(int)expanded.Length));
                        if(n==0)break;expanded.Write(buffer,0,n);
                    }
                    if(expanded.Length<=allowance && source.Position==source.Length)plain=expanded.ToArray();
                }catch(InvalidDataException){}
                inflateBudget-=expanded.Length;
                if(plain!=null && MappedPayload.Adler(plain)==BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(length-4)) &&
                    WholeMedia(plain,token,allowAlignedZeroPadding:true) is { Length:>0 } media){
                    found++;yield return new(path,"zlib_payload"+media,0,length,plain);continue;
                }
            }
            for(int at=0;at<=length-12 && found<2048;at++){
                if((at&65535)==0)token.ThrowIfCancellationRequested();
                int size=0;string suffix=""; 
                if(bytes[at]==137){size=MappedPngRepair.ValidatedLength(bytes.AsSpan(at),token,carve:true);suffix=".png";}
                else if(bytes[at]==82){size=WaveSize(bytes,at,token);suffix=".wav";}
                if(size==0)continue;
                found++;
                yield return new(path,$"offset_{at:X8}"+suffix,at,size);
                at+=size-1;
            }
        }
        notes.Add($"试提取检查 {checkedFiles} 个文件，找到 {found} 个结构通过校验的 PNG/WAV。每文件前 8 MiB，总计最多 256 MiB、4096 个文件、2048 项。");
    }
    internal static string WholeMedia(byte[] data,CancellationToken token=default,bool allowAlignedZeroPadding=false)
    {
        if(MappedPngRepair.ValidatedLength(data,token,allowArchivePadding:allowAlignedZeroPadding)>0)return ".png";
        return data.Length>=44 && WaveSize(data,0,token)==data.Length?".wav":"";
    }

    private static bool HasZlibHeader(ReadOnlySpan<byte> bytes) =>
        (bytes[0] & 15) == 8 && bytes[0] >> 4 <= 7 && (bytes[1] & 32) == 0 &&
        BinaryPrimitives.ReadUInt16BigEndian(bytes) % 31 == 0;

    // ZLibStream can read ahead. Feed only one byte at a time over the final
    // checksum-sized range so trailing bytes cannot count as consumed input.
    private sealed class ZlibEnvelope(byte[] bytes) : MemoryStream(bytes,writable:false)
    {
        private int Bound(int count) => (int)Math.Min(count, Math.Max(1, Length - 4 - Position));

        public override int Read(byte[] buffer,int offset,int count) => base.Read(buffer,offset,Bound(count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Bound(buffer.Length)]);
    }

    private static uint Crc(ReadOnlySpan<byte> data){
        uint crc=uint.MaxValue;foreach(byte b in data){crc^=b;for(int k=0;k<8;k++)crc=(crc>>1)^((crc&1)!=0?0xEDB88320u:0);}
        return ~crc;
    }
    private static int WaveSize(byte[] bytes,int start,CancellationToken token)
    {
        var wave=bytes.AsSpan(start);
        if(wave.Length<44 || !wave.StartsWith("RIFF"u8) || !wave[8..].StartsWith("WAVE"u8))return 0;
        long end=8L+BinaryPrimitives.ReadUInt32LittleEndian(wave[4..]);
        if(end<44 || end>wave.Length)return 0;
        long position=12;
        int format=0;
        bool data=false;
        while(position+8<=end){
            token.ThrowIfCancellationRequested();
            var chunk=wave[(int)position..];
            long size=BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if(size+(size&1)>end-position-8)return 0;
            if(chunk.StartsWith("fmt "u8)){
                if(format!=0 || size<16)return 0;
                format=BinaryPrimitives.ReadUInt16LittleEndian(chunk[8..]);
                if(format==0 || BinaryPrimitives.ReadUInt16LittleEndian(chunk[10..])==0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk[12..])==0)return 0;
            }else if(chunk.StartsWith("data"u8)){
                if(format==0 || size==0)return 0;
                data=true;
            }
            position+=8+size+(size&1);
        }
        if(position!=end || !data)return 0;
        if(format is 1 or 3){
            using var pcm=new MemoryStream(bytes,start,(int)end,writable:false);
            if(!AudioProof.CompletePcm(pcm,token))return 0;
        }
        return (int)end;
    }
}
