using BlueBox.Core;
using System.IO;

internal static class BatchRun
{
    // The plan contains reader identifiers only. All IO and validation use the normal product entry points.
    internal static int Run(string[] args)
    {
        if(args[1]=="--review")
        {
            var project=ProjectRepository.Open(args[2]);
            var checks=args[3]=="-"?null:DataJson.Load<Dictionary<string,string>>(args[3]);
            ProjectOrganizer.Run(project,reviewChecks:checks);
            return 0;
        }
        string input=Path.GetFullPath(args[1]), output=Path.GetFullPath(args[2]);
        Directory.CreateDirectory(output);
        var plan=args.Length>3 && args[3]!="-" ? DataJson.Load<Dictionary<string,string>>(args[3]) : null;
        string? Select(string path, byte[] _) => plan?.GetValueOrDefault(Path.GetRelativePath(input,path).Replace('\\','/'));
        var scan=new GameScanner(plan==null?null:Select).Scan(input);
        DataJson.Save(Path.Combine(output,"scan.json"),scan);
        if(args.Length>4 && args[4]=="scan")return 0;
        var results=new List<object>();
        foreach(var c in scan.Candidates.Where(c=>c.CanExtract))
        {
            var project=BlueBox.Desktop.ProjectWorkflow.ExtractAsync(c,Path.Combine(output,$"project-{results.Count:D2}"),organize:!args.Contains("stage")).GetAwaiter().GetResult();
            results.Add(new { c.EngineId, project.Root, project.Document.Status, assets=project.Assets.Count,
                lines=project.Lines.Count, pairs=project.Lines.Sum(l=>l.VoicePaths.Count) });
        }
        DataJson.Save(Path.Combine(output,"runs.json"),results);return 0;
    }
}
