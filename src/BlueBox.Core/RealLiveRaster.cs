using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class RealLiveRaster
{
    internal sealed record Frame(int Index,int X,int Y,int OriginX,int OriginY,PgdRaster Raster);
    static byte[] Surface(int w,int h){
        Require(w>0 && h>0 && (long)w*h<=PgdDecoder.MaxPixels,"G00 图像尺寸越界");
        return new byte[checked(4*w*h)];
    }
    internal static IEnumerable<Frame> Frames(byte[] b)
    {
        Require(b.Length>=13,"G00 头太短");
        int w=U(b,1),h=U(b,3);
        Require(w>0 && h>0 && (long)w*h<=PgdDecoder.MaxPixels,"G00 画布尺寸越界");
        if(b[0] is 0 or 1){
            bool trueColor=b[0]==0;
            var data=Expand(b,5,b.Length-5,false,trueColor?3:1,trueColor?1:2,checked(w*h));
            byte[] pixels=Surface(w,h);
            int colors=trueColor?0:U(data,0),tableEnd=trueColor?0:2+4*colors;
            Require(data.Length==tableEnd+(trueColor?3L:1)*w*h,"G00 像素长度不符");
            for(int i=0;i<w*h;i++){
                int at=trueColor?i*3:2+4*data[tableEnd+i];
                if(!trueColor)Require(at<tableEnd,"G00 调色板索引越界");
                pixels[4*i]=data[at];pixels[4*i+1]=data[at+1];pixels[4*i+2]=data[at+2];pixels[4*i+3]=trueColor?(byte)255:data[at+3];
            }
            yield return new(0,0,0,0,0,new(){Width=w,Height=h,Bgra=pixels});yield break;
        }
        Require(b[0]==2,"未支持的 G00 变体");
        int count=I(b,5);
        Require(count>0 && count<=16384 && 17L+24L*count<=b.Length,"G00 区域表越界");
        int head=9+24*count;var body=Expand(b,head,b.Length-head);
        Require(body.Length>=4+8L*count && I(body,0)==count,"G00 内外区域数不符");
        var spans=new HashSet<(int Offset,int Length)>();
        for(int i=0;i<count;i++)if(I(body,8+8*i)>0)spans.Add((I(body,4+8*i),I(body,8+8*i)));
        for(int r=0;r<count;r++){
            int ro=9+r*24,x=I(b,ro),y=I(b,ro+4),right=I(b,ro+8),bottom=I(b,ro+12);
            int at=I(body,4+r*8),len=I(body,8+r*8);
            if(len==0)continue;
            if(len<0){len=checked(-len);Require(spans.Contains((at,len)),"G00 重用区域无对应的正长度块");}
            Require(at>=4+8*count && len>=116 && at<=body.Length-len && U(body,at)==1,"G00 区域块无效");
            int rw=checked(right-x+1),rh=checked(bottom-y+1);
            byte[] surface=Surface(rw,rh);
            int tiles=U(body,at+2),pos=at+116,limit=at+len;
            for(int j=0;j<tiles;j++){
                Require(pos<=limit-92,"G00 瓦片头越界");
                int tx=U(body,pos),ty=U(body,pos+2),tw=U(body,pos+6),th=U(body,pos+8);
                pos+=92;long bytes=4L*tw*th;
                Require(bytes<=limit-pos && tx+tw<=rw && ty+th<=rh,"G00 瓦片像素越界");
                for(int row=0;row<th;row++)
                    Buffer.BlockCopy(body,pos+row*tw*4,surface,((ty+row)*rw+tx)*4,4*tw);
                pos+=(int)bytes;
            }
            yield return new(r,x,y,I(b,ro+16),I(b,ro+20),new(){Width=rw,Height=rh,Bgra=surface});
        }
    }
}