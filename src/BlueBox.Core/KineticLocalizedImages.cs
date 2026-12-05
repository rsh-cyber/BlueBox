using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal static class KineticLocalizedImages
{
    sealed record Replacement(KineticArchive.Entry Base,int Offset,int Size,byte[] Prefix);

    // Installed PE data can contain an absolute-offset directory referring to the appended area of the PAK.
    // Accept only a complete directory corroborated by every name, slot and unchanged payload range.
    static List<Replacement>? Match(byte[] exe,int at,List<KineticArchive.Entry> entries,byte[] prefixes,long pakSize,long baseEnd){
        int count=entries.Count;
        if(at<0 || at+12L+56L*count+prefixes.Length>exe.Length || I(exe,at)!=10 || I(exe,at+4)!=count ||
            I(exe,at+8)!=prefixes.Length/32)return null;
        var changed=new List<Replacement>();
        for(int i=0;i<count;i++){
            var e=entries[i];int p=at+12+56*i, nul=Array.IndexOf(exe,(byte)0,p,40);
            if(nul<=p || DataJson.Japanese.GetString(exe,p,nul-p)!=e.Name ||
                I(exe,p+48)!=e.PrefixSlot || I(exe,p+52)!=e.PrefixSize)return null;
            int size=I(exe,p+40),off=I(exe,p+44);
            if(size<=0 || off<0 || (long)off+size>pakSize)return null;
            var prefix=exe.AsSpan(at+12+56*count+32*e.PrefixSlot,e.PrefixSize);
            if((long)off==e.BodyOffset && size==e.BodySize){
                if(!prefix.SequenceEqual(prefixes.AsSpan(32*e.PrefixSlot,e.PrefixSize)))return null;
            }else{
                if(off<baseEnd)return null;
                changed.Add(new(e,off,size,prefix.ToArray()));
            }
        }
        long end=baseEnd;
        foreach(var r in changed.OrderBy(r=>r.Offset)){
            if(r.Offset<end)return null;end=(long)r.Offset+r.Size;
        }
        return changed.Count>0 && changed.Count<count ? changed : null;
    }
    internal static IEnumerable<ResourceSlice> Read(string root,FileStream pak,List<KineticArchive.Entry> entries,byte[] prefixes,long baseEnd,List<string> notes,CancellationToken token,Action<string,string,string>? reject){
        if(baseEnd>=pak.Length)yield break;
        byte[] first=DataJson.Japanese.GetBytes(entries[0].Name+'\0');
        foreach(string exePath in Directory.EnumerateFiles(root,"*.exe").Order(StringComparer.OrdinalIgnoreCase)){
            var info=new FileInfo(exePath);byte[] exe;
            try{
                if((info.Attributes&FileAttributes.ReparsePoint)!=0 || info.Length is <64 or >33554432)continue;
                exe=File.ReadAllBytes(exePath);
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){notes.Add(info.Name+" 覆盖目录未读取："+ex.Message);continue;}
            if(exe.Length<64 || exe[0]!=77 || exe[1]!=90)continue;
            int pe=I(exe,60);if(pe<64 || pe>exe.Length-24 || I(exe,pe)!=0x4550)continue;
            int start=0;List<Replacement>? table=null;
            while(start<=exe.Length-first.Length){
                int found=exe.AsSpan(start).IndexOf(first);
                if(found<0)break;start+=found;
                table=Match(exe,start-12,entries,prefixes,pak.Length,baseEnd);
                if(table!=null)break;
                start+=first.Length;
            }
            if(table==null)continue;
            string exeName=info.Name;var catalog=new List<object>();
            foreach(var rep in table){
                token.ThrowIfCancellationRequested();
                var e=rep.Base;
                if(!e.Name.EndsWith(".g00",StringComparison.OrdinalIgnoreCase) || rep.Size>128*1024*1024)continue;
                byte[] raw=new byte[rep.Prefix.Length+rep.Size];rep.Prefix.CopyTo(raw,0);
                pak.Position=rep.Offset;pak.ReadExactly(raw.AsSpan(rep.Prefix.Length));
                string prefix=exeName+".覆盖/"+Path.GetFileNameWithoutExtension(e.Name);
                int count=0,trailer=0;
                IEnumerable<ResourceSlice> One(){
                    Require(raw.Length>=13,"G00 头不完整");
                    int regions=raw[0]==2?I(raw,5):1;
                    Require(regions is >0 and <=16384,"G00 区域数无效");
                    int at=raw[0]==2?9+24*regions:5;Require(at<=raw.Length-8,"G00 压缩头越界");
                    int declared=I(raw,at);byte[] decoded=raw;
                    if(declared!=raw.Length-at){
                        Require(declared>0 && declared<=raw.Length-at-8,"覆盖 G00 压缩区越界");
                        int length=declared+8;trailer=raw.Length-at-length;
                        decoded=raw.AsSpan(0,at+length).ToArray();
                        BinaryPrimitives.WriteInt32LittleEndian(decoded.AsSpan(at),length);
                    }
                    foreach(var f in RealLiveRaster.Frames(decoded)){
                        count++;string name=prefix+(regions>1?$".r{f.Index:D3}":"")+".png";
                        yield return new(pak.Name,name,rep.Offset,rep.Size,PgdPng.Encode(f.Raster,token),"Kinetic-覆盖图像"){
                            OriginalName=e.Name,ArchiveIndex=e.Index,X=f.X,Y=f.Y,W=f.Raster.Width,H=f.Raster.Height,
                            FrameInfo=$"{exeName} 对照目录 · G00/{raw[0]} 区域 {f.Index} 画布 {U(raw,1)}×{U(raw,3)}"};
                    }
                    Require(count>0,"G00 没有非空区域");
                }
                using var it=One().GetEnumerator();bool complete=true;
                while(true){
                    try{if(!it.MoveNext())break;}
                    catch(Exception ex) when(ex is InvalidDataException or OverflowException or ArgumentOutOfRangeException){reject?.Invoke(pak.Name,prefix,ex.Message);complete=false;break;}
                    yield return it.Current;
                }
                catalog.Add(new{e.Name,rep.Offset,rep.Size,frames=count,trailingBytes=trailer,complete});
            }
            yield return new(pak.Name,exeName+".覆盖目录.json",baseEnd,pak.Length-baseEnd,
                JsonSerializer.SerializeToUtf8Bytes(new{program=exeName,sha256=Convert.ToHexString(SHA256.HashData(exe)),tableOffset=start-12,changed=table.Count,images=catalog},DataJson.Options),"Kinetic-覆盖目录");
            notes.Add($"{exeName} 的绝对地址目录核对通过，包尾 {table.Count} 项覆盖与基础图像分开保存。");
        }
    }
}
