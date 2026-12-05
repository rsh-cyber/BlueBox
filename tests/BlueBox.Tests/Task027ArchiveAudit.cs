using System.Diagnostics;
using System.IO;
using BlueBox.Core;

internal static class Task027ArchiveAudit
{
    internal static int Run(string source,string output)
    {
        var watch=Stopwatch.StartNew();
        var packages=new SortedDictionary<string,Xp3Archive.DirectoryInventory>(StringComparer.OrdinalIgnoreCase);
        var errors=new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(string archive in Directory.EnumerateFiles(source,"*.xp3",SearchOption.TopDirectoryOnly))
        {
            string name=Path.GetFileName(archive);
            try{packages.Add(name,Xp3Archive.InspectDirectory(archive));}
            catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {errors[name]=ex.Message;}
        }
        var totals=packages.Values.SelectMany(row=>row.ByExtension)
            .GroupBy(row=>row.Key,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.Sum(row=>row.Value));
        var protectedTotals=packages.Values.SelectMany(row=>row.ProtectedByExtension)
            .GroupBy(row=>row.Key,StringComparer.Ordinal).ToDictionary(group=>group.Key,group=>group.Sum(row=>row.Value));
        DataJson.Save(output,new{source,scope="XP3 directory metadata",seconds=watch.Elapsed.TotalSeconds,
            archives=packages.Count,entries=packages.Values.Sum(row=>row.Entries),bytes=packages.Values.Sum(row=>row.Bytes),
            rejected=packages.Values.Sum(row=>row.Rejected),placeholders=packages.Values.Sum(row=>row.Placeholders),
            mapped=packages.Values.Sum(row=>row.Mapped),totals,protectedTotals,packages,errors,
            tested=SafeFiles.HashFile(typeof(Xp3Archive).Assembly.Location)});
        return packages.Count>0 && errors.Count==0?0:1;
    }
}
