using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal sealed class KineticEnvelope
{
    private readonly byte[] key = new byte[40];
    private readonly bool[] pixelMask;
    private readonly int maskWidth, maskHeight, scanWidth;
    internal byte[] Plain { get; }

    internal KineticEnvelope(byte[] data, bool scene)
    {
        Require(data.Length >= 56 && I(data,0)==0 && I(data,4)==56 && I(data,12)==0, "Kinetic 分块头不匹配");
        int length=I(data,8);
        maskWidth=I(data,16); maskHeight=I(data,20); scanWidth=I(data,24);
        int tileW=I(data,28), tileH=I(data,32), cols=I(data,36), rows=I(data,40);
        int width=I(data,44), height=I(data,48), stored=I(data,52);
        int limit=scene ? 128*1024*1024 : 8*1024*1024;
        Require(stored==data.Length-56 && stored<=limit && length>0 && length<=stored &&
            maskWidth is >0 and <=256 && maskHeight is >0 and <=256 && scanWidth is >0 and <=32768 &&
            tileW is >0 and <=4096 && tileH is >0 and <=4096 && cols is >0 and <=4096 && rows is >0 and <=4096 &&
            width>0 && height>0 && width<=(long)tileW*cols && height<=(long)tileH*rows &&
            4L*(tileW+1)*(tileH+1)*cols*rows==stored && 4L*width*height>=length,"Kinetic 分块尺寸或输出范围不符");
        int period=scene?46:44, shift=scene?11:9, innerPeriod=scene?48:47, innerShift=scene?5:3;
        Require(stored>=3*period,"分块尾部不足以复核掩码");
        int tail=data.Length-period;
        Require(data.AsSpan(tail,period).SequenceEqual(data.AsSpan(tail-period,period)) &&
                data.AsSpan(tail,period).SequenceEqual(data.AsSpan(tail-2*period,period)),"分块尾部没有稳定填充周期");
        for(int i=0;i<period;i++){
            byte value=data[tail+Mod(i-shift-(stored-period),period)];
            if(i<key.Length)key[i]=value;
            else Require(value==0,"分块填充相位与当前读取配置不符");
        }
        Plain=new byte[length];
        for(int i=0;i<length;i++){
            int pixel=i/4, x=pixel%width, y=pixel/width;
            int tile=(y/tileH)*cols+x/tileW;
            int offset=4*((tile*(tileH+1)+y%tileH)*(tileW+1)+x%tileW)+(i%4);
            int a=(offset+shift)%period, b=(i+innerShift)%innerPeriod;
            Plain[i]=(byte)(data[56+offset]^(a<40?key[a]:0)^(b<40?key[b]:0));
        }
        pixelMask=new bool[maskWidth*maskHeight];
        int cursor=0;
        for(int y=0;y<maskHeight;y++){
            int alternate=y;
            for(int x=0;x<maskWidth;x++)
                pixelMask[y*maskWidth+x]=(((x&1)==(y&1)?key[cursor++%40]:alternate++)&1)!=0;
        }
    }
    internal void Restore(Span<byte> bytes){
        for(int i=0;i<bytes.Length;i++){
            int pixel=i/4;
            int y=Mod(pixel/scanWidth-3,maskHeight),x=Mod(pixel%scanWidth-2,maskWidth);
            if(pixelMask[y*maskWidth+x])bytes[i]^=key[i%40];
        }
    }
    private static int Mod(int n,int modulus) => (n%modulus+modulus)%modulus;
}
