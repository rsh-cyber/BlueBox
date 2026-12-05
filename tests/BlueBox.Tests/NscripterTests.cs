using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class NscripterTests
{
    internal sealed record Item(string Name,byte Method,byte[] Payload,int Original);
    private static void BigInt(Stream s,int n)
    {
        Span<byte> b=stackalloc byte[4];BinaryPrimitives.WriteInt32BigEndian(b,n);s.Write(b);
    }
    internal static void Build(string path,params Item[] items)
    {
        string extension=Path.GetExtension(path);
        using var directory=new MemoryStream();
        using var file=File.Create(path);
        int offset=0;
        foreach(var item in items)
        {
            if(extension==".ns2")directory.WriteByte(34);
            directory.Write(Encoding.ASCII.GetBytes(item.Name));
            if(extension==".ns2"){
                directory.WriteByte(34);directory.Write(BitConverter.GetBytes(item.Payload.Length));
            }else{
                directory.WriteByte(0);
                if(extension==".nsa")directory.WriteByte(item.Method);
                BigInt(directory,offset);BigInt(directory,item.Payload.Length);
                if(extension==".nsa")BigInt(directory,item.Original);
            }
            offset+=item.Payload.Length;
        }
        if(extension==".ns2"){
            directory.WriteByte(0x65);file.Write(BitConverter.GetBytes(4+(int)directory.Length));
        }else{
            file.WriteByte((byte)(items.Length>>8));file.WriteByte((byte)items.Length);
            BigInt(file,6+(int)directory.Length);
        }
        directory.Position=0;directory.CopyTo(file);
        foreach(var item in items)file.Write(item.Payload);
    }
    internal static void Run(string root,Action<string,Action> test)
    {
        test("NScripter 三种明文目录、LZSS 重叠复制与 SPB 三色通道蛇形行",()=>{
            string game=Path.Combine(root,"NScripter样本");Directory.CreateDirectory(game);
            Build(Path.Combine(game,"old.sar"),new Item("scenario/start.txt",0,"SAR"u8.ToArray(),3));
            Build(Path.Combine(game,"arc.nsa"),new Item("line.txt",2,Convert.FromHexString("A0D09DE8"),8),
                new Item("portrait.spb",1,Convert.FromHexString("000200030AC16181A1C053DE00F000"),78),
                new Item("extra.nbz",4,[0,0,0,3,66,90,104],3));
            Build(Path.Combine(game,"00.ns2"),new Item("voice/take.ogg",0,"OggS"u8.ToArray(),4));
            var candidate=new GameScanner().Scan(game).Candidates.Single(c=>c.EngineId=="nscripter");
            if(!candidate.CanExtract||candidate.Warnings.All(w=>!w.Contains("NBZ")))throw new Exception("混合目录支持范围错误。");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"NScripter结果"));
            if(project.Assets.Count!=4)throw new Exception("SAR、NSA 或 NS2 条目数不符。");
            byte[] Bytes(string name)=>File.ReadAllBytes(project.Assets.Single(a=>a.Name==name).RawPath);
            if(!Bytes("line.txt").SequenceEqual("ABABABAB"u8.ToArray())||
               !Bytes("scenario/start.txt").SequenceEqual("SAR"u8.ToArray())||
               !Bytes("voice/take.ogg").SequenceEqual("OggS"u8.ToArray()))throw new Exception("原文或 LZSS 内容不符。");
            byte[] bmp=Bytes("portrait.spb.bmp");
            var pixels=Convert.FromHexString("0E161E0E161E00000D161E0C171E00000A141E0B151E0000");
            if(bmp.Length!=78||bmp[0]!=66||bmp[1]!=77||!bmp.AsSpan(54).SequenceEqual(pixels))throw new Exception("SPB 像素或填充有误。");
        });
        test("NScripter 假目录、越界、路径穿越与无效压缩条目",()=>{
            string game=Path.Combine(root,"NScripter边界");Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game,"fake.ns2"),[4,0,0,0,0]);
            Build(Path.Combine(game,"unsafe.sar"),new Item("../escape",0,[1],1));
            Build(Path.Combine(game,"bad.nsa"),new Item("sample",2,[255],3),new Item("valid",0,[9],1));
            var candidate=new GameScanner().Scan(game).Candidates.Single(c=>c.EngineId=="nscripter");
            if(candidate.Packages.Count!=1)throw new Exception("非法目录被接受。");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"NScripter边界结果"));
            if(project.Assets.Count!=1||project.Assets[0].Name!="valid"||!project.Document.Notes.Any(n=>n.Contains("截断")))throw new Exception("损坏条目未隔离。");
        });
    }
}
