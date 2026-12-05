using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static class ReaderPayloadSamples
{
    internal static int CaptureOpus(string archive,string folder)
    {
        archive=Path.GetFullPath(archive);
        folder=Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        var notes=new List<string>();
        foreach(var row in Xp3Archive.Read(archive,0,notes,CancellationToken.None)){
            if(row.Length is <=0 or >1024*1024)continue;
            byte[] data;
            if(row.Decoded!=null)data=row.Decoded;
            else {
                using var input=File.OpenRead(archive);
                input.Position=row.Offset;
                data=new byte[(int)row.Length];
                input.ReadExactly(data);
            }
            if(!BurikoArchive.OpusPages(data,CancellationToken.None))continue;
            string leaf=Path.ChangeExtension(Path.GetFileName(row.Name),".opus");
            var path=SafeFiles.Child(folder,leaf);
            SafeFiles.WriteNew(path,data);
            DataJson.Save(SafeFiles.Child(folder,"来源.json"),new{
                archive,row.Name,row.Offset,row.Length,row.Decoder,payload=Path.GetFileName(path),size=data.Length,
                sha256=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()
            });
            return 0;
        }
        Console.Error.WriteLine("No decoded Ogg Opus resource in XP3.");
        return 2;
    }
}
