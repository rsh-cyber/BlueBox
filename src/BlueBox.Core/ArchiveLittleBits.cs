namespace BlueBox.Core;

internal ref struct ArchiveLittleBits(ReadOnlySpan<byte> input)
{
    private readonly ReadOnlySpan<byte> bytes=input;
    private int position;

    internal int Take(int width)
    {
        if(width is <=0 or >16 || position+width>bytes.Length*8L)
            throw new InvalidDataException("压缩位流已截断");
        int result=0;
        for(int i=0;i<width;i++,position++)result|=((bytes[position>>3]>>(position&7))&1)<<i;
        return result;
    }
}
