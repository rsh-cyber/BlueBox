using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class KagTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("KAG 明文和三种 TextStream 输出同一正文并按脚本关联语音", () => {
            var folder=Path.Combine(root,"KAG文本");
            Directory.CreateDirectory(folder);
            var project=new ProjectSession{Root=folder,Document=new(){Engine="Kirikiri / XP3"}};
            void Add(string name, string kind, byte[] bytes){
                string path=SafeFiles.Child(folder,name);
                var hash=SafeFiles.WriteNew(path,bytes);
                project.Assets.Add(new(){Id="data/"+name,Package="data.xp3",Name=name,Kind=kind,RawPath=path,Sha256=hash});
            }
            Add("voice/123.ogg","audio",[1]);
            Add("macro.ks","script","[macro name=voice][playse storage=%file][endmacro]"u8.ToArray());
            string line="[speaker name=春][voice file=123]\n朝です。[pl]\n[voice file=missing]昼です。[pl]\n[iscript]\nvar noise = 1;\n[endscript]";
            var plain=Encoding.Unicode.GetBytes(line);
            Add("utf8.ks","script",Encoding.UTF8.GetBytes(line));
            Add("sjis.ks","script",DataJson.Japanese.GetBytes(line));
            foreach(byte mode in new byte[]{0,1,2}){
                using var output=new MemoryStream();using var writer=new BinaryWriter(output);
                writer.Write(new byte[]{254,254,mode,255,254});
                if(mode==2){
                    using var compressed=new MemoryStream();
                    using(var zip=new ZLibStream(compressed,CompressionLevel.Fastest,true))zip.Write(plain);
                    writer.Write(compressed.Length);writer.Write((long)plain.Length);writer.Write(compressed.ToArray());
                }else foreach(char c in line){
                    int encoded=mode==0?(c<32?c:c^(((c&254)<<8)|1)):((c&0x5555)<<1)|((c&0xaaaa)>>1);
                    writer.Write((ushort)encoded);
                }
                Add("mode"+mode+".ks","script",output.ToArray());
            }
            Add("edited.ks","script",Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("章节正文\u007f。[pl]\n")).ToArray());
            Add("binary.ks","script",Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("x\u007f\u0001y")).ToArray());
            var report=ProjectTextService.Run(project);
            if(report.ParsedScripts!=7 || report.FailedScripts!=1 || !project.Lines.Any(l=>l.Original=="章节正文。") || report.DisplayFragments!=11 || report.VoiceBindings!=5 ||
                project.Lines.Count(l=>l.Speaker=="春" && l.Original=="朝です。" && l.VoicePaths.Single().EndsWith("123.ogg"))!=5 ||
                project.Lines.Count(l=>l.Original=="昼です。" && l.VoiceStatus=="missing-reference")!=5)
                throw new Exception("脚本文本、角色或语音对应异常。");
        });
    }
}