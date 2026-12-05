namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record FrameGeometry(int X,int Y,int Width,int Height,int Depth,int Packing=0)
    {
        internal int ByteCount
        {
            get
            {
                Check(Width>0 && Height>0 && Width<=32768 && Height<=32768 && Depth is 1 or 3 or 4 &&
                    (long)Width*Height<=16*1024*1024);
                return checked(Width*Height*Depth);
            }
        }
    }
    private sealed class FrameSequence
    {
        internal byte[]? Previous {get;set;}
        internal int Ordinal {get;set;}=-1;
    }

    private static void KaguyaFrames(DirectoryReader input,string tag)
    {
        bool old=tag=="ANM/KAGUYA";
        bool plain=old || tag is "AN10/KAGUYA" or "AN20/KAGUYA" or "PLT/KAGUYA";
        long table=tag is "AN20/KAGUYA" or "AN21/KAGUYA"?KaguyaFrameTableEnd(input):
            tag is "PLT/KAGUYA" or "PL10"?4:0x18+input.Word(0x14)*4L;
        if(tag=="AN21/KAGUYA")
        {
            Check(At(input.Read(table,7),"[PIC]10"u8));
            table+=7;
        }

        int count=Count(input.Word(table));Check(count<=32767);
        long position=table+2+(tag switch
        {
            "AN20/KAGUYA" or "AN21/KAGUYA"=>16,
            "PL10" or "PLT/KAGUYA"=>16,
            _=>0
        });
        if(plain)
        {
            long origin=tag switch{"AN20/KAGUYA"=>table+2,"PLT/KAGUYA"=>4,_=>4};
            int x=Signed(input.Dword(origin)),y=Signed(input.Dword(origin+4));
            int headerLength=old?16:20;
            for(int index=0;index<count;index++)
            {
                var frame=ReadFrameGeometry(input,position,old?4:0);
                Check(frame.Depth!=1 || tag=="AN20/KAGUYA");
                frame=frame with{X=checked(frame.X+x),Y=checked(frame.Y+y)};
                int length=checked(headerLength+frame.ByteCount);
                input.Add($"{input.Stem}#{index:D2}",position,length,Storage.RasterFrame,
                    expanded:headerLength,frame:frame);
                position+=length;
            }
            return;
        }

        var first=ReadFrameGeometry(input,position,0);
        var canvas=first;
        if(tag=="PL10")
        {
            canvas=ReadFrameGeometry(input,6,first.Depth);
            Check(first.Width==canvas.Width && first.Height==canvas.Height);
        }
        else if(count>1)
        {
            long expanded=(long)checked(canvas.X+canvas.Width)*checked(canvas.Y+canvas.Height)*canvas.Depth;
            Check(expanded==canvas.ByteCount);
        }
        position+=20;
        input.Add($"{input.Stem}#00",position,first.ByteCount,Storage.RasterFrame,frame:canvas);
        position+=first.ByteCount;
        for(int index=1;index<count;index++)
        {
            int step=input.Byte(position);long stored=input.Dword(position+1);position+=5;
            Check(step>0 && step<=canvas.ByteCount && stored>0);
            input.Add($"{input.Stem}#{index:D2}",position,stored,Storage.RasterFrame,
                frame:canvas with{Packing=step});
            position+=stored;
        }
    }

    private static long KaguyaFrameTableEnd(DirectoryReader input)
    {
        int count=input.Word(4);
        Check(count<=32767);
        long position=8;
        for(int i=0;i<count;i++)
        {
            input.Cancellation.ThrowIfCancellationRequested();
            position+=input.Byte(position) switch
            {
                0=>1,1=>9,>=2 and <=5=>5,
                _=>throw new InvalidDataException("KaGuYa 动画帧表结构无效")
            };
        }
        return position+2+8L*input.Word(position);
    }

    private static FrameGeometry ReadFrameGeometry(DirectoryReader input,long position,int fixedDepth)
    {
        return new(Signed(input.Dword(position)),Signed(input.Dword(position+4)),Signed(input.Dword(position+8)),
            Signed(input.Dword(position+12)),fixedDepth==0?Signed(input.Dword(position+16)):fixedDepth);
    }

    private static int Signed(uint value)=>unchecked((int)value);

    private static byte[] RestoreRasterFrame(DirectoryReader input,Entry row,FrameSequence state,CancellationToken token)
    {
        var frame=row.Frame!;
        byte[]? previous=state.Previous;
        state.Previous=null;
        var stored=input.Read(row.Offset+row.Expanded,checked((int)row.Length-row.Expanded),LegacyCompression.MaxOutput);
        byte[] pixels=stored;
        if(frame.Packing!=0)
        {
            Check(previous?.Length==frame.ByteCount);
            pixels=KaguyaFrameRle(stored,frame.ByteCount,frame.Packing,token);
            for(int i=0;i<pixels.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                pixels[i]=unchecked((byte)(pixels[i]+previous![i]));
            }
        }
        var png=LegacyPictures.KaguyaFramePng(frame.Width,frame.Height,frame.Depth,pixels,token);
        state.Previous=pixels;
        return png;
    }

    private static byte[] KaguyaFrameRle(byte[] input,int bytes,int step,CancellationToken token)
    {
        byte[] output=new byte[bytes];
        int at=0;
        for(int lane=0;lane<step;lane++)
        {
            token.ThrowIfCancellationRequested();
            byte prior=ReadByte();
            output[lane]=prior;
            int dest=lane+step;
            while(dest<bytes)
            {
                if((at&0xfff)==0)token.ThrowIfCancellationRequested();
                byte next=ReadByte();
                output[dest]=next;dest+=step;
                if(next==prior)
                {
                    int count=ReadByte();
                    if((count&128)!=0)count=((count&127)<<8)+ReadByte()+128;
                    for(int i=0;i<count && dest<bytes;i++,dest+=step)output[dest]=next;
                    if(dest<bytes){next=ReadByte();output[dest]=next;dest+=step;}
                }
                prior=next;
            }
        }
        return output;

        byte ReadByte()
        {
            Check(at<input.Length);
            return input[at++];
        }
    }

    internal static byte[] ExpandKaguyaPicture(ReadOnlySpan<byte> input,int size,CancellationToken token)=>
        RestoreKaguya(input,size,true,token,stopAtZero:true);
}
