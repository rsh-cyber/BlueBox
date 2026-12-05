using System.IO;
using System.Text;
using BlueBox.Core;

internal static class RpaTests
{
    // Standalone fixtures from Python's pickle.dumps / zlib.compress, independent of this reader.
    private const string V2="UlBBLTIuMCAwMDAwMDAwMDAwMDAwMDMwCk1hZGUgd2l0aCBSZW4nUHkuQUJDREVGeJxrYKotZNCI4GVgYCguSExO1X+yr1uvpKKkkDG2kEnDW8ubqa2Q2VsPRLGkRnCBlKUm5+el6KUklhSyxhayeeuA5NgTS/UAPD0VlQ==";
    private const string V3P4="UlBBLTMuMCAwMDAwMDAwMDAwMDAwMDM5IDQyNDI0MjQyCk1hZGUgd2l0aCBSZW4nUHkuQUJDREVGeJxrYJkaxQABtVM0eniLCxKTU/Wf7OvWK6komRI7RcOr0MnJycsBSDgzLpzSPsWrFM5nLihKBYqk9nAVpybn56XopSSCtHiVw1UwAKUTS/UAm8Uijw==";
    private const string V3P5="UlBBLTMuMCAwMDAwMDAwMDAwMDAwMDM5IDQyNDI0MjQyCk1hZGUgd2l0aCBSZW4nUHkuQUJDREVGeJxrYJ0axQABtVM0eniLCxKTU/Wf7OvWK6komRI7RcOr0MnJycsBSDgzLpzSPsWrFM5nLihKBYqk9nAVpybn56XopSSCtHiVw1UwAKUTS/UAnCkikA==";
    internal static void Run(string root,Action<string,Action> test)
    {
        test("Ren'Py RPA 2/3 可通过常规入口展开含 Unicode 路径、多段和前缀的 Python 标准目录",()=>{
            int i=0;
            foreach(string fixture in new[]{V2,V3P4,V3P5}){
                string folder=Path.Combine(root,"RPA协议"+(++i));Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder,"archive.any"),Convert.FromBase64String(fixture));
                var c=new GameScanner().Scan(folder).Candidates.Single(s=>s.EngineId=="renpy");
                if(!c.CanExtract)throw new Exception("未装载 RPA 模块。");
                var project=new ExtractionService().Extract(c,Path.Combine(root,"RPA结果"+i));
                var entry=project.Assets.Single(a=>a.Name=="space/例.txt");
                var plain=i==1?"ABEF"u8.ToArray():new byte[]{161,65,66,112,114,101,69,70};
                if(!File.ReadAllBytes(entry.RawPath).SequenceEqual(plain) || File.ReadAllText(project.Assets.Single(a=>a.Name=="second.dat").RawPath)!="CD")
                    throw new Exception("字节、分段或前缀不匹配。");
            }
        });
        test("Ren'Py 路径穿越、越界分段和超出数据白名单的指令保留识别、关闭提取",()=>{
            int i=0;
            foreach(string fixture in new[]{
                "UlBBLTIuMCAwMDAwMDAwMDAwMDAwMDE5Cnica2CZKsUAAbVTerj09PSTElP0UhJLpsRO8Zb0ZmibklisBwClmApE",
                "UlBBLTIuMCAwMDAwMDAwMDAwMDAwMDE5Cnica2CZKsUAAbVTetiTElP0UhJLpsRO8bJ34mfwZmybklisBwCsCQot",
                "UlBBLTIuMCAwMDAwMDAwMDAwMDAwMDE5Cnica2CZqsAAAbVTejjLi/Lz0vVSEkumxE7xlnS3vwCRapuSWKwHAPYZC88="
            }){
                string folder=Path.Combine(root,"RPA无效目录"+(++i));Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder,"broken.rpa"),Convert.FromBase64String(fixture));
                var c=new GameScanner().Scan(folder).Candidates.Single(s=>s.EngineId=="renpy");
                if(c.CanExtract || c.Warnings.Count==0)throw new Exception("无效 RPA 目录误判为可用。");
            }
        });
    }
}