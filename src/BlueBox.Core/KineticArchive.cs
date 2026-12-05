using System.Text;
using System.Text.Json;
using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal static class KineticArchive
{
    internal const string Engine="Kinetic Novel / PAK";
    internal sealed record Entry(int Index,string Name,long BodyOffset,int BodySize,int PrefixSlot,int PrefixSize);
    internal static bool LooksLike(byte[] head,long size) => head.Length>=60 && I(head,0) is >=192 and <=8388608 &&
        I(head,0)<=size && I(head,4)==0 && I(head,8)==56 && I(head,16)==0 && I(head,56)==I(head,0)-60;

    internal static List<Entry> Directory(byte[] block,long fileSize)
        =>Directory(block,fileSize,out _);
    private static List<Entry> Directory(byte[] block,long fileSize,out byte[] prefixData)
    {
        var envelope=new KineticEnvelope(block,false);
        var plain=envelope.Plain;
        Require(plain.Length>=16 && I(plain,0)==plain.Length-4,"Kinetic 目录长度不符");
        envelope.Restore(plain.AsSpan(4));
        int count=I(plain,8),prefixes=I(plain,12);
        Require(I(plain,4)==10 && count is >0 and <=100000 && prefixes>=0 && prefixes<=count &&
            16L+56L*count+32L*prefixes<=plain.Length,"Kinetic v10 目录或前缀表越界");
        var encoding=Encoding.GetEncoding(DataJson.Japanese.CodePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        prefixData=plain.AsSpan(16+56*count,32*prefixes).ToArray();
        var entries=new List<Entry>(count);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long origin=block.Length+4L;
        for(int i=0;i<count;i++){
            int record=16+56*i, end=Array.IndexOf(plain,(byte)0,record,40);
            Require(end>record,"Kinetic 条目名缺少终止符");
            string name=encoding.GetString(plain,record,end-record);
            Require(name.IndexOfAny(Path.GetInvalidFileNameChars())<0 && name is not ("." or "..") && names.Add(name),"Kinetic 条目名无效或重名");
            int size=I(plain,record+40),relative=I(plain,record+44),slot=I(plain,record+48),prefix=I(plain,record+52);
            Require(size>0 && relative>=0 && origin+relative+size<=fileSize &&
                (prefix==0 && slot==0 || prefix==32 && slot>=0 && slot<prefixes),"Kinetic 条目或前缀越界");
            entries.Add(new(i,name,origin+relative,size,slot,prefix));
        }
        long last=origin;
        foreach(var entry in entries.OrderBy(e=>e.BodyOffset)){
            Require(last<=entry.BodyOffset,"Kinetic 目录的数据范围重叠");last=entry.BodyOffset+entry.BodySize;
        }
        return entries;
    }
    internal static IEnumerable<ResourceSlice> Read(string path,string root,List<string> notes,CancellationToken token,Action<string,string,string>? reject)
    {
        using var stream=File.OpenRead(path);
        byte[] head=new byte[60];stream.ReadExactly(head);
        Require(LooksLike(head,stream.Length),"Kinetic 封包头不符");
        byte[] block=new byte[I(head,0)-4];stream.Position=4;stream.ReadExactly(block);
        var entries=Directory(block,stream.Length,out var prefixData);
        long end=entries.Max(e=>e.BodyOffset+e.BodySize);
        var report=JsonSerializer.SerializeToUtf8Bytes(new{version=10,entries,trailingBytes=stream.Length-end,
            scope="基础目录，偏移为主包绝对位置。前缀槽按 32 字节计。附加区和本地化覆盖另行核验。"},DataJson.Options);
        yield return new(path,"Kinetic目录.json",4,block.Length,report,"Kinetic-目录");
        foreach(var entry in entries.Where(e=>e.Name.Equals("SEEN.TXT",StringComparison.OrdinalIgnoreCase))){
            token.ThrowIfCancellationRequested();
            if(entry.PrefixSize!=0 || entry.BodySize>128*1024*1024){reject?.Invoke(path,entry.Name,"场景容器超出当前配置");continue;}
            stream.Position=entry.BodyOffset;
            byte[] body=new byte[entry.BodySize];stream.ReadExactly(body);
            yield return new(path,entry.Name,entry.BodyOffset,entry.BodySize,body,"Kinetic-容器"){ArchiveIndex=entry.Index,OriginalName=entry.Name};
            KineticEnvelope env; List<(int Id,int Offset,int Size)> scenes;
            try{
                env=new(body,true);
                Require(env.Plain.Length>=80000,"SEEN 场景表不完整");
                scenes=[];
                for(int i=0;i<10000;i++){
                    int at=I(env.Plain,8*i),size=I(env.Plain,8*i+4);
                    if(size==0)continue;
                    Require(at>=80000 && size>=464 && at<=env.Plain.Length-size,"SEEN 场景条目越界");
                    scenes.Add((i,at,size));
                }
                Require(scenes.Count>0,"SEEN 场景表为空");
                int last=80000;
                foreach(var row in scenes.OrderBy(s=>s.Offset)){
                    Require(row.Offset>=last,"SEEN 场景范围重叠");last=row.Offset+row.Size;
                }
            }catch(InvalidDataException ex){reject?.Invoke(path,entry.Name,ex.Message);continue;}
            foreach(var scene in scenes){
                token.ThrowIfCancellationRequested();
                string label=$"SEEN{scene.Id:D4}";
                byte[] bc,markers;
                try{
                    byte[] part=env.Plain.AsSpan(scene.Offset,scene.Size).ToArray();
                    int pos=I(part,32),unpacked=I(part,36),packed=I(part,40),table=I(part,8),count=I(part,12);
                    Require(I(part,0)==464 && I(part,4)==10002 && pos>=464 && packed>=8 && pos<=part.Length-packed &&
                        unpacked is >=0 and <=33554432 && count>=0 && table>=464 && table+4L*count<=pos,"未验证的 Kinetic 场景头或表范围");
                    env.Restore(part.AsSpan(pos,packed));
                    bc=RealLiveBinary.Scene(part,0,part.Length,"");
                    markers=part.AsSpan(table,count*4).ToArray();
                }catch(InvalidDataException ex){reject?.Invoke(path,label,ex.Message);continue;}
                yield return new(path,label+".rlbc",entry.BodyOffset,entry.BodySize,bc,"Kinetic-SEEN"){OriginalName=entry.Name,ArchiveIndex=entry.Index};
                yield return new(path,label+".kidoku",entry.BodyOffset,entry.BodySize,markers,"Kinetic-已读表"){OriginalName=entry.Name,ArchiveIndex=entry.Index};
            }
        }
        foreach(var entry in entries.Where(e=>!e.Name.Equals("SEEN.TXT",StringComparison.OrdinalIgnoreCase))){
            token.ThrowIfCancellationRequested();
            foreach(var item in KineticMedia.Read(stream,entry,prefixData,token,reject))yield return item;
        }
        foreach(var item in KineticLocalizedImages.Read(root,stream,entries,prefixData,end,notes,token,reject))yield return item;
        notes.Add($"Kinetic 基础目录 {entries.Count} 项。场景容器和已验证的场景已导出。包尾附加区 {stream.Length-end:N0} 字节单列。");
    }
}
