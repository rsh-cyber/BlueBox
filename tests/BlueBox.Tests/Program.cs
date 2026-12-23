using System.IO;
using System.IO.Compression;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;
using BlueBox.Tests;

internal static class Program
{
    private static void InitializeWpfFixtures()
    {
        // The fixture owns its windows. Release smoke covers the executable's startup and single-instance guard.
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("/BlueBox;component/Theme.xaml", UriKind.Relative)
        });
    }

    private sealed class ImmediateProgress(Action<WorkProgress> action) : IProgress<WorkProgress>
    { public void Report(WorkProgress value) => action(value); }
    private static readonly List<object> Results = [];
    private static string Root = "";
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static string? blockedDependency;
    private static int blockedCount;

    private static void Test(string name, Action action)
    {
        // A running test host may lose its backing file. Record the first incident once,
        // before fixtures try to copy it or launch another test process.
        if (name.Split(' ', 2)[0] is "TASK-025" or "TASK-030" or "TASK-036" or "TASK-038" or "TASK-042" or "TASK-043")
        {
            if (blockedDependency == null)
            {
                try
                {
                    using var stream = File.OpenRead(typeof(Program).Assembly.Location);
                    if (stream.Length == 0) throw new IOException("测试程序集为空。");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    blockedDependency = error.Message;
                    Console.WriteLine("BLOCKED 测试环境受阻，无法读取测试程序集。" + blockedDependency);
                }
            }
            if (blockedDependency != null)
            {
                blockedCount++;
                Results.Add(new { name, passed = false, blocked = true, error = blockedDependency });
                Console.WriteLine("BLOCKED " + name);
                return;
            }
        }
        try { action(); Results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { Results.Add(new { name, passed = false, error = ex.ToString() }); Console.WriteLine("FAIL " + name + " " + ex.Message); }
    }
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] is "--check-flow" or "--check-flow1" or "--check-flow2" or "--check-flow3" or "--check-flow4")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunFlow(args[0]);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--build-tool-catalog")
        {
            OfficialTools.Build(Path.GetFullPath(args[1]));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--task081-isolation-host")
            return TopicCIsolationTests.InterruptionHost(args[1]);
        if (args.Length == 2 && args[0] == "--check-c2-intake")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            TopicCIntakeTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-compose")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            TopicCComposeTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-extract")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            TopicCExtractTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-compat")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            TopicCCompatTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task105-sabbat")
        {
            string? sabbatFolder = Environment.GetEnvironmentVariable("BLUEBOX_TEST_SABBAT_STEAM");
            if (string.IsNullOrWhiteSpace(sabbatFolder) || !Directory.Exists(sabbatFolder) ||
                Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK105_ALLOW_REAL") != "1") return 1;
            Root = Path.GetFullPath(args[1]);
            AgentPaths.KeepDisjoint(Path.GetFullPath(sabbatFolder), Root);
            if (Directory.Exists(Root)) return 1;
            Directory.CreateDirectory(Root);
            _ = DataJson.Japanese;
            Test("TASK-105 opt-in isolated Steam and scenario package verification",
                () => TopicCExtractTests.CheckSabbat(Root, sabbatFolder));
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-c2-inventory" or "--check-c3-inventory")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            TopicCEditionInventoryTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c1-trace-real")
        {
            Root = TopicCTraceRealSampleTests.ValidateRoot(args[1]);
            Directory.CreateDirectory(Root);
            TopicCTraceRealSampleTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c1-trace-desktop")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            TopicCDesktopTests.RunTraceDesktop(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-pe")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            TopicCPeStaticTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-emu")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            TopicCEmuTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c2-m4-real")
        {
            Root = TopicCEmuRealSampleTests.ValidateRoot(args[1]);
            Directory.CreateDirectory(Root);
            _ = DataJson.Japanese;
            TopicCEmuRealSampleTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c1-perf")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            Test("CoTask source proof performance", () => TopicCPerformanceTests.Sources(Root));
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task130")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            Task130VerifyOracleTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-plugins")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            PluginMarketplaceTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-bgi")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            BurikoTests.Run(Root, Test);
            BurikoEvidenceTests.Run(Root, Test);
            BurikoVisualEvidenceTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c1-trace-policy")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            TopicCTracePolicyMcpTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-c1-trace" or "--check-c1-trace-host")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            TopicCTraceHostTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-skill")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            Task032SkillTests.Run(Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-c1-isolation")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            TopicCIsolationTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-c1-consent" or "--check-desktop")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            if (args[0] == "--check-desktop") TopicCConsentTests.RunDesktop(Root, Test);
            else TopicCConsentTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-topic-b" or "--check-b-diagnostics" or "--check-b-feedback"
            or "--check-b-text" or "--check-b-resume" or "--check-b-media")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            if (args[0] is "--check-topic-b" or "--check-b-diagnostics" or "--check-b-feedback" or "--check-b-text" or "--check-b-resume")
            {
                InitializeWpfFixtures();
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            }
            RunTopicB(args[0]);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-topic-a" or "--check-a1" or "--check-a2" or "--check-a3"
            or "--check-a4" or "--check-a5" or "--check-a6")
        {
            Root = Directory.CreateDirectory(Path.GetFullPath(args[1])).FullName;
            if (args[0] is "--check-topic-a" or "--check-a3" or "--check-a5")
            {
                InitializeWpfFixtures();
                SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            }
            RunTopicA(args[0]);
            return WriteReport();
        }
        if (args.Length == 4 && args[0] == "--task030-settings-worker")
            return Task030SettingsTests.RunWorker(args[1], args[2], int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
        if (args.Length > 0 && args[0] == "--task036-storage-child")
            return Task036StorageTests.RunChild(args);
        if (args.Length > 0 && args[0] == "--task038-mock-llama")
            return Task038LocalEngineTests.RunMockLlama(args);
        if (args.Length > 0 && args[0] == Task042SubprocessTests.ChildArgument)
            return Task042SubprocessTests.RunChild(args);
        if (args.Length > 0 && args[0] == Task043EngineProbeTests.ChildArgument)
            return Task043EngineProbeTests.RunChild(args);
        if (args.Length > 0 && args[0] == Task043LocalEngineLinkageTests.ChildArgument)
            return Task043LocalEngineLinkageTests.RunChild(args);
        if (args.Length==3 && args[0]=="--capture-xp3-opus") return ReaderPayloadSamples.CaptureOpus(args[1],args[2]);
        if (args.Length==2 && args[0]=="--check-task019")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            CatSystemArchiveTests.Run(Root, Test);
            AvgPackTests.Run(Test, Root);
            RpaTests.Run(Root, Test);
            Rpa32Tests.Run(Root, Test);
            NscripterTests.Run(Root, Test);
            NscripterVariantTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task021")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            SiglusGameTests.Run(Root, Test);
            SiglusArchiveTests.Run(Test);
            SiglusScenarioTests.Run(Test);
            SiglusVideoTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task022")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            Task022RepositoryTests.Run(Root, Test);
            Task022BrowseTests.Run(Root, Test);
            Task022ErrorTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task023")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask023();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task024")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask024();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task025")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask025();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task026")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask026();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task027")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask027();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task028")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask028();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task029")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask029();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task030")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask030();
            return WriteReport();
        }
        if (args.Length == 2 && (args[0] is "--check-task031" or "--check-task032"))
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            if (args[0] == "--check-task031") RunTask031();
            else RunTask032();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task033")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask033();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task045")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask045();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task048")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask048();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task049")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask049();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task050")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask050();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task051")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask051();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task052")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask052();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task053")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask053();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task054")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask054();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task055")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask055();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task056")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask056();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task057")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask057();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task058")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            RunTask058();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task059")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask059();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task060")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask060();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task061")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask061();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task062")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask062();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task063")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask063();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task064")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask064();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task065")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask065();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task066")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask066();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task067")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask067();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task068")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask068();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task069")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask069();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task070")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask070();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task071")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask071();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task077")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            Task077Tests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task078")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            RunTask078();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task076")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            Task076Tests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] == "--check-task072")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask072();
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-task073" or "--check-task073-a" or "--check-task073-b" or "--check-task073-c")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask073(args[0]);
            return WriteReport();
        }
        if (args.Length == 2 && args[0] is "--check-task074" or "--check-task074-a" or "--check-task074-b" or "--check-task074-c")
        {
            Root = Path.GetFullPath(args[1]);
            RunTask074(args[0]);
            return WriteReport();
        }
        if (args.Length == 2 && (args[0] is "--check-task034" or "--check-task035" or "--check-task036" or "--check-task037" or "--check-task038" or "--check-task039" or "--check-task039b" or "--check-task040" or "--check-task041" or "--check-task042" or "--check-task043" or "--check-task044" or "--check-task046"))
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            if (args[0] == "--check-task034") RunTask034();
            else if (args[0] == "--check-task035") RunTask035();
            else if (args[0] == "--check-task036") RunTask036();
            else if (args[0] == "--check-task037") RunTask037();
            else if (args[0] == "--check-task038") RunTask038();
            else if (args[0] == "--check-task039") RunTask039();
            else if (args[0] == "--check-task039b") RunTask039b();
            else if (args[0] == "--check-task040") RunTask040();
            else if (args[0] == "--check-task041") RunTask041();
            else if (args[0] == "--check-task042") RunTask042();
            else if (args[0] == "--check-task043") RunTask043();
            else if (args[0] == "--check-task044") RunTask044();
            else RunTask046();
            return WriteReport();
        }
        if (args.Length==3 && args[0]=="--check-reader-folders") return ReaderFolderUiAudit.Run(args[1],args[2]);
        if (args.Length==4 && args[0]=="--check-task023-ui") return Task023UiAudit.Run(args[1],args[2],args[3]);
        if (args.Length==4 && args[0]=="--check-task024-ui") return Task024UiAudit.Run(args[1],args[2],args[3]);
        if (args.Length==4 && args[0]=="--check-task025-ui") return Task025UiAudit.Run(args[1],args[2],args[3]);
        if (args.Length == 4 && args[0] == "--check-task026-ui") return Task026UiAudit.Run(args[1], args[2], args[3]);
        if (args.Length == 4 && args[0] == "--check-task027-ui") return Task027UiAudit.Run(args[1], args[2], args[3]);
        if (args.Length == 4 && args[0] == "--check-task028-ui") return Task027UiAudit.Run(args[1],args[2],args[3],verifySwitching:true);
        if (args.Length == 3 && args[0] == "--check-task027-directory") return Task027ArchiveAudit.Run(args[1], args[2]);
        if ((args.Length is 3 or 4) && args[0] == "--check-yuris-voice-ui" &&
            (args.Length == 3 || args[3] == "--upgrade"))
            return YurisVoiceUiAudit.Run(args[1], args[2], upgrade: args.Length == 4);
        if (args.Length==2 && args[0] is "--check-yuris" or "--check-task020")
        {
            Root = Path.GetFullPath(args[1]);
            _ = DataJson.Japanese;
            YpfTests.Run(Root, Test);
            YurisScenarioTests.Run(Root, Test);
            YurisScenarioTests.RunMountedPatches(Root, Test);
            YurisScenarioTests.RunSoundContracts(Root, Test);
            YurisScenarioTests.RunSoundCallers(Root, Test);
            YurisScenarioTests.RunV500Sound(Root, Test);
            YurisMessageTextTests.Run(Test);
            YurisV500MessageTests.Run(Root, Test);
            YurisFormatBoundaryTests.Run(Root, Test);
            YurisFormatBoundaryTests.RunEmptyScriptProof(Root, Test);
            YurisScenarioTests.RunLegacyMetadata(Root, Test);
            YurisOverlayMediaTests.Run(Root, Test);
            YurisScanBoundaryTests.Run(Root, Test);
            return WriteReport();
        }
        if (args.Length==2 && args[0]=="--check-library-records")
        {
            InitializeWpfFixtures();
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            Root = Path.GetFullPath(args[1]);
            var input = Path.Combine(Root, "资源库样例输入");
            Directory.CreateDirectory(input);
            CreateFixture(input);
            LibraryRecordTests.Run(Root, input, Test, Pump, UntilIdle);
            return WriteReport();
        }
        if (args.Length==2 && args[0]=="--create-task013-fixtures") return RpgArtemisUpgradeTests.CreateFixtures(args[1]);
        if (args.Length==2 && args[0]=="--create-task014-fixtures") return CatalogScenarioTests.CreateFixtures(args[1]);
        if (args.Length==3 && args[0]=="--check-voice-view") return VoiceViewAudit.Run(args[1],args[2]);
        if (args.Length==4 && args[0]=="--check-patch-view") return DeclaredPatchTests.AuditView(args[1],args[2],args[3]);
        if (args.Length > 0 && args[0] == "--batch-run") return BatchRun.Run(args);
        if (args.Length > 0 && args[0] == "--pgd-audit") return PgdAudit.Run(args[1],args[2],args[3],args.Length > 4 ? int.Parse(args[4]) : 0);
        Root = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(AppContext.BaseDirectory, "test-output");
        Directory.CreateDirectory(Root); _ = DataJson.Japanese;
        var game = Path.Combine(Root, "输入父目录", "游戏安装目录"); Directory.CreateDirectory(game);
        var fixture = CreateFixture(game);
        Test("移植到通用目录的读取器均有同一类型的发布验收证据", () => {
            string file=Path.Combine(AppContext.BaseDirectory,"引擎库","读取器验收明细.json");
            using var evidence=JsonDocument.Parse(File.ReadAllText(file));
            var accepted=evidence.RootElement.EnumerateArray()
                .Select(row=>(row.GetProperty("tag").GetString(),row.GetProperty("owner").GetString())).ToHashSet();
            var implemented=CatalogArchives.Readers.Select(pair=>((string?)pair.Key,(string?)pair.Value)).ToList();
            var duplicate=implemented.GroupBy(pair=>pair).Where(group=>group.Count()>1).Select(group=>group.Key);
            var missing=implemented.Except(accepted);
            var stale=accepted.Except(implemented);
            string Describe(IEnumerable<(string? Tag,string? Owner)> pairs) =>
                string.Join(", ",pairs.Select(pair=>$"{pair.Tag} [{pair.Owner}]").Order(StringComparer.Ordinal));
            Check(implemented.Distinct().Count()==implemented.Count && accepted.SetEquals(implemented),
                $"自动入口和发布验收类型不一致。缺少验收：{Describe(missing)}。无匹配入口：{Describe(stale)}。重复入口：{Describe(duplicate)}。");
        });
        LiveMakerImageTests.Run(Test);
        Test("PIZ zlib BMP 还原", () => {
            byte[] bmp = TestBmp();
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionMode.Compress, true)) zlib.Write(bmp);
            byte[] compressedBytes = compressed.ToArray();
            byte[] piz = new byte[4 + compressedBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(piz.AsSpan(0, 4), compressedBytes.Length);
            compressedBytes.CopyTo(piz, 4);
            var loose = Path.Combine(Root, "PIZ入口"); Directory.CreateDirectory(loose);
            File.WriteAllBytes(Path.Combine(loose, "tile.piz"), piz);
            var result = LegacyPictures.Restore(piz, "PIZ", ".piz", CancellationToken.None);
            Check(result.Ext == ".bmp" && result.Body.SequenceEqual(bmp), "PIZ 没有还原为原始 BMP");
        });
        Test("KiriKiri TLG5 还原 PNG", () => {
            byte[] tlg = TestTlg5();
            Check(LegacyPictures.Candidate(tlg, ".tlg", tlg.Length) == "TLG", "TLG5 没有被识别");
            var result = LegacyPictures.Restore(tlg, "TLG", ".tlg", CancellationToken.None);
            Check(result.Ext == ".png" && result.Body.Length >= 33 && result.Body.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "TLG5 没有还原为 PNG");
        });
        Test("AdvSys Pola 压缩 GR2 还原 PNG", () => {
            byte[] pola = TestPola();
            Check(LegacyPictures.Candidate(pola, ".gr2", pola.Length) == "GR2/Pola", "Pola 没有被识别");
            var result = LegacyPictures.Restore(pola, "GR2/Pola", ".gr2", CancellationToken.None);
            Check(result.Ext == ".png" && result.Body.Length >= 33 && result.Body.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Pola 没有还原为 PNG");
        });
        Test("ADVRUN ARD 读取 Game.Inf 密钥并解压 SNF", () => {
            var folder = Path.Combine(Root, "ARD读取器样本"); Directory.CreateDirectory(folder);
            string key = "demoKey";
            byte[] infText = Encoding.ASCII.GetBytes("@gcode(\"demoKeyX\")\0");
            using var infCompressed = new MemoryStream();
            using (var zlib = new ZLibStream(infCompressed, CompressionMode.Compress, true)) zlib.Write(infText);
            byte[] inf = [0, 0, 0, 0, .. infCompressed.ToArray()];
            byte[] infKey = Encoding.GetEncoding(932).GetBytes("1#jk@oih%6");
            for (int i = 0; i < inf.Length; i++) inf[i] ^= infKey[i % infKey.Length];
            File.WriteAllBytes(Path.Combine(folder, "Game.Inf"), inf);
            byte[] snfPlain = "scenario line"u8.ToArray();
            using var snfCompressed = new MemoryStream();
            using (var zlib = new ZLibStream(snfCompressed, CompressionMode.Compress, true)) zlib.Write(snfPlain);
            byte[] snf = [0, 0, 0, 0, .. snfCompressed.ToArray()];
            byte[] snfKey = Encoding.GetEncoding(932).GetBytes(key);
            for (int i = 0; i < snf.Length; i++) snf[i] ^= snfKey[i % snfKey.Length];
            byte[] raw = "raw"u8.ToArray();
            byte[] ard = new byte[0x100 + 0x2d * 2];
            "ARD0"u8.CopyTo(ard.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(ard.AsSpan(8), 2);
            int payload = ard.Length;
            WriteArdRecord(ard, 0x100, "scene.snf", payload, snf.Length);
            payload += snf.Length;
            WriteArdRecord(ard, 0x12d, "raw.bin", payload, raw.Length);
            File.WriteAllBytes(Path.Combine(folder, "sample.ard"), [.. ard, .. snf, .. raw]);
            var rows = LegacyArchives.Read(Path.Combine(folder, "sample.ard"), "ARD/ADVRUN", CancellationToken.None, (_, _, _) => { }, folder).ToList();
            using var source = File.OpenRead(Path.Combine(folder, "sample.ard"));
            source.Position = rows[1].Offset;
            byte[] rawRead = new byte[(int)rows[1].Length]; source.ReadExactly(rawRead);
            Check(rows.Count == 2 && rows[0].Decoded!.SequenceEqual(snfPlain) && rawRead.SequenceEqual(raw), "ADVRUN 条目或 SNF 解压错误");
        });
        Test("从游戏文件夹入口自动提取 ADVRUN 与 PIZ", () => {
            var ardFolder = Path.Combine(Root, "ARD读取器样本");
            var ardScan = new GameScanner().Scan(ardFolder);
            var ardCandidate = ardScan.Candidates.Single(c => c.CanExtract);
            var ardProject = new ExtractionService().Extract(ardCandidate, Path.Combine(Root, "ARD入口结果"));
            Check(ardProject.Assets.Count == 2 && ardProject.Assets.Any(a => a.Name == "scene.snf"), "ARD 文件夹入口未完整提取");
            var pizFolder = Path.Combine(Root, "PIZ入口");
            var pizScan = new GameScanner().Scan(pizFolder);
            var pizCandidate = pizScan.Candidates.Single(c => c.CanExtract);
            var pizProject = new ExtractionService().Extract(pizCandidate, Path.Combine(Root, "PIZ入口结果"));
            Check(pizProject.Assets.Count == 1 && pizProject.Assets[0].Category == "其他图像", "PIZ 文件夹入口未整理为图像");
        });
        Test("从游戏文件夹入口自动提取 TLG5", () => {
            var folder = Path.Combine(Root, "TLG入口"); Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "tile.tlg"), TestTlg5());
            var scan = new GameScanner().Scan(folder);
            var candidate = scan.Candidates.Single(c => c.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(Root, "TLG入口结果"));
            Check(project.Assets.Count == 1 && project.Assets[0].PreviewPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(project.Assets[0].PreviewPath), "TLG5 文件夹入口未输出 PNG");
        });
        Test("从游戏文件夹入口自动提取 Pola", () => {
            const string owner = "ArcFormats|GameRes.Formats.AdvSys.PolaFormat";
            var folder = Path.Combine(Root, "Pola入口"); Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "tile.gr2"), TestPola());
            var scan = new GameScanner().Scan(folder);
            Check(scan.ReaderTrials.Any(r => r.Reader == owner && r.Reason == "accepted"), "Pola 没有由预期的读取器自动选中");
            var candidate = scan.Candidates.Single(c => c.CanExtract);
            var project = new ExtractionService().Extract(candidate, Path.Combine(Root, "Pola入口结果"));
            var asset = project.Assets.Single();
            Check(asset.PayloadReader == owner && asset.PreviewPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                && File.Exists(asset.PreviewPath), "Pola 文件夹入口没有用预期的读取器输出 PNG");
        });
        Test("通用 WebP 目录提取保留原件并整理 PNG", () => WebpFolderTests.Loose(Root));
        Test("通用 WebP 支持透明静态图与完整动画", () => WebpFolderTests.ImageVariants(Root));
        Test("ZIP 内 WebP 条目校验与独立整理", () => WebpFolderTests.Archive(Root));
        Test("无效 WebP 不影响同目录有效图像", () => WebpFolderTests.RejectedFiles(Root));
        Test("WebP 项目重开和重复提取保持同一产物", () => WebpFolderTests.Resume(Root));
        Test("PAC 索引与尾部校验", () => {
            var p = new SoftpalPac(fixture); Check(p.Entries.Count == 37, "条目数错误"); Check(p.VerifyChecksum(default), "校验失败");
        });
        Test("仅选择父文件夹自动找到入口", () => {
            var s = new GameScanner().Scan(Path.GetDirectoryName(game)!);
            Check(s.Candidates.Count == 1 && s.Candidates[0].Root == game && s.Candidates[0].CanExtract, "未自动找到安装目录");
            Check(Path.GetFileName(s.Candidates[0].RecommendedExe) == "game.exe", "配置程序不应优先");
        });
        Test("Bruns 嵌套语音自动归并到安装目录", () => {
            var install = Path.Combine(Root, "Bruns输入", "安装目录");
            Directory.CreateDirectory(Path.Combine(install, "voice", "00"));
            Directory.CreateDirectory(Path.Combine(install, "image"));
            File.WriteAllBytes(Path.Combine(install, "voice", "00", "voice.um3"), Encrypt("sample"u8.ToArray(), false));
            File.WriteAllBytes(Path.Combine(install, "image", "a.bso"), Encrypt("script"u8.ToArray(), false));
            var scan = new GameScanner().Scan(Path.GetDirectoryName(install)!);
            Check(scan.Candidates.Count == 1 && scan.Candidates[0].Root == install, "嵌套目录没有归并");
            var extracted = new ExtractionService().Extract(scan.Candidates[0], Path.Combine(Root, "Bruns结果"));
            Check(extracted.Assets.Count == 2, "Bruns 不应空成功");
        });
        Test("不覆盖非项目输出目录", () => {
            var candidate = new GameScanner().Scan(game).Candidates.Single();
            var occupied = Path.Combine(Root, "已有文件"); Directory.CreateDirectory(occupied);
            File.WriteAllText(Path.Combine(occupied, "keep.txt"), "keep");
            Throws<IOException>(() => new ExtractionService().Extract(candidate, occupied));
            Check(File.ReadAllText(Path.Combine(occupied, "keep.txt")) == "keep", "文件被改变");
        });
        Test("目录穿越资源名被拒绝", () => {
            var f = Path.Combine(Root, "traversal.pac"); Pack(f, [("../escape.txt", "bad"u8.ToArray())]);
            Throws<InvalidDataException>(() => new SoftpalPac(f));
        });
        Test("重复名称和非法偏移被拒绝", () => {
            var f = Path.Combine(Root, "duplicate.pac"); Pack(f, [("A.txt", [1]), ("a.txt", [2])]);
            Throws<InvalidDataException>(() => new SoftpalPac(f));
            var b = File.ReadAllBytes(fixture); BitConverter.GetBytes(uint.MaxValue).CopyTo(b, 0x804 + 36);
            var bad = Path.Combine(Root, "offset.pac"); File.WriteAllBytes(bad, b); Throws<InvalidDataException>(() => new SoftpalPac(bad));
        });
        Test("损坏封包校验失败", () => {
            var b = File.ReadAllBytes(fixture); b[^9] ^= 3; var f = Path.Combine(Root, "checksum.pac"); File.WriteAllBytes(f, b);
            Check(!new SoftpalPac(f).VerifyChecksum(default), "损坏内容未检出");
        });
        Test("EENC 与 EENZ 还原", () => {
            var plain = Encoding.UTF8.GetBytes("Independent resource decoder / 中文 / 日本語");
            Check(ExtractionService.DecodeBruns(Encrypt(plain, false)).Data.SequenceEqual(plain), "EENC 不匹配");
            Check(ExtractionService.DecodeBruns(Encrypt(plain, true)).Data.SequenceEqual(plain), "EENZ 不匹配");
        });
        Test("UM3 只变换头部范围", () => {
            var plain = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray(); "OggS"u8.CopyTo(plain);
            var stored = (byte[])plain.Clone(); for (var i = 0; i < 2048; i++) stored[i] ^= 255;
            Check(ExtractionService.DecodeBruns(stored).Data.SequenceEqual(plain), "UM3 边界错误");
        });
        ProjectSession? full = null;
        var output = Path.Combine(Root, "完整结果");
        var before = SafeFiles.HashFile(fixture);
        Test("完整独立提取、原文和语音关联", () => {
            var candidate = new GameScanner().Scan(Path.GetDirectoryName(game)!).Candidates.Single();
            full = new ExtractionService().Extract(candidate, output);
            Check(full.Assets.Count == 37 && full.Lines.Count == 2, "导出数量不符");
            Check(full.Document.StringCount == 3 && full.Document.VoiceLinks == 1 && full.Document.UnresolvedCalls == 1, "文本统计不符");
            Check(full.Lines[0].VoicePaths.Count == 1 && full.Lines[1].VoiceStatus == "no-voice-sentinel", "语音引用或旁白标记错误");
            Check(SafeFiles.HashFile(fixture) == before, "输入被修改");
            Check(full.Assets.All(a => File.Exists(a.RawPath) && SafeFiles.HashFile(a.RawPath) == a.Sha256), "输出哈希错误");
        });
        Test("暂停后重开项目继续、不重复条目", () => {
            var candidate = new GameScanner().Scan(game).Candidates.Single(); var cts = new CancellationTokenSource();
            var paused = Path.Combine(Root, "暂停结果");
            var progress = new ImmediateProgress(p => { if (p.Stage == "提取与整理" && p.Current >= 25) cts.Cancel(); });
            Throws<OperationCanceledException>(() => new ExtractionService().Extract(candidate, paused, progress, cts.Token));
            var partial = ProjectRepository.Open(paused); Check(partial.Assets.Count == 25, "暂停边界不符");
            Check(partial.Document.Status.StartsWith("已暂停"), "暂停状态未保存");
            var resumed = new ExtractionService().Extract(candidate, paused);
            Check(resumed.Assets.Count == 37 && resumed.Assets.Select(a => a.Id).Distinct().Count() == 37, "继续后丢失或重复");
            Check(resumed.Lines.Count == 2, "继续后文本解析未完成");
        });
        Test("拒绝输出到游戏原目录", () => {
            var candidate = new GameScanner().Scan(game).Candidates.Single();
            Throws<IOException>(() => new ExtractionService().Extract(candidate, Path.Combine(game, "result")));
        });
        Test("保留已被修改的输出文件", () => {
            Check(full != null, "依赖的提取测试未通过"); var asset = full!.Assets.First(a => a.Name == "note00.txt");
            File.WriteAllText(asset.RawPath, "用户修改");
            var candidate = new GameScanner().Scan(game).Candidates.Single();
            Throws<IOException>(() => new ExtractionService().Extract(candidate, output));
            Check(File.ReadAllText(asset.RawPath) == "用户修改", "用户修改被覆盖");
        });
        Test("透明图层按偏移合成", () => {
            var b = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0,0,255,255, 0,0,255,255 }, 8);
            var o = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 255,0,0,128 }, 4);
            var merged = ImageTools.Composite(b, o, 1, 0); var pixels = new byte[8]; merged.CopyPixels(pixels, 8, 0);
            Check(pixels[2] == 255 && pixels[0] == 0 && pixels[4] >= 127 && pixels[6] >= 126 && pixels[7] == 255, "偏移或 alpha 不正确");
            ImageTools.SavePng(merged, Path.Combine(Root, "合成验证.png"));
        });
        Test("WAV 试听数据不改变原文件", () => {
            var file = Path.Combine(Root, "tone.wav"); var wave = DemoData.Tone(); File.WriteAllBytes(file, wave);
            Check(AudioPreview.DecodeToWave(file).SequenceEqual(wave), "WAV 不匹配");
        });
        if (args.Length > 1)
        Test("实际 Ogg 可顺序解码为 PCM WAV", () => {
            var ogg = args[1]; var original = SafeFiles.HashFile(ogg);
            var wave = AudioPreview.DecodeToWave(ogg); Check(wave.Length > 44 && wave.AsSpan(0, 4).SequenceEqual("RIFF"u8), "Ogg 解码失败");
            Check(SafeFiles.HashFile(ogg) == original, "原音频被修改");
        });
        if (args.Length > 2 && args[2] != "-")
        Test("已有真实结果可只读导入并浏览图像与台词", () => {
            var imported = ProjectRepository.Open(args[2]);
            Check(imported.Document.Imported && imported.Assets.Count == 30555, "既有资源导入不符");
            Check(imported.Assets.Count(a => a.Kind == "image" && a.CanPreview) == 7172, "已有 PNG 预览未正确定位");
            Check(imported.Lines.Count == 39831 && imported.Lines.Count(l => l.VoicePaths.Count > 0) == 22127, "既有台词或原语音导入不符");
        });
        if (args.Length > 3)
        Test("完整原生项目可重开且语音路径在项目内", () => {
            var opened = ProjectRepository.Open(args[3]);
            Check(!opened.Document.Imported && opened.Assets.Count == 30555 && opened.Lines.Count == 39831, "原生项目重开不符");
            Check(opened.Lines.SelectMany(l => l.VoicePaths).All(p => SafeFiles.Within(p, opened.Root) && File.Exists(p)), "语音路径错误");
        });


        var layerGame = Path.Combine(Root, "可合成游戏");
        Directory.CreateDirectory(layerGame);
        byte[] Png(BitmapSource bitmap) { using var buffer = new MemoryStream(); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(buffer); return buffer.ToArray(); }
        var basePng = Png(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0,0,255,255, 0,0,255,255 }, 8));
        var overlayPng = Png(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 255,0,0,128 }, 4));
        Pack(Path.Combine(layerGame, "st.pac"), [("base.png", basePng), ("face.png", overlayPng)]);
        File.WriteAllBytes(Path.Combine(layerGame, "game.exe"), "MZ"u8.ToArray());
        var layerCandidate = new GameScanner().Scan(layerGame).Candidates.Single();
        var chosenParent = Path.Combine(Root, "用户选择的保存位置"); Directory.CreateDirectory(chosenParent);
        ProjectSession? boundProject = null, otherProject = null;
        Test("按选定保存位置和预览路径提取", () => {
            var planned = ProjectOutput.Plan(layerCandidate, chosenParent);
            boundProject = ProjectWorkflow.ExtractAsync(layerCandidate, planned).GetAwaiter().GetResult();
            Check(boundProject.Root == planned && File.Exists(Path.Combine(planned, "bluebox.project.json")), "没有保存到预览的完整路径");
            Check(boundProject.Assets.All(a => SafeFiles.Within(a.RawPath, planned)), "资源写到了其他目录");
            Check(!Directory.EnumerateFiles(layerGame, "*.png", SearchOption.AllDirectories).Any(), "输入目录被写入");
            Throws<IOException>(() => ProjectOutput.Plan(layerCandidate, layerGame));
        });
        Test("本游戏配方随解包整理自动生成并重开", () => {
            Check(boundProject != null, "缺少项目");
            var layers = ProjectComposition.Layers(boundProject!);
            Check(layers.Count == 2, "本游戏立绘图层不符");
            var recipe = ProjectComposition.CreateRecipe(boundProject!, layers.Single(a => a.Name == "base.png"),
                layers.Single(a => a.Name == "face.png"), 1, 0, "确认表情");
            boundProject!.Document.CompositionRecipes.Add(recipe);
            DataJson.Save(boundProject.ProjectFile, boundProject.Document);
            boundProject = ProjectWorkflow.ExtractAsync(layerCandidate, boundProject.Root).GetAwaiter().GetResult();
            var output = boundProject.Document.CompositionOutputs.Single();
            var pixels = new byte[8]; ImageTools.Load(output.Path).CopyPixels(pixels, 8, 0);
            Check(pixels[2] == 255 && pixels[0] == 0 && pixels[4] >= 127 && pixels[6] >= 126, "自动合成像素或偏移不符");
            Check(SafeFiles.Within(output.Path, Path.Combine(boundProject.Root, "合成立绘")), "结果未绑定本游戏目录");
            var reopened = ProjectRepository.Open(boundProject.Root);
            Check(reopened.Document.CompositionRecipes.Count == 1 && reopened.Document.CompositionOutputs.Count == 1, "配方或结果重开后丢失");
        });
        Test("其他游戏项目拒绝混用配方和外部图层", () => {
            Check(boundProject != null, "缺少项目");
            otherProject = ProjectWorkflow.ExtractAsync(layerCandidate, Path.Combine(Root, "另一个游戏项目")).GetAwaiter().GetResult();
            var foreign = boundProject!.Document.CompositionRecipes.Single();
            otherProject.Document.CompositionRecipes.Add(foreign);
            var report = ProjectComposition.RunAsync(otherProject, true).GetAwaiter().GetResult();
            Check(report.Generated == 0 && report.Failed == 1 && !Directory.EnumerateFiles(otherProject.Root, "*.png", SearchOption.AllDirectories)
                .Any(p => SafeFiles.Within(p, Path.Combine(otherProject.Root, "合成立绘"))), "跨项目配方没有拒绝");
            otherProject.Document.CompositionRecipes.Clear();
            var ownLayers = ProjectComposition.Layers(otherProject);
            var recipe = ProjectComposition.CreateRecipe(otherProject, ownLayers[0], ownLayers[1], 0, 0, "本项目");
            var currentPath = ownLayers[0].PreviewPath;
            ownLayers[0].PreviewPath = boundProject.Assets[0].PreviewPath;
            Throws<InvalidDataException>(() => ProjectComposition.Resolve(otherProject, recipe));
            ownLayers[0].PreviewPath = currentPath;
        });
        Test("不支持的差分和关闭合成不会伪造成功", () => {
            var pendingProject = ProjectRepository.Open(full!.Root);
            var report = ProjectComposition.RunAsync(pendingProject, true).GetAwaiter().GetResult();
            Check(report.Generated == 0 && report.Status.Contains("PGD") && !Directory.EnumerateFiles(Path.Combine(pendingProject.Root, "合成立绘"), "*.png").Any(),
                "未解码 PGD 不能生成伪合成图");
            var existing = boundProject!.Document.CompositionOutputs.Single();
            var beforeHash = SafeFiles.HashFile(existing.Path);
            var disabled = ProjectComposition.RunAsync(boundProject, false).GetAwaiter().GetResult();
            Check(!disabled.Requested && disabled.Generated == 0 && SafeFiles.HashFile(existing.Path) == beforeHash, "关闭合成仍修改了结果");
        });
        Test("合成保护用户修改和只读导入", () => {
            var project = ProjectWorkflow.ExtractAsync(layerCandidate, Path.Combine(Root, "合成保护测试")).GetAwaiter().GetResult();
            var layers = ProjectComposition.Layers(project);
            project.Document.CompositionRecipes.Add(ProjectComposition.CreateRecipe(project, layers[0], layers[1], 0, 0, "保护"));
            ProjectComposition.RunAsync(project, true).GetAwaiter().GetResult();
            var path = project.Document.CompositionOutputs.Single().Path;
            File.WriteAllText(path, "用户修改");
            var report = ProjectComposition.RunAsync(project, true).GetAwaiter().GetResult();
            Check(report.Failed == 1 && File.ReadAllText(path) == "用户修改", "合成覆盖了用户修改");
            project.Document.Imported = true;
            Throws<InvalidOperationException>(() => ProjectComposition.Run(project, true));
        });

        PgdTests.Run(Root, Test);
        RecognitionTextTests.Run(Root, Test);
        OrganizerTests.Run(Root, Test);
        OrganizerCrossEngineTests.Run(Root, Test);
        BasicWorkflowTests.Run(Root, Test);
        ScenarioTests.Run(Root, Test);
        Xp3Tests.Run(Root, Test);
        Xp3VirtualBoxTests.Run(Root, Test);
        Xp3MappedTests.Run(Root, Test);
        MappedMediaTests.Run(Root, Test);
        MappedRasterTests.Run(Root, Test);
        PsbScenarioTests.Run(Root, Test);
        StoryViewTests.Run(Root, Test);
        CoverageTests.Run(Root, Test);
        YpfTests.Run(Root, Test);
        YurisScenarioTests.Run(Root, Test);
        YurisScenarioTests.RunMountedPatches(Root, Test);
        YurisScenarioTests.RunSoundContracts(Root, Test);
        YurisScenarioTests.RunSoundCallers(Root, Test);
        YurisScenarioTests.RunV500Sound(Root, Test);
        SiglusGameTests.Run(Root, Test);
        SiglusArchiveTests.Run(Test);
        SiglusScenarioTests.Run(Test);
        SiglusVideoTests.Run(Root, Test);
        YurisMessageTextTests.Run(Test);
        YurisV500MessageTests.Run(Root, Test);
        YurisFormatBoundaryTests.Run(Root, Test);
        YurisFormatBoundaryTests.RunEmptyScriptProof(Root, Test);
        YurisScenarioTests.RunLegacyMetadata(Root, Test);
        YurisOverlayMediaTests.Run(Root, Test);
        YurisScanBoundaryTests.Run(Root, Test);
        TlgTests.Run(Root, Test);
        FvpTests.Run(Root, Test);
        FvpContextTests.Run(Root, Test);
        Hg3Tests.Run(Root, Test);
        RpaTests.Run(Root, Test);
        Rpa32Tests.Run(Root, Test);
        RenpyScenarioTests.Run(Root, Test);
        KagTests.Run(Root, Test);
        BurikoTests.Run(Root, Test);
        BurikoEvidenceTests.Run(Root, Test);
        BurikoProgramEvidenceTests.Run(Root, Test);
        BurikoVisualEvidenceTests.Run(Root, Test);
        BurikoAudioEvidenceTests.Run(Root, Test);
        ArcPlainTextTests.Run(Root, Test);
        ValkyriaEvidenceTests.Run(Root, Test);
        Test("Valkyria 与 BGI 旧项目重算一次原生脚本证据", () =>
        {
            foreach (string engine in new[] { "Valkyria / ODN", BurikoArchive.Engine })
            foreach (int revision in new[] { 0, 15 })
            {
                string folder = Path.Combine(Root, engine.Split('/')[0].Trim() + "证据升级" + revision);
                Directory.CreateDirectory(folder);
                var project = new ProjectSession
                {
                    Root = folder,
                    Document = new ProjectDocument { Engine = engine, OrganizerRevision = revision }
                };
                Check(ProjectTextService.NeedsVoiceUpgrade(project), "旧项目需要重算原生场景证据");
                ProjectTextService.Run(project);
                Check(!ProjectTextService.NeedsVoiceUpgrade(project), "本版已核验的项目无需重新解析");
            }
        });
        RgssTests.Run(Root, Test);
        RpgMakerEntryTests.Run(Root, Test);
