using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal static class KineticMetadata
{
    static readonly byte[] IniMask=Convert.FromHexString("e55dc38b450c85c075148b55ec8be55dc3a1e030440085c074095f5e33c05b8b");
    internal static byte[] Config(byte[] body){
        Require(body.Length>=9 && body.Length<=8*1024*1024,"配置包长度无效");
        var data=(byte[])body.Clone();
        for(int i=0;i<data.Length;i++)data[i]^=IniMask[i%32];
        Require(I(data,0)==data.Length && I(data,4) is >0 and <=16777216,"配置压缩头不符");
        var clear=Expand(data,0,data.Length);
        for(int i=0;i<clear.Length;i++)clear[i]^=IniMask[(i+7)%32];
        var encoding=Encoding.GetEncoding(DataJson.Japanese.CodePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        string text=encoding.GetString(clear);
        Require(!text.Contains('\0') && Regex.IsMatch(text,@"(?im)^#SEEN_START\s*=\s*\d+") && Regex.IsMatch(text,@"(?im)^#(?:REGNAME|CAPTION)\s*="),"配置文本缺少可核验的启动场景及标题字段");
        return clear;
    }

    sealed class Fields(byte[] bytes){
        public int Pos {get;private set;}
        public bool End=>Pos==bytes.Length;
        public int Next(){Require(Pos<=bytes.Length-4,"字段被截断");int v=I(bytes,Pos);Pos+=4;return v;}
        public int Count(int max){int n=Next();Require(n>=0 && n<=max,"条目数越界");return n;}
        public void Tag(int expected)=>Require(Next()==expected,"控制标签不符");
        public string Name(){
            int n=Count(512);Require(n>=1 && Pos<=bytes.Length-n && bytes[Pos+n-1]==0,"名称范围或终止符不符");
            string name=DataJson.Japanese.GetString(bytes,Pos,n-1);Require(!name.Any(char.IsControl),"名称含控制字符");Pos+=n;return name;
        }
    }
    internal static byte[] Structure(string ext,byte[] data){
        Require(data.Length<=8*1024*1024,"元数据范围过大");
        object info=ext switch {".gan"=>Animation(data),".hik"=>Background(data),_=>Curves(data)};
        return JsonSerializer.SerializeToUtf8Bytes(info,DataJson.Options);
    }
    static object Animation(byte[] data){
        var r=new Fields(data);r.Tag(10000);r.Tag(10000);r.Tag(10100);
        string image=r.Name();r.Tag(20000);int groups=r.Count(4096);
        var sets=new List<List<Dictionary<int,int>>>();
        for(int i=0;i<groups;i++){
            r.Tag(30000);int n=r.Count(65536);var frames=new List<Dictionary<int,int>>();
            for(int j=0;j<n;j++){
                var frame=new Dictionary<int,int>();int tag;
                while((tag=r.Next())!=999999){
                    Require(tag is >=30100 and <=30105 && frame.TryAdd(tag,r.Next()),"GAN 帧标签无效或重复");
                }
                frames.Add(frame);
            }
            sets.Add(frames);
        }
        Require(r.End,"GAN 表后存在未解析字段");return new{image,sets};
    }
    static object Background(byte[] data){
        var r=new Fields(data);r.Tag(10000);r.Tag(10000);
        var fields=new List<object>();var images=new List<string>();int layers=-1,seenLayers=0,frames=0;
        while(!r.End){
            int at=r.Pos,tag=r.Next();
            if(tag is 20100 or 40100){
                string value=r.Name(); fields.Add(new{at,tag,value});
                if(tag==40100){
                    images.Add(value);fields.Add(new{at=r.Pos,values=new[]{r.Next(),r.Next()}});
                }
                continue;
            }
            int count=tag switch{
                10100 or 10101 or 10102 or 20000 or 20001 or 21000 or 21003 or 21100 or 21200 or 21203 or 21301 or 30000 or 30001 or 30100 or 30101 or 30102 or 40000 or 40102=>1,
                10103 or 20101 or 21202 or 40103=>2,
                21001 or 21101 or 21201 or 21300=>4,21002=>5,40101=>31,_=>0};
            Require(count>0,"HIK 遇到未验证标签 "+tag);
            var values=new int[count];for(int i=0;i<count;i++)values[i]=r.Next();
            if(tag==20000){Require(layers<0,"HIK 层表重复");layers=values[0];}
            if(tag==20001)seenLayers++;
            if(tag==40000){Require(values[0]>=0 && values[0]<=65536,"HIK 帧数无效");frames=checked(frames+values[0]);}
            fields.Add(new{at,tag,values});
        }
        Require(layers>0 && layers==seenLayers && images.Count==frames && frames>0,"HIK 图层或帧数不符");
        return new{layers,images,fields};
    }
    static object Curves(byte[] data){
        Require(data.Length>=8 && I(data,0) is >0 and <=65536,"TCC 头无效");
        int slots=I(data,0),count=I(data,4);Require(8L+4L*slots<=data.Length && count>=0 && count<=slots,"TCC 索引越界");
        var tables=new List<object>();int end=8+slots*4;
        for(int i=0;i<slots;i++){
            int at=I(data,8+4*i);if(at==0)continue;
            Require(at==end && at<=data.Length-832 && I(data,at+4)==768,"TCC 曲线长度或偏移不符");
            var channels=new List<int[]>();
            for(int j=0;j<3;j++)channels.Add(data.AsSpan(at+64+j*256,256).ToArray().Select(v=>(int)v).ToArray());
            tables.Add(new{slot=i,offset=at,channels});end=at+832;
        }
        Require(tables.Count==count && end==data.Length,"TCC 表数量或结束位置不符");
        return new{slots,tables};
    }
}
