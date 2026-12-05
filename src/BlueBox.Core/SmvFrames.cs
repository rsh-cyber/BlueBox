namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadSmv(DirectoryReader reader)
    {
        Check(reader.Length>=0x52 && reader.Dword(4)==reader.Length);
        int count=Count(reader.Dword(8));
        long header=reader.Dword(0x40);
        Check(header>=14 && reader.Dword(0x4e)==8);
        long paletteAt=0x44+header;
        const int paletteLength=1024,recordLength=16;
        long indexAt=paletteAt+paletteLength;
        long entryStart=indexAt+recordLength*(long)count;
        Check(entryStart<=reader.Length);
        byte[] palette=reader.Read(paletteAt,paletteLength);
        for(int i=0;i<count;i++)
        {
            var record=reader.Read(indexAt+i*recordLength,8);
            long position=U32(record),length=U32(record.AsSpan(4));
            Check(position>=entryStart && position<=reader.Length && length>=10 && length<=reader.Length-position);
            byte[] prefix=reader.Read(position,8);
            Check(At(prefix,"TX04"u8));
            int w=U16(prefix.AsSpan(4)),h=U16(prefix.AsSpan(6));
            Check(w>0 && h>0 && (long)w*h<=PgdDecoder.MaxPixels);
            reader.Add($"{reader.Stem}#{i:D2}",position,length,Storage.SmvFrame,mask:palette,
                frame:new FrameGeometry(0,0,w,h,1));
        }
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] DecodeSmvFrame(byte[] input,byte[] palette,CancellationToken token)
    {
        Need(input.Length>=10 && input.AsSpan().StartsWith("TX04"u8) && palette.Length==1024);
        int width=U(input,4),height=U(input,6);
        PixelCount(width,height);
        int size=checked(((width+3)&~3)*height);
        Need(size<=MaxBytes);
        byte[] indices=ExpandTx04(input,8,width,size,token);
        return FromPalette(width,height,indices.AsSpan(0,width*height),palette,width,token).Body;
    }
}