RubyMarshalReaderTests.Run(Root, Test);
RpgMakerScenarioTests.Run(Root, Test);
        ArtemisScenarioTests.Run(Root, Test);
RpgArtemisUpgradeTests.Run(Root, Test);
        NscripterTests.Run(Root, Test);
        NscripterVariantTests.Run(Root, Test);
        CatSystemArchiveTests.Run(Root, Test);
        AvgPackTests.Run(Test, Root);
        NscripterScenarioTests.Run(Root, Test);
        StaticScenarioUpgradeTests.Run(Root, Test);
        CatalogScenarioTests.Run(Root, Test);
        EntisScenarioTests.Run(Root, Test);
        QlieScenarioTests.Run(Root, Test);
        NitroplusScenarioTests.Run(Root, Test);
        CatalogTests.Run(Root, Test);
        LiveMakerVffTests.Run(Root, Test);
        LiveMakerEntryTests.Run(Root, Test);
        LiveMakerScriptTests.Run(Test, Root);
        LiveMakerImageRoleTests.Run(Root, Test);
        LiveMakerAudioRoleTests.Run(Root, Test);
        RealLiveTests.Run(Root, Test);
        VideoTests.Run(Root, Test);
        var distribution = Path.Combine(Root, "安装分发与游戏并存");
        var installer = Path.Combine(distribution, "安装包");
        var odnInstall = Path.Combine(distribution, "VALKYRIA", "游戏");
        Directory.CreateDirectory(installer); Directory.CreateDirectory(Path.Combine(odnInstall, "snd"));
        File.WriteAllBytes(Path.Combine(installer, "install.exe"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(installer, "pack.dat"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(installer, "setup.dat"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(installer, "readme.txt"), "fixture");
        File.WriteAllBytes(Path.Combine(odnInstall, "data00.odn"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(odnInstall, "snd", "data00.odn"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(odnInstall, "game.exe"), [0x4D, 0x5A]);
        var unknown = Path.Combine(Root, "未知文件目录"); Directory.CreateDirectory(unknown);
        File.WriteAllBytes(Path.Combine(unknown, "pack.dat"), [1, 2, 3, 4]);
        Test("安装包目录提示与上一级检索建议", () => {
            var scan = new GameScanner().Scan(installer);
            Check(scan.FilesVisited == 4 && scan.Candidates.Count == 0, "安装包不能当作已提取入口");
            Check(scan.FolderKind == "installer" && scan.SuggestedFolder == distribution, "未给出正确的上一级目录");
            Check(scan.Guidance.Contains("安装分发目录"), "缺少安装包说明");
            Check(!File.Exists(Path.Combine(Root, "资源被执行.txt")), "不得执行安装程序");
        });
        Test("ODN 主资源和 snd 归并且明确尚不支持", () => {
            var scan = new GameScanner().Scan(distribution);
            Check(scan.Candidates.Count == 1, "ODN 声音目录应归并到游戏");
            var candidate = scan.Candidates.Single();
            Check(candidate.Root == odnInstall && candidate.Packages.Count == 2 && !candidate.CanExtract, "ODN 识别与能力不符");
            Check(candidate.Detail.Contains("2 个资源文件") && !candidate.Detail.Contains("0 个已识别条目"), "候选统计误导");
        });
        Test("仅有 pack.dat 不推断为安装包或加密", () => {
            var scan = new GameScanner().Scan(unknown);
            Check(scan.FolderKind == "unknown" && scan.Candidates.Count == 0 && scan.SuggestedFolder.Length == 0, "普通未知目录被误标");
        });
        Test("界面在可提取、安装包、未支持、未知之间切换无成功残留", () => {
            InitializeWpfFixtures();
            System.Threading.SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext());
            var window = new MainWindow(true);
            try {
                ScanResult? Scan(string folder) {
                    var pending = window.ScanFolderAsync(folder);
                    var dispatcher = window.Dispatcher;
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    _ = pending.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    return pending.GetAwaiter().GetResult();
                }
                var heading = (System.Windows.Controls.TextBlock)window.FindName("DetectionHeading");
                var button = (System.Windows.Controls.Button)window.FindName("ExtractButton");
                var parentButton = (System.Windows.Controls.Button)window.FindName("ScanParentButton");
                var note = (System.Windows.Controls.TextBlock)window.FindName("EntryLabel");
                Scan(game); Check(button.IsEnabled && heading.Text == "已找到可提取入口", "有效入口未启用");
                Scan(installer); Check(!button.IsEnabled && heading.Text == "选中了安装包目录" &&
                    parentButton.Visibility == System.Windows.Visibility.Visible &&
                    note.Visibility == System.Windows.Visibility.Collapsed, "安装包显示为成功或提示重复");
                Scan(distribution); Check(!button.IsEnabled && heading.Text == "已识别资源格式，暂不支持提取" &&
                    parentButton.Visibility == System.Windows.Visibility.Collapsed, "未支持入口仍显示可提取");
                Scan(unknown); Check(!button.IsEnabled && heading.Text == "未识别到提取入口", "未知状态残留成功提示");

                var outputPanel = (System.Windows.Controls.Border)window.FindName("OutputPanel");
                Check(outputPanel.Visibility == System.Windows.Visibility.Visible, "保存位置不能藏在扫描结果之后");
                Scan(game); window.SetOutputFolder(chosenParent);
                Check(SafeFiles.Within(window.PlannedOutputFolder, chosenParent) &&
                    ((System.Windows.Controls.TextBlock)window.FindName("OutputProjectLabel")).Text.EndsWith(window.PlannedOutputFolder),
                    "保存位置未更新预览路径");
                Scan(layerGame); window.SetOutputFolder(chosenParent);
                var previewedPath = window.PlannedOutputFolder;
                button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var extractionFrame = new System.Windows.Threading.DispatcherFrame();
                var extractionWatch = System.Diagnostics.Stopwatch.StartNew();
                var extractionTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                extractionTimer.Tick += (_, _) => { if (window.CanStartAction || extractionWatch.Elapsed > TimeSpan.FromSeconds(30)) extractionFrame.Continue = false; };
                extractionTimer.Start(); System.Windows.Threading.Dispatcher.PushFrame(extractionFrame); extractionTimer.Stop();
                Check(window.CanStartAction && window.CurrentSession?.Root == previewedPath &&
                    File.Exists(Path.Combine(previewedPath, "合成立绘", "合成报告.json")) && window.CurrentPage == WorkspacePage.Extraction,
                    "开始按钮没有保存到预览位置、跳过合成检查或离开提取页面");
                window.DisplaySession(boundProject!);
                var baseBox = (System.Windows.Controls.ComboBox)window.FindName("BaseLayerBox");
                var overlayBox = (System.Windows.Controls.ComboBox)window.FindName("OverlayLayerBox");
                Check(baseBox.Items.Count == 2 && baseBox.Items.Cast<AssetRecord>().All(a => SafeFiles.Within(a.PreviewPath, boundProject!.Root)),
                    "立绘列表未绑定本游戏");
                baseBox.SelectedIndex = 0; overlayBox.SelectedIndex = 1;
                ((System.Windows.Controls.TextBox)window.FindName("ComposeNameBox")).Text = "界面确认组合";
                var saveTask = window.SaveProjectCompositionAsync();
                var saveFrame = new System.Windows.Threading.DispatcherFrame();
                _ = saveTask.ContinueWith(_ => window.Dispatcher.BeginInvoke(new Action(() => saveFrame.Continue = false)));
                System.Windows.Threading.Dispatcher.PushFrame(saveFrame); saveTask.GetAwaiter().GetResult();
                Check(boundProject!.Document.CompositionRecipes.Count == 2 && boundProject.Document.CompositionOutputs.Count == 2,
                    "界面未保存本游戏配方并生成");
                window.DisplaySession(otherProject!);
                Check(baseBox.Items.Cast<AssetRecord>().All(a => SafeFiles.Within(a.PreviewPath, otherProject!.Root)),
                    "切换项目后仍使用上一游戏图层");
                Scan(unknown);
                Check(window.CurrentSession == null && baseBox.Items.Count == 0 &&
                    !((System.Windows.Controls.Button)window.FindName("ComposerNavButton")).IsEnabled,
                    "切换游戏后立绘上下文没有清空");

            }
            finally { window.Close(); }
        });


        Test("资源库与提取页面分离且切换保留任务状态", () => {
            var window = new MainWindow(true, Path.Combine(Root, "导航隔离", "settings.json"));
            try
            {
                void Click(string name) => ((System.Windows.Controls.Button)window.FindName(name))
                    .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(window.CurrentPage == WorkspacePage.Library &&
                    ((System.Windows.Controls.ScrollViewer)window.FindName("ExtractionView")).Visibility == System.Windows.Visibility.Collapsed,
                    "启动时应为独立资源库");
                Click("NavExtraction"); Check(window.CurrentPage == WorkspacePage.Extraction, "提取入口仍指向资源库");
                Pump(window.ScanFolderAsync(layerGame)); window.SetOutputFolder(chosenParent);
                var source = ((System.Windows.Controls.TextBlock)window.FindName("SourceLabel")).Text;
                Click("ExtractButton"); Click("NavLibrary");
                Check(window.CurrentPage == WorkspacePage.Extraction, "提取运行中不应切走任务页");
                UntilIdle(window); Click("NavLibrary");
                Check(window.CurrentPage == WorkspacePage.Library, "提取完成后应能返回资源库");
                Check(((System.Windows.Controls.ItemsControl)window.FindName("RecentItems")).Items.Count == 1, "提取结果未自动加入记录");
                Check(window.CurrentSession == null, "资源库等待提取结束后仍保留了完整项目");
                var recent = (RecentProject)((System.Windows.Controls.ItemsControl)window.FindName("RecentItems")).Items[0];
                var extracted = recent.Root; var planned = window.PlannedOutputFolder;
                var detail = ((System.Windows.Controls.TextBlock)window.FindName("ProgressDetail")).Text;
                Click("NavExtraction");
                Check(window.CurrentPage == WorkspacePage.Extraction && window.PlannedOutputFolder == planned &&
                    ((System.Windows.Controls.TextBlock)window.FindName("SourceLabel")).Text == source &&
                    ((System.Windows.Controls.TextBlock)window.FindName("ProgressDetail")).Text == detail &&
                    ((System.Windows.Controls.Border)window.FindName("TaskResultPanel")).Visibility == System.Windows.Visibility.Visible,
                    "返回提取页面重新扫描或丢失任务状态");
                Check((string?)((System.Windows.Controls.Button)window.FindName("NavExtraction")).Tag == "selected" &&
                    (string?)((System.Windows.Controls.Button)window.FindName("NavLibrary")).Tag == "", "侧栏高亮没有跟随页面");
                Pump(window.OpenProjectAsync(boundProject!.Root));
                Check(window.CurrentPage == WorkspacePage.Results && window.CurrentSession?.Root == boundProject.Root, "记录未打开对应结果");
                Click("NavExtraction");
                Check(window.CurrentSession == null && window.PlannedOutputFolder == planned &&
                    ((System.Windows.Controls.TextBlock)window.FindName("SourceLabel")).Text == source, "浏览其他记录改变了提取任务");
                Click("ViewTaskResultButton"); UntilIdle(window);
                Check(window.CurrentPage == WorkspacePage.Results && window.CurrentSession?.Root == extracted, "查看结果打开了其他项目");
                Click("NavLibrary"); Check(window.CurrentPage == WorkspacePage.Library, "资源库应返回记录列表");
                Click("NavHelp"); Check(window.CurrentPage == WorkspacePage.Help &&
                    (string?)((System.Windows.Controls.Button)window.FindName("NavHelp")).Tag == "selected", "说明页高亮错误");
                Click("NavExtraction"); Check(window.PlannedOutputFolder == planned, "跨页面改变了输出路径");
            }
            finally { window.Close(); }
        });
        Test("资源库兼容旧记录并保留超过十二项且重启恢复", () => {
            var settings = Path.Combine(Root, "资源库持久化", "settings.json");
            DataJson.Save(settings, new UserSettings { Recent = [new RecentProject {
                Root = boundProject!.Root, Title = "旧版已有记录", Subtitle = "旧版记录内容" }] });
            var window = new MainWindow(false, settings);
            string recordToOpen = "";
            try
            {
                var items = (System.Windows.Controls.ItemsControl)window.FindName("RecentItems");
                Check(items.Items.Count == 1 && ((RecentProject)items.Items[0]).Title == "旧版已有记录", "旧版本记录丢失");
                for (var i = 0; i < 14; i++)
                {
                    var folder = Path.Combine(Root, "记录样例", "游戏" + i.ToString("D2")); Directory.CreateDirectory(folder);
                    DataJson.Save(Path.Combine(folder, "bluebox.project.json"), new ProjectDocument {
                        Title = "历史游戏" + i.ToString("D2"), Engine = "测试样例", SourceRoot = folder,
                        Status = "提取完成" });
                    Pump(window.OpenProjectAsync(folder)); if (i == 7) recordToOpen = folder;
                }
                Check(items.Items.Count == 15, "资源库不应截断为最近十二项");
                var search = (System.Windows.Controls.TextBox)window.FindName("LibrarySearchBox");
                search.Text = "历史游戏07"; Check(items.Items.Count == 1, "记录搜索错误");
                search.Text = ""; Check(items.Items.Count == 15, "清除搜索后记录未恢复");
            }
            finally { window.Close(); }
            var reopened = new MainWindow(false, settings);
            try
            {
                var items = (System.Windows.Controls.ItemsControl)reopened.FindName("RecentItems");
                Check(reopened.CurrentPage == WorkspacePage.Library && items.Items.Count == 15, "重启后没有恢复完整记录");
                ((System.Windows.Controls.TextBox)reopened.FindName("LibrarySearchBox")).Text = "历史游戏07";
                var visual = (System.Windows.FrameworkElement)reopened.FindName("RootVisual");
                visual.Width = 1320; visual.Height = 840; visual.Measure(new System.Windows.Size(1320,840));
                visual.Arrange(new System.Windows.Rect(0,0,1320,840)); visual.UpdateLayout();
                System.Windows.Controls.Button? FindButton(System.Windows.DependencyObject current) {
                    if (current is System.Windows.Controls.Button button && button.Tag is string path && path == recordToOpen) return button;
                    for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) {
                        var found = FindButton(VisualTreeHelper.GetChild(current,i)); if (found != null) return found;
                    }
                    return null;
                }
                var recordButton = FindButton(items); Check(recordButton != null, "记录卡片未生成");
                recordButton!.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); UntilIdle(reopened);
                Check(reopened.CurrentPage == WorkspacePage.Results && reopened.CurrentSession?.Root == recordToOpen, "点击记录没有打开对应项目");
            }
            finally { reopened.Close(); }
        });


        LibraryRecordTests.Run(Root, game, Test, Pump, UntilIdle);
        Test("资源页 PNG 预览与旧项目补转按钮", () => {
            var window = new MainWindow(true,Path.Combine(Root,"PGD界面","settings.json"));
            try
            {
                var project=Path.Combine(Root,"PGD功能样例","自动转换结果");
                Pump(window.OpenProjectAsync(project));
                var convert=(System.Windows.Controls.Button)window.FindName("ConvertPgdButton");
                Check(convert.IsEnabled&&convert.Visibility==System.Windows.Visibility.Visible,"原生PGD项目没有补转入口");
                convert.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                var library=(System.Windows.Controls.Button)window.FindName("NavLibrary");
                library.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(!library.IsEnabled&&window.CurrentPage==WorkspacePage.Results,"PGD 转换期间切出了当前项目");
                UntilIdle(window); library.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Check(window.CurrentPage==WorkspacePage.Library,"PGD 转换完成后未恢复资源库入口");
                Pump(window.OpenProjectAsync(project));
                Check(window.CurrentSession?.Document.PgdConverted==3&&window.CurrentSession.Document.PgdFailed==0,"界面补转未完成");
                ((System.Windows.Controls.TextBox)window.FindName("SearchBox")).Text=".png";
                Task022BrowseTests.WaitFor(() => ((System.Windows.Controls.ListBox)window.FindName("AssetList")).Items.Count == 3);
                Check(((System.Windows.Controls.ListBox)window.FindName("AssetList")).Items.Count==3,"转换后的PNG文件名不能搜索");
                ((System.Windows.Controls.ListBox)window.FindName("AssetList")).SelectedIndex=0;
                Check(((System.Windows.Controls.TextBlock)window.FindName("PreviewTitle")).Text.EndsWith(".png")&&
                    ((System.Windows.Controls.Image)window.FindName("PreviewImage")).Source!=null,"资源页没有显示转换后的PNG");
                var session=window.CurrentSession!;session.Document.Imported=true;window.DisplaySession(session);
                Check(!convert.IsEnabled&&convert.Visibility==System.Windows.Visibility.Collapsed,"只读导入结果不应写入PNG");
            }
            finally {window.Close();}
        });

        RecognitionTextTests.RunUi(Test, Pump, UntilIdle);
        CoverageTests.RunUi(Root, Test, UntilIdle);
        BurikoEvidenceTests.RunUi(Root, Test, UntilIdle);
        LiveMakerScriptTests.RunUi(Root, Test, UntilIdle);
        VideoUiTests.Run(Root, Test);
        ChinesePatchTests.Run(Root, Test);
        DeclaredPatchTests.Run(Root, Test);
        PatchOutputEvidenceTests.Run(Root, Test);
        Xp3MountedPatchTests.Run(Root, Test);
        KagStructuralAlignmentTests.Run(Root, Test);
        NnnLocalizationTests.Run(Root, Test);
        CrossVoiceTests.Run(Root, Test);
        E5PatchTests.Run(Root,Test);
        Task022RepositoryTests.Run(Root, Test);
        Task022BrowseTests.Run(Root, Test);
        Task022ErrorTests.Run(Root, Test);
        RunTask023();
        RunTask024();
        RunTask025();
        RunTask026();
        RunTask027();
        RunTask028();
        RunTask029();
        RunTask030();
        RunTask031();
        RunTask032();
        RunTask033();
        RunTask034();
        RunTask035();
        RunTask036();
        RunTask037();
        RunTask038();
        RunTask039();
        RunTask039b();
        RunTask040();
        RunTask041();
        RunTask042();
        RunTask043();
        RunTask044();
        RunTask045();
        RunTask046();
        RunTask048();
        RunTask049();
        RunTask050();
        RunTask051();
        RunTask052();
        RunTask053();
        RunTask054();
        RunTask055();
        RunTask056();
        RunTask057();
        RunTask058();
        RunTask059();
        RunTask060();
        RunTask061();
        RunTask062();
        RunTask063();
        RunTask064();
        RunTask065();
        RunTask066();
        RunTask067();
        RunTask068();
        RunTask069();
        RunTask070();
        RunTask071();
        RunTask072();
        RunTask073();
        RunTask074();
        Task076Tests.Run(Root, Test);
        Task077Tests.Run(Root, Test);
        RunTask078();
        RunTopicA("--check-topic-a");
        RunTopicB("--check-topic-b");
        TopicCConsentTests.Run(Root, Test);
        TopicCIsolationTests.Run(Root, Test);
        TopicCEditionInventoryTests.Run(Root, Test);
        TopicCCompatTests.Run(Root, Test);
        TopicCExtractTests.Run(Path.Combine(Root, "c05"), Test);
        TopicCComposeTests.Run(Path.Combine(Root, "c06"), Test);
        TopicCIntakeTests.Run(Path.Combine(Root, "c07"), Test);
        RunFlow("--check-flow");
        return WriteReport();
    }
    private static void RunTask023()
    {
        Task023UnityFsTests.Run(Root, Test);
        Task023UnityObjectsTests.Run(Root, Test);
        Task023Fsb5Tests.Run(Root, Test);
        Task023MetaTests.Run(Root, Test);
    }

    private static void RunTask024()
    {
        Task024UnityTextTests.Run(Root, Test);
        Task024RenpyCompiledTests.Run(Root, Test);
        Task024DropSyntaxTests.Run(Root, Test);
        Task024ProjectTests.Run(Root, Test);
    }

    private static void RunTask025()
    {
        Task025RenpyCompiledTests.Run(Root, Test);
        Task025UnityManagedTests.Run(Root, Test);
        Task025UnitySpeakerTests.Run(Root, Test);
        Task025SpeakerUiTests.Run(Root, Test);
    }

    private static void RunTask026()
    {
        Task026ClassificationTests.Run(Root, Test);
        Task026KagTests.Run(Root, Test);
        Task026PsbTests.Run(Root, Test);
        Task026DynamicPortraitTests.Run(Root, Test);
        Task026UiAudit.RunTests(Root, Test);
    }

    private static void RunTask027()
    {
        Task027PipelineTests.Run(Root, Test);
        Task027CxProfilesTests.Run(Root, Test);
        Task027PsbComposerTests.Run(Root, Test);
        Task027UiAudit.RunTests(Root, Test);
    }

    private static void RunTask028()
    {
        Task028PoseTests.Run(Test);
        Task028PoseVariableTests.Run(Test);
        Task028RasterizerTests.Run(Test);
        Task028MeshTransformTests.Run(Root,Test);
        Task028StencilTests.Run(Root,Test);
        Task028ComposerTests.Run(Root,Test);
        Task027UiAudit.RunSwitchingTest(Root,Test);
    }

    private static void RunTask029()
    {
        Task029CliTests.Run(Root, Test);
        Task029DecodeTests.Run(Root, Test);
        Task029ModelRemovalTests.Run(Root, Test);
    }

    private static void RunTask030()
    {
        Task030RulesTests.Run(Root, Test);
        Task030IntakeTests.Run(Root, Test, Pump);
        Task030PatchTests.Run(Root, Test);
        Task030SettingsTests.Run(Root, Test);
    }

    private static void RunTask031()
    {
        Task031McpTests.Run(Root, Test);
        Task031WorkbenchTests.Run(Root, Test, Pump);
    }

    private static void RunTask032()
    {
        Task032WorkspaceTests.Run(Root, Test);
        Task032ExtractionTests.Run(Root, Test);
        Task032SkillTests.Run(Test);
    }

    private static void RunTask033()
    {
        Task033Xp3Tests.Run(Root, Test);
        Task033AtriMediaTests.Run(Root, Test);
        Task033OtherReaderTests.Run(Root, Test);
    }

    private static void RunTask034()
    {
        Task034IntakeTests.Run(Root, Test);
        Task034MediaTests.Run(Root, Test);
        Task034ReaderTests.Run(Root, Test);
        Task034RecheckTests.Run(Root, Test, UntilIdle);
    }

    private static void RunTask035()
    {
        Task035ParserTests.Run(Root, Test);
        Task035OrganizerTests.Run(Root, Test);
        Task035DesktopTests.Run(Root, Test, Pump);
    }

    private static void RunTask036()
    {
        // Core tests synchronously join their async fixtures. Keep the dispatcher for the window tests.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task036StorageTests.Run(Root, Test);
            Task036EngineTests.Run(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task036DesktopTests.Run(Root, Test, Pump);
    }

    private static void RunTask037()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task037Phase2Tests.RunCore(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task037Phase2Tests.RunDesktop(Root, Test, Pump);
    }

    private static void RunTask038()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task038LocalEngineTests.RunCore(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task038LocalEngineTests.RunDesktop(Root, Test, Pump);
    }

    private static void RunTask039()
    {
        Task039StandParserTests.Run(Root, Test);
        Task039CoreCompositionTests.Run(Root, Test);
        Task039PortraitWorkbenchTests.Run(Root, Test, Pump);
    }

    private static void RunTask039b()
    {
        Task039bPbdCodecTests.Run(Root, Test);
        Task039bStandPresetTests.Run(Root, Test);
        Task039bPortraitPbdTests.Run(Root, Test);
        Task039bPortraitWorkbenchTests.Run(Root, Test, Pump);
    }

    private static void RunTask040()
    {
        Task040BatchPlanningTests.Run(Root, Test);
        Task040BatchExecutionTests.Run(Root, Test);
        Task040BatchPortraitTests.Run(Root, Test);
        Task040FreeModeTests.Run(Root, Test, Pump);
        Task040PortraitBatchWindowTests.Run(Root, Test, Pump);
    }

    private static void RunTask041()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task041DownloaderTests.Run(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task041LocalEngineUiTests.Run(Root, Test, Pump);
        Task041PortraitAndSettingsTests.Run(Root, Test, Pump);
        Task041MainWindowTests.Run(Root, Test, Pump);
    }

    private static void RunTask042()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task042MemoryTests.Run(Root, Test);
            Task042TranslationTests.Run(Root, Test);
            Task042SubprocessTests.Run(Root, Test);
            Task042PerformanceAndReliabilityTests.RunCore(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task042DesktopTests.Run(Root, Test, Pump);
        Task042PerformanceAndReliabilityTests.RunDesktop(Root, Test, Pump);
    }

    private static void RunTask043()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task043EngineProbeTests.Run(Root, Test);
            Task043EndpointKeyTests.RunCore(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task043EndpointKeyTests.RunDesktop(Root, Test, Pump);
        Task043LocalEngineLinkageTests.Run(Root, Test, Pump);
    }

    private static void RunTask044()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task044UpdateTransportTests.Run(Root, Test);
            Task044PortableUpdateTests.Run(Root, Test);
            Task044AppUpdateTests.RunSettings(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task044AppUpdateTests.RunDesktop(Root, Test, Pump);
    }

    private static void RunTask045()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task045EngineUpdateHardeningTests.Run(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunTask046()
    {
        Task046UiAndSingleInstanceTests.Run(Root, Test);
    }

    private static void RunTask048()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task048HardeningTests.RunCore(Root, Test);
            Task048ExtractionTests.Run(Root, Test);
            Task048McpTests.Run(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task048HardeningTests.RunDesktop(Root, Test, Pump);
        Task048CompositionTests.Run(Root, Test, Pump);
    }

    private static void RunTask049()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task049Xp3BudgetTests.Run(Root, Test);
            Task049UnityLargeBlockTests.Run(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task049DesktopOptimizationTests.Run(Root, Test, Pump);
        Task049RulesAndPathsTests.Run(Root, Test, Pump);
    }

    private static void RunTask050()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task050ArchiveTests.Run(Root, Test);
            Task050StoreTests.Run(Root, Test);
            Task050FallbackTests.Run(Root, Test);
            Task050LocalEngineProtocolTests.Run(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunTask051() => Task051LocalEngineUiTests.Run(Root, Test, Pump);

    private static void RunTask052()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task052LineageTests.Run(Root, Test);
            Task052ScanTests.Run(Root, Test);
            Task052ProtocolTests.Run(Root, Test);
            Task052LocalEngineV2Tests.Run(Root, Test);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Task051LocalEngineUiTests.RunReviewedConfirmationTest(Root, Test, Pump);
    }

    private static void RunTask053() => Task053LocalEngineUiV2Tests.Run(Root, Test, Pump);
    private static void RunTask054() => Task054PostFieldTestFixTests.Run(Root, Test, Pump);

    private static void RunTask055()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task055TelemetryCoreTests.Run(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunFlow(string mode)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "tool-flow")).FullName;
        if (mode is "--check-flow" or "--check-flow1") FlowDiscoveryTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow1") R4CandidateTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow1") ResultLayoutTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow2") ToolGuidanceTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow2") R4SearchTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow3") FlowMediaTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow4") FlowQualityTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow3") R4ProbeTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow3") R4MediaTests.Run(dir, Test);
        if (mode is "--check-flow" or "--check-flow4") R4MappingTests.Run(dir, Test);
    }

    private static void RunTopicB(string mode)
    {
        bool all = mode == "--check-topic-b";
        if (all || mode == "--check-b-media") TopicBMediaTests.Run(Root, Test);
        if (all || mode == "--check-b-diagnostics") TopicBDiagnosticTests.Run(Root, Test);
        if (all || mode == "--check-b-text") TopicBTextTests.Run(Root, Test);
        if (all || mode is "--check-b-diagnostics" or "--check-b-feedback") TopicBFeedbackTests.Run(Root, Test);
        if (all || mode == "--check-b-resume") {
            TopicBPathsTests.Run(Root, Test);
            TopicBResumeTests.Run(Root, Test);
            TopicBTransportTests.Run(Root, Test);
            if (mode == "--check-b-resume") CoverageTests.RunUi(Root, Test, UntilIdle);
        }
    }

    private static void RunTopicA(string mode)
    {
        bool all = mode == "--check-topic-a";
        if (all || mode == "--check-a1") ToolLibraryTests.RunStore(Root, Test);
        if (all || mode == "--check-a2") ToolLibraryTests.RunSearch(Root, Test);
        if (all || mode == "--check-a3") ToolLibraryDesktopTests.Run(Root, Test);
        if (all || mode == "--check-a4") CommunityToolTests.Run(Root, Test);
        if (all || mode == "--check-a5") TopicAAgentTests.Run(Test, Root);
        if (all || mode == "--check-a6") CompatibilityLibraryTests.Run(Test);
    }
    private static void RunTask078()
    {
        Task078ProposalTests.Run(Root, Test);
        Task078DeliveryTests.Run(Root, Test);
        Task078DesktopTests.Run(Root, Test);
    }

    private static void RunTask056() => Task056TelemetryUiTests.Run(Root, Test, Pump);
    private static void RunTask057() => Task057TelemetryRecipeAndTitleTests.Run(Root, Test, Pump);
    private static void RunTask058() => Task058CoExtractShareGuidanceTests.Run(Root, Test);
    private static void RunTask059() => Task059TelemetryOutboxUxAndReliabilityTests.Run(Root, Test, Pump);
    private static void RunTask060() => Task060SubmissionModeTests.Run(Root, Test, Pump);
    private static void RunTask061() => Task061CpkTelemetryCoverageAndFallbackTests.Run(Root, Test, Pump);
    private static void RunTask062() => Task062InspectAndProbeTests.Run(Root, Test);
    private static void RunTask063()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { Task063DecodeAndDeclarativeCompressionTests.Run(Root, Test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunTask064() => Task064LocalEngineDryRunTests.Run(Root, Test);

    private static void RunTask065() => Task065VoiceAlignmentTests.Run(Root, Test);

    private static void RunTask066() => Task066CoExtractionHardeningTests.Run(Root, Test);

    private static void RunTask067() => Task067Xp3ModernTests.Run(Root, Test);

    private static void RunTask068() => Task068Xp3Tests.Run(Root, Test);

    private static void RunTask069() => Task069DiscTests.Run(Root, Test);

    private static void RunTask070() => Task070DiscTests.Run(Root, Test);

    private static void RunTask071()
    {
        Task071DiscTests.Run(Root, Test);
        Task071MusicaTests.Run(Root, Test);
        Task071FormatsATests.Run(Root, Test);
        Task071FormatsBTests.Run(Root, Test);
    }

    private static void RunTask072()
    {
        var work = Path.Combine(Root, "task072");
        Task072InterheartTests.Run(Directory.CreateDirectory(Path.Combine(work, "interheart")).FullName, Test);
        Task072VoiceTests.Run(Directory.CreateDirectory(Path.Combine(work, "voice")).FullName, Test);
        Task072CoverageTests.Run(Directory.CreateDirectory(Path.Combine(work, "coverage")).FullName, Test);
    }

    private static void RunTask073(string mode = "--check-task073")
    {
        _ = DataJson.Japanese;
        string work = Directory.CreateDirectory(Path.Combine(Root, "task073")).FullName;
        if (mode is "--check-task073" or "--check-task073-a") Task073BatchATests.Run(work, Test);
        if (mode is "--check-task073" or "--check-task073-b") Task073UnrealTests.Run(work, Test);
        if (mode is "--check-task073" or "--check-task073-c")
        {
            Task073SrpgPgmmTests.Run(work, Test);
            Task073ClickteamGameCreatorTests.Run(work, Test);
        }
    }

    private static void RunTask074(string mode = "--check-task074")
    {
        _ = DataJson.Japanese;
        string work = Directory.CreateDirectory(Path.Combine(Root, "task074")).FullName;
        if (mode is "--check-task074" or "--check-task074-a")
        {
            Task074SevenZipTests.Run(work, Test);
            Task074CabinetTests.Run(work, Test);
            Task074PyInstallerTests.Run(work, Test);
        }
        if (mode is "--check-task074" or "--check-task074-b")
        {
            Task074SwfTests.Run(work, Test);
            Task074IcnsJpegTests.Run(work, Test);
        }
        if (mode is "--check-task074" or "--check-task074-c") Task074MusicTests.Run(work, Test);
    }

    private static int WriteReport()
    {
        var failed = Results.Count(r => JsonSerializer.Serialize(r).Contains("\"passed\":false"));
        DataJson.Save(Path.Combine(Root, "测试报告.json"), new { tests = Results.Count, passed = Results.Count - failed, failed, blocked = blockedCount, blockedDependency, results = Results });
        return failed == 0 ? 0 : 1;
    }
    private static void Pump(Task pending)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = pending.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
        System.Windows.Threading.Dispatcher.PushFrame(frame); pending.GetAwaiter().GetResult();
    }
    private static void UntilIdle(MainWindow window)
    {
        if (window.CanStartAction) return;
        var frame = new System.Windows.Threading.DispatcherFrame();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => { if (window.CanStartAction || watch.Elapsed > TimeSpan.FromSeconds(30)) frame.Continue = false; };
        timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame); timer.Stop();
        Check(window.CanStartAction, "操作未在时限内结束");
    }
    private static byte[] Encrypt(byte[] plain, bool compressed)
    {
        byte[] payload = plain;
        if (compressed) { using var m = new MemoryStream(); using (var z = new ZLibStream(m, CompressionMode.Compress, true)) z.Write(plain); payload = m.ToArray(); }
        const uint key = 0x13579BDF; var result = new byte[payload.Length + 8];
        Encoding.ASCII.GetBytes(compressed ? "EENZ" : "EENC").CopyTo(result, 0); BitConverter.GetBytes(key ^ 0xDEADBEEF).CopyTo(result, 4);
        for (var i = 0; i < payload.Length; i++) result[i + 8] = (byte)(payload[i] ^ (byte)(key >> ((i & 3) * 8)));
        return result;
    }
    private static byte[] TestBmp()
    {
        byte[] bmp = new byte[58];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), 4);
        bmp[54] = 0x11; bmp[55] = 0x22; bmp[56] = 0x33;
        return bmp;
    }
    private static byte[] TestTlg5()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, true);
        writer.Write("TLG5.0\0raw\x1a"u8);
        writer.Write((byte)3);
        writer.Write(1);
        writer.Write(1);
        writer.Write(1);
        writer.Write(18);
        foreach (byte value in new byte[] { 0, 0, 255 })
        {
            writer.Write((byte)1);
            writer.Write(1);
            writer.Write(value);
        }
        return stream.ToArray();
    }
    private static byte[] TestPola()
    {
        byte[] gr2 = new byte[64];
        "GR2_"u8.CopyTo(gr2);
        BinaryPrimitives.WriteUInt16LittleEndian(gr2.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(gr2.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(gr2.AsSpan(12), 4);
        gr2[16] = 0x10; gr2[17] = 0x20; gr2[18] = 0x30; gr2[19] = 0xff;
        byte[] packed = PolaLiteralPack(gr2);
        byte[] pola = new byte[20 + packed.Length];
        "*Pola"u8.CopyTo(pola);
        "*  "u8.CopyTo(pola.AsSpan(5));
        BinaryPrimitives.WriteInt32LittleEndian(pola.AsSpan(8), gr2.Length);
        packed.CopyTo(pola, 20);
        return pola;
    }
    private static byte[] PolaLiteralPack(byte[] plain)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, true);
        int at = 0;
        int first = Math.Min(15, plain.Length);
        writer.Write(ushort.MaxValue);
        writer.Write(plain, at, first); at += first;
        while (at < plain.Length)
        {
            writer.Write(ushort.MaxValue);
            int count = Math.Min(16, plain.Length - at);
            writer.Write(plain, at, count); at += count;
        }
        return stream.ToArray();
    }
    private static void WriteArdRecord(byte[] data, int offset, string name, int payload, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)payload);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 4), (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 8), (uint)length);
        DataJson.Japanese.GetBytes(name).CopyTo(data.AsSpan(offset + 12));
    }
    public static void Pack(string path, List<(string Name, byte[] Data)> entries)
    {
        var size = 0x804 + entries.Count * 40 + entries.Sum(e => e.Data.Length) + 8;
        var b = new byte[size]; "PAC "u8.CopyTo(b); BitConverter.GetBytes(entries.Count).CopyTo(b, 8);
        var offset = 0x804 + entries.Count * 40;
        for (var i = 0; i < entries.Count; i++)
        {
            var p = 0x804 + i * 40; DataJson.Japanese.GetBytes(entries[i].Name).CopyTo(b, p);
            BitConverter.GetBytes(entries[i].Data.Length).CopyTo(b, p + 32); BitConverter.GetBytes(offset).CopyTo(b, p + 36);
            entries[i].Data.CopyTo(b, offset); offset += entries[i].Data.Length;
        }
        uint sum = 0; unchecked { for (var i = 0; i < b.Length - 8; i++) sum += b[i]; }
        BitConverter.GetBytes(sum).CopyTo(b, b.Length - 8); "EOF "u8.CopyTo(b.AsSpan(b.Length - 4));
        File.WriteAllBytes(path, b);
    }
    private static string CreateFixture(string root)
    {
        var text = new MemoryStream(); var w = new BinaryWriter(text); w.Write("_TEXT_LIST__"u8); w.Write(3);
        var offsets = new List<int>();
        foreach (var s in new[] { "テスト", "これは試験です。", "青い空が見える。" })
        { offsets.Add((int)text.Position); w.Write(offsets.Count - 1); w.Write(DataJson.Japanese.GetBytes(s)); w.Write((byte)0); }
        var file = new MemoryStream(); var f = new BinaryWriter(file); f.Write("_FILE_LIST__"u8); f.Write(2);
        f.Write(Encoding.ASCII.GetBytes(new string('*', 32))); var name = new byte[32]; Encoding.ASCII.GetBytes("VO01_0001").CopyTo(name, 0); f.Write(name);
        var code = new MemoryStream(); var c = new BinaryWriter(code); c.Write("Sv20"u8); c.Write(0); c.Write(0);
        void Push(int value) { c.Write(0x1001F); c.Write(value); }
        void Call(int value) { c.Write(0x10017); c.Write(value); c.Write(0); }
        Push(0); Push(offsets[1]); Push(offsets[0]); Push(1); Call(0x20002);
        Push(0); Push(offsets[2]); Push(0x0FFFFFFF); Push(0x0FFFFFFF); Call(0x20002);
        Push(unchecked((int)0x80000001)); Call(0x60002);
        var entries = new List<(string, byte[])> { ("TEXT.DAT", text.ToArray()), ("FILE.DAT", file.ToArray()), ("SCRIPT.SRC", code.ToArray()), ("VO01_0001.WAV", DemoData.Tone()) };
        var pgd = new byte[48]; "PGD3"u8.CopyTo(pgd); Encoding.ASCII.GetBytes("BASE.PGD").CopyTo(pgd, 14); BitConverter.GetBytes((ushort)1).CopyTo(pgd, 8); BitConverter.GetBytes((ushort)1).CopyTo(pgd, 10);
        entries.Add(("EV001A02.PGD", pgd));
        for (var i = 0; i < 32; i++) entries.Add(("note" + i.ToString("D2") + ".txt", Encoding.UTF8.GetBytes("fixture " + i)));
        var path = Path.Combine(root, "data.pac"); Pack(path, entries);
        File.WriteAllBytes(Path.Combine(root, "game.exe"), "MZ"u8.ToArray()); File.WriteAllBytes(Path.Combine(root, "config.exe"), "MZ"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(root, "save")); File.WriteAllBytes(Path.Combine(root, "save", "bad.pac"), [1,2,3]);
        return path;
    }
}
