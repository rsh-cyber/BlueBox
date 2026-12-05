using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class FvpTests
{
    private static byte[] Image(int type){
        int bytes=type==0?3:type<3?4:1;byte[] h=new byte[44];"hzc1"u8.CopyTo(h);BitConverter.GetBytes(2*bytes).CopyTo(h,4);
        BitConverter.GetBytes(32).CopyTo(h,8);"NVSG"u8.CopyTo(h.AsSpan(12));h[18]=(byte)type;h[20]=h[22]=1;h[32]=2;
        using var output=new MemoryStream();output.Write(h);
        using(var z=new ZLibStream(output,CompressionLevel.Fastest,true))z.Write(Enumerable.Range(0,2*bytes).Select(x=>(byte)(type==4?x%2:x*20)).ToArray());
        return output.ToArray();
    }
    private static byte[] Pack(string[] names,byte[][] data){
        var pool=names.Select(n=>Encoding.ASCII.GetBytes(n+"\0")).ToArray();int namesLength=pool.Sum(x=>x.Length);
        using var m=new MemoryStream();using var writer=new BinaryWriter(m);
        writer.Write(names.Length);writer.Write(namesLength);int payload=8+12*names.Length+namesLength+3;
        // Reversed directory name order and padded data start are both valid.
        for(int i=0;i<names.Length;i++){writer.Write(pool.Skip(i+1).Sum(x=>x.Length));writer.Write(payload);writer.Write(data[i].Length);payload+=data[i].Length;}
        foreach(var name in pool.Reverse())writer.Write(name);writer.Write(new byte[3]);foreach(var bytes in data)writer.Write(bytes);return m.ToArray();
    }
    internal static void Run(string root,Action<string,Action> test){
        test("HCB 同参转发与显式条件，跳过写入的路径保持待核",()=>{
            static FvpCode Fixture(bool bypass){
                using var stream=new MemoryStream();using var writer=new BinaryWriter(stream);
                writer.Write(0);writer.Write(new byte[]{1,2,0});
                // Optional path to return without assigning the voice slot.
                if(bypass){int target=(int)stream.Position+5+24;writer.Write((byte)7);writer.Write(target);}
                int first=(int)stream.Position;writer.Write(new byte[]{16,254,12,1,35,7});writer.Write(first+19);
                writer.Write((byte)8);writer.Write((byte)21);writer.Write((ushort)33);
                writer.Write((byte)6);writer.Write(first+24);
                writer.Write(new byte[]{16,253,21,33,0,4,4});
                writer.Write(new byte[]{1,2,0,16,253,16,254,2});writer.Write(4);writer.Write(new byte[]{4,4});
                int end=(int)stream.Length;writer.Write(4);writer.Write(new byte[9]);byte[] result=stream.ToArray();
                BitConverter.GetBytes(end).CopyTo(result,0);return new FvpCode(result,default);
            }
            var ok=Fixture(false);var f=ok.Functions.Keys.Last();
            if(ok.Forwarded(f)!=4 || ok.VoiceRule(4,33)!=new FvpCode.Cue(0,1,1,true) || Fixture(true).VoiceRule(4,33).Argument>=0)
                throw new InvalidDataException("条件写入或只转发参数的函数判断错误");
        });
        test("FVP 改名、乱序名称池、有填充的目录和五种 HZC 的全部帧",()=>{
            string g=Path.Combine(root,"另一个发行版");Directory.CreateDirectory(g);
            File.WriteAllBytes(Path.Combine(g,"renamed.bin"),Pack(["a","b","c","d","e"],Enumerable.Range(0,5).Select(Image).ToArray()));
            var c=new GameScanner().Scan(g).Candidates.Single(x=>x.EngineId=="fvp");
            var p=new ExtractionService().Extract(c,Path.Combine(root,"FVP改名结果"));
            if(p.Assets.Count!=5 || p.Assets.Any(a=>a.Category!="其他图像" || a.HgFrames?.Count!=2 || a.HgFrames.Any(f=>!File.Exists(Path.Combine(p.Root,f.Path)))))throw new InvalidDataException("重命名封包或多帧恢复错误");
            var frame=p.Assets[2].HgFrames![1];string path=Path.Combine(p.Root,frame.Path);File.Delete(path);
            ProjectOrganizer.Run(p);
            if(!File.Exists(path)||SafeFiles.HashFile(path)!=frame.Sha256)throw new InvalidDataException("无法恢复缺失的 PNG 帧");
        });
        test("FVP 路径越界和损坏条目不可取得读取资格",()=>{
            foreach(string bad in new[]{"traversal","overrun"}){
                string g=Path.Combine(root,"FVP拒绝"+bad);Directory.CreateDirectory(g);
                byte[] raw=Pack([bad=="traversal"?"../e":"e"],[Image(0)]);
                if(bad=="overrun")BitConverter.GetBytes(int.MaxValue).CopyTo(raw,16);
                File.WriteAllBytes(Path.Combine(g,"memory.bin"),raw);
                if(new GameScanner().Scan(g).Candidates.Any(c=>c.EngineId=="fvp"&&c.CanExtract))throw new InvalidDataException("错误识别");
            }
        });
        test("FVP 坏图保留原件并继续导出同包下一项",()=>{
            string g=Path.Combine(root,"部分图像");Directory.CreateDirectory(g);
            var img=Image(0);img[4]++;File.WriteAllBytes(Path.Combine(g,"items.bin"),Pack(["broken","ok"],[img,Image(1)]));
            var c=new GameScanner().Scan(g).Candidates.Single(x=>x.EngineId=="fvp");var p=new ExtractionService().Extract(c,Path.Combine(root,"部分图像结果"));
            if(p.Assets.Count!=2 || p.Assets[0].Error.Length==0 || p.Assets[1].HgFrames?.Count!=2)throw new InvalidDataException("逐项状态错误");
        });
    }
}