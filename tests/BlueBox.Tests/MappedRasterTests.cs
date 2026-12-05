using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class MappedRasterTests
{
    private static byte[] Fixture(string value){
        using var input=new MemoryStream(Convert.FromBase64String(value));
        using var zip=new ZLibStream(input,CompressionMode.Decompress);
        using var output=new MemoryStream();zip.CopyTo(output);return output.ToArray();
    }
    internal static void Run(string root,Action<string,Action> test){
        test("变换 TLG 还原双区段与结构字节，拒绝任意修改像素凑校验",()=>{
            string folder=Path.Combine(root,"变换立绘");Directory.CreateDirectory(folder);
            string pack=Path.Combine(folder,"fgimage.xp3");
            File.WriteAllBytes(pack,Fixture("eJzt1rtKA1EQBuBfsDFgo52kSOklJptsjIlGg421ldgum90Y2KyS+ABiY5E3sFACeQJrCy9gEJuY4zXGWAi+gKUIjrpRAyn+xkLIB8M5M3PY08zCWVnSB30B30gp27c7gE/be+XntydV3q+c1apKqVcvDhpKnb/UFKfOuGDUGDeMa8YV45Jxz2gw7hi3jEdGi/HAaDJOGMeMI8Yho8o47a7+8ZP05v/fzb/WFmFEGTojyJhkhBhhxihjjDHe3Zw/nUrNM9KMBCPJmGHMMmKMKUacMc3QGL35//v57zTRHVpfTzIs5hxrx9vnXHttGd82S967rb0GEIGNDBKwkJSdDQ0mYlI1JY9KbkrXlq6BuERU+pqcNqFL3ZJa0crm/T83YBidN7RXI+MU+r3egtvcWnVtN/grH0IR6ygghw35bhFhCQN5qTmSh6TqICtn3wEfkyIl"));
            var scan=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="kirikiri");
            var p=new ExtractionService().Extract(scan,Path.Combine(root,"立绘校验结果"));
            var a=p.Assets.Single();
            if(SafeFiles.HashFile(a.RawPath)!="D9FA56AFB83B72CB6B19E8EFF7D1DBF631819CF1F8D825BAC8660E1554459830" || a.Width!=20 || a.Height!=40 || !File.Exists(a.PreviewPath))
                throw new Exception("TLG 原图或 PNG 导出与独立向量不符。");
            File.WriteAllBytes(pack,Fixture("eJzt1rtKA1EQBuBfsDFgo52kSOklJpuLMdFosLG2Etuw2V0Dm1USH0BsLNJaWSiCT2Bt4QUMdjHHa4wRFHwBSxEc4kaNbPE3FkI+GM6ZmcOeZhbO0kKs3xfwDZWtnp0+tGzubr28P6u9g/3zakUp9ebGYV2p2mtVeXr6XagxLhhVxg3jmnHFuGTcM+qMO8Yt45HRZDwwGoxTxgnjmHHEqDDOvLV+ku78/7v519oijCgjxggyxhkhRpgxzBhhjHqb8WfS6VlGhpFkpBhTjGlGnDHBSDAmGRqjO/9/P/+dxryh+fkkw3zeNrbdfd4xVxbxZb3svtvaawARmMghCQMp2ZnQoCMuVV3yqOS6dE3pZpGQiEpfk9M6YlI3pFYyrIL/+wYMovOG9prN2cVetzfnNDaWHdMJ/sgHUMIqishjTb5bQlgii4LUbMlDUrVhydkPedAiLg=="));
            if(Xp3Archive.Inspect(pack,0).VerifiedContent!=0)
                throw new Exception("合法画面内任意像素被改后仍冒充通过校验。");
        });
    }
}
