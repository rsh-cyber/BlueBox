using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class KineticMedia
{
    internal static IEnumerable<ResourceSlice> Read(FileStream stream, KineticArchive.Entry e,byte[] prefixes,CancellationToken token,Action<string,string,string>? reject){
        string ext=Path.GetExtension(e.Name).ToLowerInvariant(),stem=Path.GetFileNameWithoutExtension(e.Name),path=stream.Name;
        ResourceSlice Item(string name,byte[]? data,string decoder)=>new(path,name,e.BodyOffset,e.BodySize,data,decoder){ArchiveIndex=e.Index,OriginalName=e.Name};
        if(e.BodySize>128*1024*1024){
            if(e.PrefixSize==0)yield return Item(e.Name,null,"Kinetic-原载荷");
            reject?.Invoke(path,e.Name,"条目超出当前内存解码范围");yield break;
        }
        byte[] data=new byte[e.PrefixSize+e.BodySize];
        if(e.PrefixSize>0)Buffer.BlockCopy(prefixes,32*e.PrefixSlot,data,0,e.PrefixSize);
        stream.Position=e.BodyOffset;stream.ReadExactly(data.AsSpan(e.PrefixSize));
        if(ext==".ogg"){
            byte[]? ogg=null;
            try{ogg=KineticAudio.Vorbis(data,token);}catch(InvalidDataException ex){reject?.Invoke(path,e.Name,ex.Message);}
            yield return ogg!=null?Item(e.Name,ogg,"Kinetic-Vorbis"):Item(e.Name+".stored",data,"Kinetic-原载荷");
            yield break;
        }
        yield return Item(e.Name,data,"Kinetic-原载荷");
        IEnumerable<ResourceSlice> Decode(){
            if(ext==".g00"){
                int emitted=0;
                foreach(var f in RealLiveRaster.Frames(data)){
                    token.ThrowIfCancellationRequested();emitted++;
                    bool multi=data[0]==2 && I(data,5)>1;
                    string name=(multi?$"{stem}.r{f.Index:D3}":stem)+".png";
                    yield return Item(name,PgdPng.Encode(f.Raster,token),"Kinetic-G00") with {
                        X=f.X,Y=f.Y,W=f.Raster.Width,H=f.Raster.Height,FrameInfo=$"G00/{data[0]} 区域 {f.Index} 画布 {U(data,1)}×{U(data,3)} 原点 {f.OriginX},{f.OriginY}"};
                }
                Require(emitted>0,"G00 没有可解码的区域");
            }else if(ext==".pdt"){
                var raster=Pdt10.Decode(data,token);
                yield return Item(stem+".png",PgdPng.Encode(raster,token),"Kinetic-PDT") with {W=raster.Width,H=raster.Height};
            }else if(e.Name.Equals("GAMEEXE.INI",StringComparison.OrdinalIgnoreCase)){
                yield return Item(stem+".decoded.ini",KineticMetadata.Config(data),"Kinetic-配置");
            }else if(ext is ".gan" or ".hik" or ".tcc"){
                yield return Item(e.Name+".json",KineticMetadata.Structure(ext,data),"Kinetic-元数据");
            }else if(ext==".ovk"){
                foreach(var (name,audio) in KineticAudio.Bank(data,e.Name,token,(track,reason)=>reject?.Invoke(path,e.Name+"/"+track,reason)))
                    yield return Item(name,audio,"Kinetic-OVK");
            }
        }
        using var it=Decode().GetEnumerator();
        while(true){
            try{if(!it.MoveNext())break;}
            catch(Exception ex) when(ex is InvalidDataException or OverflowException or ArgumentOutOfRangeException or System.Text.DecoderFallbackException){reject?.Invoke(path,e.Name,ex.Message);break;}
            yield return it.Current;
        }
    }
}
