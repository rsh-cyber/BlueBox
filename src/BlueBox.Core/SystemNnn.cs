using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class SystemNnn
{
    private sealed record Item(string Name,long Start,long End);
    internal static string IndexPath(string path)=>Path.ChangeExtension(path,
        Path.GetExtension(path).Equals(".gpk",StringComparison.OrdinalIgnoreCase)?".gtb":".vtb");
    private static uint U(ReadOnlySpan<byte> b,int off)=>BinaryPrimitives.ReadUInt32LittleEndian(b[off..]);
    private static void Require(bool valid,string reason){if(!valid)throw new InvalidDataException(reason);}
    private static bool FormatError(Exception e)=>e is InvalidDataException or IOException or ArgumentException or OverflowException or UnauthorizedAccessException;
    private static string PackType(ReadOnlySpan<byte> b)=>b.Length>=64 && b.Slice(48,9).SequenceEqual("PACKTYPE="u8)
        ? Encoding.ASCII.GetString(b.Slice(57,7)).Trim(' ','\0'):"";

    internal static bool Inspect(ScanInventory scan,ScanFile file,byte[] header){
        string ext=file.Extension;
        bool archive=ext is ".gpk" or ".vpk",script=ext==".spt" && NnnScenario.HasHeader(header);
        if(!script && (!(archive || ext is ".dwq" or ".wgq" or ".vaw") || (PackType(header)=="" && !(archive && File.Exists(IndexPath(file.Path))))))return false;
        int count=1;string warning="";bool readable=true;
        if(archive){
            try{count=Index(file.Path,scan.Token).Count;}
            catch(Exception ex) when(FormatError(ex)){warning=ex.Message;readable=false;count=0;}
        }
        scan.Findings.Add(new(){File=file,EngineId="systemnnn",Format=ext[1..].ToUpperInvariant(),Role=archive?"archive":"resource",
            Strong=readable,NativeReadable=readable,Entries=count,Warning=warning,
            Description=archive?"已检查配套索引与数据包边界":script?"SPT 字长、分类和头部指令":"System-NNN 媒体封装头"});
        return true;
    }

    internal static bool IsAuxiliary(string path,string root){
        string rel=Path.GetRelativePath(root,path).Replace('\\','/').ToLowerInvariant();
        string ext=Path.GetExtension(rel);
        if(rel.StartsWith("mai/"))return ext is ".mai" or ".png";
        if(rel.StartsWith("spt/") || rel.StartsWith("init/") || rel.StartsWith("init2/") || rel.StartsWith("nya/"))
            return ext is ".xtx" or ".fxf" or ".tbl" or ".dat";
        return rel.StartsWith("wgq/") && ext==".mml";
    }

    private static List<Item> Index(string path,CancellationToken token){
        string index=IndexPath(path),root=Path.GetDirectoryName(path)!;
        Require(SafeFiles.Within(index,root) && File.Exists(index) && (File.GetAttributes(index)&FileAttributes.ReparsePoint)==0,"没有可读的配套索引");
        long length=new FileInfo(path).Length;
        using var stream=File.OpenRead(index);
        Require(stream.Length is >=12 and <=16*1024*1024,"索引长度无效");
        byte[] t=new byte[(int)stream.Length];stream.ReadExactly(t);
        var rows=new List<(string Name,long At)>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Row(string name,long at){
            Require(name.Length>0 && name.IndexOfAny(['/','\\','\0'])<0 && names.Add(name),"名称重复或无效");
            SafeFiles.Child(root,name);
            Require(at>=0 && at<length && (rows.Count==0?at==0:at>rows[^1].At),"数据偏移重复或越界");rows.Add((name,at));
        }
        if(Path.GetExtension(path).Equals(".vpk",StringComparison.OrdinalIgnoreCase)){
            Require(t.Length%12==0 && t.Length>=24 && t.Length/12<=200001 && t.AsSpan(t.Length-12,8).IndexOfAnyExcept((byte)0)<0 && U(t,t.Length-4)==length,"VTB 尾记录与语音包长度不符");
            for(int j=0;j<t.Length-12;j+=12){
                token.ThrowIfCancellationRequested();var field=t.AsSpan(j,8);int zero=field.IndexOf((byte)0);
                Row(DataJson.Japanese.GetString(zero<0?field:field[..zero]),U(t,j+8));
            }
        }else{
            int n=checked((int)U(t,0));Require(n is >0 and <=200000 && 4L+n*8L<t.Length,"GTB 条目数或表边界无效");
            int strings=4+n*8;bool wide=t.AsSpan().EndsWith("over2G!\0"u8);
            int limit=wide?t.Length-16-8*n:t.Length;
            Require(limit>strings,"GTB 名称池越界");
            for(int i=0;i<n;i++){
                token.ThrowIfCancellationRequested();uint relative=U(t,4+i*4);
                Require(relative<limit-strings,"GTB 名称偏移越界");
                var tail=t.AsSpan(strings+(int)relative,Math.Min(256,limit-strings-(int)relative));
                int z=tail.IndexOf((byte)0);Require(z>0,"GTB 名称不完整");
                uint low=U(t,4+n*4+i*4);
                long at=wide?BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(limit+8*i)):low;
                Require((uint)at==low,"GTB 两份偏移表不一致");
                Row(DataJson.Japanese.GetString(tail[..z]),at);
            }
        }
        return rows.Select((r,i)=>new Item(r.Name,r.At,i+1<rows.Count?rows[i+1].At:length)).ToList();
    }

    internal static IEnumerable<ResourceSlice> Read(string path,List<string> notes,CancellationToken token,Action<string,string,string>? rejected){
        var ext=Path.GetExtension(path).ToLowerInvariant();bool packed=ext is ".gpk" or ".vpk";
        using var input=File.OpenRead(path);
        if(ext==".spt" || ext is not (".gpk" or ".vpk" or ".dwq" or ".wgq" or ".vaw" or ".mai" or ".png")){
            yield return new(path,Path.GetFileName(path),0,input.Length);yield break;
        }
        List<Item>? entries=null;
        try{entries=packed?Index(path,token):[new(Path.GetFileNameWithoutExtension(path),0,input.Length)];}
        catch(Exception ex) when(FormatError(ex)){notes.Add(Path.GetFileName(path)+"："+ex.Message);}
        if(entries==null)yield break;
        int failed=0;
        foreach(var item in entries){
            token.ThrowIfCancellationRequested();ResourceSlice? slice=null;
            try{
                int length=checked((int)(item.End-item.Start));Require(length is >0 and <=128*1024*1024,"条目超过支持的尺寸");
                input.Position=item.Start;var bytes=new byte[length];input.ReadExactly(bytes);
                if(ext is ".mai" or ".png"){
                    if(bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10})){
                        Require(MappedPngRepair.Validate(bytes,token),"PNG 像素或 CRC 校验失败");slice=new(path,item.Name+".png",0,length);
                    }else slice=new(path,Path.GetFileName(path),0,length);
                }else slice=Media(path,item,bytes,token);
            }catch(Exception ex) when(FormatError(ex)){
                rejected?.Invoke(path,item.Name,ex.Message);if(++failed<=12)notes.Add(Path.GetFileName(path)+"/"+item.Name+"："+ex.Message);
            }
            if(slice!=null)yield return slice;
        }
    }

    private static ResourceSlice Media(string path,Item item,byte[] bytes,CancellationToken token){
        string type=PackType(bytes);int offset=type=="2"?108:64;
        Require(bytes.Length>offset,"媒体封装截断");
        var body=bytes.AsSpan(offset);string ext;byte[]? changed=null;
        if(type is "8" or "8A"){
            Require(U(bytes,32)==body.Length && MappedPngRepair.Validate(body.ToArray(),token),"DWQ 的 PNG 长度、像素或 CRC 无效");ext=".png";
        }else if(type is "2" or "6"){
            Require(MappedOggRepair.Validate(body,token),"音频载荷未通过 Ogg 逐页 CRC");ext=".ogg";
        }else if(type=="0" && body.StartsWith("RIFF"u8)){
            Require(body.Length>=44 && U(body,4)==(uint)body.Length-8 && body.Slice(8,4).SequenceEqual("WAVE"u8),"VAW 的 RIFF/WAVE 长度无效");ext=".wav";
        }else if(type=="0" && body.StartsWith("BM"u8)){
            Require(body.Length>=54 && U(body,14)>=40 && U(body,10)>=54 && U(body,10)<body.Length,"DWQ 的 BMP 头无效");
            uint declared=U(body,2);ext=".bmp";
            if(declared!=body.Length){
                long width=U(body,18),height=U(body,22);
                int bits=BinaryPrimitives.ReadUInt16LittleEndian(body[28..]);
                long raster=checked(((width*bits+31)/32)*4*height);
                Require(declared==(uint)body.Length+2 && bits==8 && U(body,30)==0 && U(body,10)+raster==body.Length,"BMP 声明长度与像素不符");
                changed=body.ToArray();BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(2),(uint)changed.Length);
                if(U(changed,34)!=0)BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(34),checked((uint)raster));
            }
        }else throw new InvalidDataException("未支持的 PACKTYPE 或媒体签名："+type);
        return new(path,item.Name+ext,item.Start+offset,body.Length,changed,"System-NNN "+type);
    }

    internal static (string Kind,string Category) Classify(string name,string source){
        string rel=source.Replace('\\','/').ToLowerInvariant();string stem=Path.GetFileNameWithoutExtension(rel);
        string ext=Path.GetExtension(name).ToLowerInvariant();
        if(ext==".spt")return ("script",rel.StartsWith("mai/")?"补丁剧本":"剧情脚本");
        if(ext is ".xtx" or ".fxf" or ".tbl" or ".mml" or ".dat" or ".mai")return ("other","脚本与配置");
        if(ext is ".ogg" or ".wav")return ("audio",rel.EndsWith(".vpk")?"语音":rel.StartsWith("wgq/") || rel.EndsWith(".wgq")?"音乐":"音效");
        if(ext is ".png" or ".bmp"){
            string role=stem.TrimEnd('0','1','2','3','4','5','6','7','8','9');
            if(rel.StartsWith("mai/"))return ("image",rel.StartsWith("mai/ta")?"立绘":"界面");
            return ("image",role switch{"ev"=>"CG","bg"=>"背景","ta"=>"立绘","sys" or "sc" or "sm"=>"界面",_=>rel.Contains("/sys/")?"界面":"其他图像"});
        }
        return AssetKinds.Classify(name,source);
    }
}
