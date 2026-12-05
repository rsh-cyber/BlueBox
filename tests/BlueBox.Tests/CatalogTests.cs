using System.IO;
using BlueBox.Core;

internal static class CatalogTests
{
    internal static void Run(string root,Action<string,Action> test)
    {
        test("通用签名命中显示格式清单候选并保留试提取",()=>{
            string folder=Path.Combine(root,"未知归档签名");Directory.CreateDirectory(folder);
            var bytes=new byte[64];"IRIS"u8.CopyTo(bytes);File.WriteAllBytes(Path.Combine(folder,"samples.bin"),bytes);
            var item=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="unknown");
            if(item.CanExtract || !item.CanTrial || !item.Formats.Any(f=>f.Name.Contains("DAT/IRIS")))
                throw new Exception("签名线索被丢失或标成已经支持。");
        });
        test("运行时登记的 TCD2 副签名参加自动检索",()=>{
            string folder=Path.Combine(root,"TCD副签名");Directory.CreateDirectory(folder);
            var bytes=new byte[96];"TCD2"u8.CopyTo(bytes);File.WriteAllBytes(Path.Combine(folder,"samples.bin"),bytes);
            var item=new GameScanner().Scan(folder).Candidates.Single(c=>c.EngineId=="unknown");
            if(item.CanExtract || !item.CanTrial || !item.Formats.Any(f=>f.Name.Contains("TCD")))
                throw new Exception("副签名应触发 TCD 候选并保留试读状态。");
        });
    }
}
