namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void Cp3FrameIndex(DirectoryReader input)
    {
        int count=Count(input.Dword(8));Check(count>=2);
        long at=44;
        for(int i=0;i<count;i++)
        {
            var frame=new FrameGeometry(Signed(input.Dword(at)),Signed(input.Dword(at+4)),
                Signed(input.Dword(at+8)),Signed(input.Dword(at+12)),4);
            if(frame.Width==0 || frame.Height==0){at+=16;continue;}
            int length=checked(frame.ByteCount+16);
            input.Add($"{input.Stem}#{i:D4}",at,length,Storage.RasterFrame,expanded:16,frame:frame);
            at+=length;
        }
    }

    private static void TanakaImageIndex(DirectoryReader input)
    {
        int count=Count(input.Dword(4));
        long at=32,payload=input.Dword(8);
        Check(payload>=34 && payload<input.Length);
        if((input.Byte(12)&1)!=0 && count>1)
        {
            int prefix=input.Word(at);
            Check(prefix>=2 && at+prefix<payload);
            at+=prefix;count--;
        }
        for(int i=0;i<count;i++)
        {
            int width=input.Word(at);
            Check(width>=3 && at+width<=payload);
            string name=CString(input.Read(at+2,width-2));
            var header=input.Read(payload,8);
            bool isImage=At(header,"BC"u8);
            Check(isImage || At(header,"$SEQ"u8));
            long bytes=U32(header.AsSpan(isImage?2:4));
            Check(bytes>=8);
            input.Add(name,payload,bytes);
            payload+=bytes;
            at+=width;
        }
    }
}
