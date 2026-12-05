namespace BlueBox.Core;

// Each contract identifies tested binaries and their relative file-open convention.
// A directory name or a translation table's timestamp carries no precedence on its own.
internal static class FvpPatchContext
{
    internal sealed record Contract(string Entry,string EntryHash,string Host,string HostHash,string Loader,string LoaderHash,string Script,string Table);
    private static readonly Contract[] Supported=[
        new("SakuraChs.exe","BD9F58277A8E3E11C41B13A5BFA2F6510AD8C54E9EB01B237F8D209FD644DD1F",
            "Sakura.exe","C046246F00C35E1F9685C0ECA8D89A1B98EAD53A26AF7E61F3A6B2F9452F2645",
            "filter.dll","8AB7FB019B749A272D13DE42375F819BB0CBD0D721EA1355F911147A87142441","Sakura.hcb","patch.dat")];
    internal sealed record Selection(string Source,string Context,string Loader);
    internal static Selection? Resolve(string root,AssetRecord script,IReadOnlyList<AssetRecord> tables,IEnumerable<Contract>? contracts=null){
        if(string.IsNullOrEmpty(root)||!Path.IsPathFullyQualified(root))return null;
        try{
            var scriptPath=SafeFiles.Child(root,script.Package);ProjectOrganizer.CheckPath(root,scriptPath);
            string cwd=Path.GetDirectoryName(scriptPath)!;
            var matches=new List<Selection>();
            bool Same(string path,string hash){
                ProjectOrganizer.CheckPath(root,path);return File.Exists(path) && new FileInfo(path).Length<=64*1024*1024 &&
                    SafeFiles.HashFile(path).Equals(hash,StringComparison.OrdinalIgnoreCase);
            }
            foreach(var c in contracts??Supported){
                if(!scriptPath.Equals(SafeFiles.Child(cwd,c.Script),StringComparison.OrdinalIgnoreCase))continue;
                string open=SafeFiles.Child(cwd,c.Table);
                var layer=tables.Where(a=>SafeFiles.Child(root,a.Package).Equals(open,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(layer.Length!=1 || !Same(SafeFiles.Child(cwd,c.Entry),c.EntryHash) || !Same(SafeFiles.Child(cwd,c.Loader),c.LoaderHash) ||
                   !Same(SafeFiles.Child(cwd,c.Host),c.HostHash) || !Same(scriptPath,script.Sha256) || !Same(open,layer[0].Sha256))continue;
                matches.Add(new(layer[0].Package,$"从安装目录运行 {c.Entry} 时",c.Loader));
            }
            return matches.Count==1?matches[0]:null;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException){return null;}
    }
}