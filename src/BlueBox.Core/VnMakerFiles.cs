namespace BlueBox.Core;

internal static class VnMakerFiles
{
    internal const string ZipTag="ZIP/VnMaker Encrypted ZIP Archive";
    internal const string PngTag="PNG/VnMaker Encrypted PNG Image";
    internal const string Mp3Tag="MP3/VnMaker Encrypted MP3 Audio";
    internal const string OggTag="OGG/VnMaker Encrypted OGG Audio";
    private static ReadOnlySpan<byte> Mask=>[0x0a,0x2b,0x36,0x6f,0x0b];

    internal static bool Matches(ReadOnlySpan<byte> source,ReadOnlySpan<byte> plain)
    {
        if(source.Length<plain.Length)return false;
        for(int i=0;i<plain.Length;i++)
            if((source[i]^Mask[i%Mask.Length])!=plain[i])return false;
        return true;
    }

    internal static void Restore(Span<byte> bytes,CancellationToken token=default,long position=0)
    {
        var key=Mask;
        int index=(int)(position%key.Length);
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            bytes[i]^=key[index++];
            if(index==key.Length)index=0;
        }
    }

    internal static bool LooksLikeMpeg(ReadOnlySpan<byte> source,long length)
    {
        Span<byte> head=stackalloc byte[Math.Min(source.Length,96)];
        source[..head.Length].CopyTo(head);
        Restore(head);
        return GameAudioPorts.Candidate(head,".mp3",length)=="MP3";
    }

    internal sealed class ZipStream(Stream source):Stream
    {
        public override bool CanRead=>source.CanRead;
        public override bool CanSeek=>source.CanSeek;
        public override bool CanWrite=>false;
        public override long Length=>source.Length;
        public override long Position{get=>source.Position;set=>source.Position=value;}

        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> buffer)
        {
            long offset=Position;
            int read=source.Read(buffer);
            Restore(buffer[..read],position:offset);
            return read;
        }
        public override long Seek(long offset,SeekOrigin origin)=>source.Seek(offset,origin);
        public override void Flush(){}
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
