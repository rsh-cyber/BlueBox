using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicBTransportTests
{
    public static void Run(string root, Action<string,Action> test)
    {
        var dir=Directory.CreateDirectory(Path.Combine(root,"b-transport")).FullName;
        test("Topic B WPF recheck exposes separate continuation, failed-package and path review actions", () =>
        {
            var window = new BlueBox.Desktop.MainWindow(true, Path.Combine(dir,"settings-ui.json"))
                { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                var button = (System.Windows.Controls.Button)window.FindName("RecheckButton");
                var actions = button.ContextMenu?.Items.OfType<System.Windows.Controls.MenuItem>()
                    .Select(m => m.Tag?.ToString()).ToArray() ?? [];
                Require(actions.Contains("resume") && actions.Contains("retry-failed") && actions.Contains("repair"),
                    "Desktop has no safe choice between retry and path review.");
            }
            finally { window.Close(); }
        });
        string Source(string name)
        {
            var game=Directory.CreateDirectory(Path.Combine(dir,name)).FullName;
            TopicBPathsTests.WriteBsa(Path.Combine(game, "Voice01.bsa"),">00002","a.webp","b.webp","<");
            return game;
        }
        test("Topic B CLI and MCP skip full BSA, preserve all file timestamps, allow missing registration", () =>
        {
            var game=Source("source");
            string output=Path.Combine(dir,"project"), settings=Path.Combine(dir,"library.json");
            var first=Invoke("extract",game,"--output",output,"--no-semantic","--quiet");
            Expect(first,0,"extract");
            var times=Directory.GetFiles(output,"*",SearchOption.AllDirectories).ToDictionary(x=>x,File.GetLastWriteTimeUtc);
            var skip=Invoke("extract",game,"--output",output,"--no-semantic","--skip-existing","--register","--settings-path",settings,"--quiet");
            Expect(skip,0,"extract");
            Require(skip.Data.GetProperty("action").GetString()=="skipped" &&
                skip.Data.GetProperty("execution").GetProperty("reusedAssets").GetInt32()>=2 &&
                skip.Data.GetProperty("registrationStatus").GetProperty("registered").GetBoolean() &&
                File.Exists(settings),"Skipping failed to repair registration.");
            using var client=new Task031McpClient(dir);
            client.Initialize();
            var resumed=client.Call("bluebox_extract", new { sourceRoot=game,output,noSemantic=true,resume=true });
            Require(resumed.GetProperty("data").GetProperty("action").GetString()=="skipped" &&
                Directory.GetFiles(output,"*",SearchOption.AllDirectories).Length==times.Count &&
                times.All(pair=>File.GetLastWriteTimeUtc(pair.Key)==pair.Value),"Rewrote a verified project.");
        });
        test("Topic B mutually exclusive extraction modes cannot write, retry requires previous work", () =>
        {
            var game=Source("invalid");
            var output=Path.Combine(dir,"invalid-output");
            Expect(Invoke("extract",game,"--output",output,"--resume","--skip-existing","--quiet"),1);
            Expect(Invoke("extract",game,"--output",output,"--retry-failed","--quiet"),1);
            Require(!Directory.Exists(output), "Invalid operation wrote to disk.");
        });
        test("Topic B failed or unclassified projects cannot be silently skipped", () =>
        {
            var game=Source("partial");
            File.WriteAllText(Path.Combine(game,"other.dat"),"unknown");
            string output=Path.Combine(dir,"partial-out"),settings=Path.Combine(dir,"skip-settings.json");
            var first=Invoke("extract",game,"--output",output,"--no-semantic","--quiet");
            Expect(first,2);
            var skip=Invoke("extract",game,"--output",output,"--no-semantic","--skip-existing","--register","--settings-path",settings,"--quiet");
            Expect(skip,2);
            Require(skip.Data.GetProperty("action").GetString()=="needs-resume" && !File.Exists(settings),"A gap was registered as complete.");
            var retry=Invoke("extract",game,"--output",output,"--no-semantic","--retry-failed","--quiet");
            Expect(retry,2);
            Require(retry.Data.GetProperty("action").GetString()=="no-retryable","Blindly retried unknown inputs.");
        });
    }
}
