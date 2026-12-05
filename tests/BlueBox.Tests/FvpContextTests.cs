using System.IO;
using System.Text;
using BlueBox.Core;

internal static class FvpContextTests
{
    internal static void Run(string root,Action<string,Action> test){
        test("FVP 数据层按启动约定选择，陈旧的文件、不同 HCB 和重名表不能确认为活动译本",()=>{
            var dir=Path.Combine(root,"一个不同名字的游戏");Directory.CreateDirectory(dir);Directory.CreateDirectory(Path.Combine(dir,"overlay"));
            string Make(string name,string value){var f=Path.Combine(dir,name);File.WriteAllText(f,value);return SafeFiles.HashFile(f);}
            var contract=new FvpPatchContext.Contract("translate.exe",Make("translate.exe","entry"),"engine.exe",Make("engine.exe","host"),
                "localizer.dll",Make("localizer.dll","module"),"story.hcb","overlay/words.dat");
            var script=new AssetRecord{Package="story.hcb",Sha256=Make("story.hcb","story")};
            var active=new AssetRecord{Package="overlay/words.dat",Sha256=Make("overlay/words.dat","active")};
            var backup=new AssetRecord{Package="words.dat",Sha256=Make("words.dat","alternate")};
            FvpPatchContext.Selection? Resolve()=>FvpPatchContext.Resolve(dir,script,[active,backup],[contract]);
            if(Resolve()?.Source!=active.Package)throw new Exception("不应按目录深度排序");
            Make("overlay/words.dat","changed");if(Resolve()!=null)throw new Exception("旧副本不能证明当前加载结果");
            Make("overlay/words.dat","active");script.Package="other.hcb";Make(script.Package,"story");
            if(Resolve()!=null)throw new Exception("忽略了主程序的脚本入口");
            script.Package="story.hcb";Make("localizer.dll","other");if(Resolve()!=null)throw new Exception("未核验的模块误判");
        });
        test("HCB 跨调用传播须核对写入、显示边界及线程入口",()=>{
            static FvpCueTrace.Result? Trace(int mode){
                using var output=new MemoryStream();using var w=new BinaryWriter(output);
                w.Write(0);
                int Fn(int argc){int at=(int)output.Position;w.Write(new byte[]{1,(byte)argc,0});return at;}
                int setter=Fn(1);w.Write(new byte[]{16,254,21,55,0,4});
                int effect=Fn(0);
                if(mode==1)w.Write(new byte[]{12,3,21,55,0});
                if(mode==2)w.Write(new byte[]{3,0,0});
                if(mode==4)w.Write(new byte[]{3,1,0});
                w.Write((byte)4);int scene=Fn(0);
                w.Write((byte)10);w.Write(123456);w.Write((byte)2);w.Write(setter);w.Write((byte)2);w.Write(effect);
                int text=(int)output.Position;w.Write(new byte[]{14,2,65,0,4});
                if(mode==5){w.Write((byte)6);w.Write(text);}
                int end=(int)output.Position;w.Write(scene);w.Write(new byte[7]);w.Write((ushort)2);
                foreach(var n in new[]{"HistorySet","ThreadStart"}){var data=Encoding.ASCII.GetBytes(n+"\0");w.Write((byte)2);w.Write((byte)data.Length);w.Write(data);}
                byte[] data2=output.ToArray();BitConverter.GetBytes(end).CopyTo(data2,0);var vm=new FvpCode(data2,default);
                return new FvpCueTrace(vm,mode==3?[effect]:[]).Before(vm.Positions[text],scene,55);
            }
            if(Trace(0) is not {Number:123456,Confirmed:true,Intervening:1} || Trace(1)!=null ||
               Trace(2) is not {Confirmed:false} || Trace(3)!=null || Trace(4) is {Confirmed:true} || Trace(5)!=null)throw new Exception("语音状态跨过了未核实的边界");
        });
    }
}