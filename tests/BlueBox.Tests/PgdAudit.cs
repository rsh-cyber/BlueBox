using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class PgdAudit
{
    public static int Run(string projectFolder, string referenceFolder, string reportFolder, int maximum)
    {
        Directory.CreateDirectory(reportFolder); var project = ProjectRepository.Open(projectFolder);
        var images = new PgdImageSet(project);
        var pgds = project.Assets.Where(a => a.Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase)).ToList();
        if (maximum > 0) pgds = pgds.Where(a => a.Package == "mask.pac" || a.Package == "system.pac" || a.Package == "st.pac" || a.Package == "ev.pac")
            .GroupBy(a => a.Package).SelectMany(g => g.Take(Math.Max(1,maximum/4))).ToList();
        int done = 0, failed = 0; var variants = new Dictionary<string,int>();
        using var log = new StreamWriter(Path.Combine(reportFolder,"逐像素验证.jsonl"));
        foreach (var asset in pgds)
        {
            object result;
            try
            {
                var raster = images.Decode(asset);
                var referencePath = Path.Combine(referenceFolder,"封包",asset.Package,"images",asset.Name+".png");
                var bitmap = ImageTools.Load(referencePath);
                var rgba = new FormatConvertedBitmap(bitmap,PixelFormats.Bgra32,null,0);
                var pixels = new byte[checked(rgba.PixelWidth*rgba.PixelHeight*4)]; rgba.CopyPixels(pixels,rgba.PixelWidth*4,0);
                if (raster.Width != rgba.PixelWidth || raster.Height != rgba.PixelHeight) throw new Exception("尺寸不同");
                var different = 0; var alphaDiff = 0; var first = -1;
                for(var i=0;i<pixels.Length;i++) if(pixels[i]!=raster.Bgra[i]) { different++; if((i&3)==3) alphaDiff++; if(first<0)first=i; }
                if(different>0) throw new Exception("像素不同 "+different+" alpha="+alphaDiff+" first="+first+" actual="+raster.Bgra[first]+" reference="+pixels[first]);
                variants.TryGetValue(raster.Variant,out var count); variants[raster.Variant]=count+1;
                result=new { asset.Id,passed=true,raster.Width,raster.Height,raster.Variant,pixelSha256=Convert.ToHexString(SHA256.HashData(pixels)) };
            }
            catch(Exception ex) { failed++; result=new {asset.Id,passed=false,error=ex.Message}; if(failed<=12)Console.WriteLine("FAIL "+asset.Id+" "+ex.Message); }
            log.WriteLine(JsonSerializer.Serialize(result,DataJson.LineOptions)); log.Flush(); done++;
            if(done%100==0)Console.WriteLine("PGD audit "+done+"/"+pgds.Count+" failed="+failed);
        }
        DataJson.Save(Path.Combine(reportFolder,"验证摘要.json"),new {total=pgds.Count,passed=done-failed,failed,variants});
        Console.WriteLine("PGD total="+done+" passed="+(done-failed)+" failed="+failed);
        return failed==0?0:1;
    }
}
