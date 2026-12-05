using System.IO;
using BlueBox.Core;

internal static class RgssTests
{
    internal static void Run(string root,Action<string,Action> test)
    {
        test("RGSSAD 1/3 自动载入、独立目录密钥与非对齐文件长度",()=>{
            string[] samples=["5247535341440001f5caaddeb4c39987ea89ecf077ff73cb3efd8aa548edb283b4b7ecccc2ccca54594ecda008a8b0272e39ef9127e4b4a89b25c5f99f75db669125","524753534144000363000000320300007b0300003213043d750300003f766469112c612e1c6a6e2f030000770300002f13043d6f0300003a6274615170636510662e72066761741f7e0300004cef0543120a2761e33a0830f18a"];
            for(int i=0;i<samples.Length;i++){
                string folder=Path.Combine(root,"RGSS输入"+i);
                Directory.CreateDirectory(folder);
                byte[] bytes=Convert.FromHexString(samples[i]);
                string pack=Path.Combine(folder,"renamed.bin");File.WriteAllBytes(pack,bytes);
                var c=new GameScanner().Scan(folder).Candidates.Single(s=>s.EngineId=="rgss");
                if(!c.CanExtract || c.EstimatedEntries!=2)throw new Exception("目录验证失败");
                var project=new ExtractionService().Extract(c,Path.Combine(root,"RGSS输出"+i));
                if(!File.ReadAllBytes(project.Assets.Single(a=>a.Name=="Audio/a.bin").RawPath).SequenceEqual(new byte[]{0,255,1,126,5}) ||
                   !File.ReadAllBytes(project.Assets.Single(a=>a.Name=="Data/scene.rxdata").RawPath).SequenceEqual(new byte[]{91,55,101,222,0,122,44,90,19}))
                    throw new Exception("载荷与固定向量不符");
                File.WriteAllBytes(pack,bytes[..^1]);
                if(new GameScanner().Scan(folder).Candidates.Single(s=>s.EngineId=="rgss").CanExtract)
                    throw new Exception("截断目录被标为可提取");
            }
        });
    }
}
