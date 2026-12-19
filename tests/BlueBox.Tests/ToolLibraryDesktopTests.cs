using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class ToolLibraryDesktopTests
{
    private const string Script = "# analyse only\nprint('test')\n";
    private static LibraryTool Card => new("sprite-map", "差分图层清单", "image",
        "整理差分图与底图的关联记录。", "python3", "python sprite_map.py input.json",
        ["差分", "layer map"], [".png"], [], ["mock"], ["pillow"], "使用三份合成记录核对。");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("A3 desktop opens details on demand, isolates official cards, restores backups and rejects stale edits", () =>
        {
            using var ui = new Fixture(root, "tools-ui", Script);
            var panel = ui.Panel;
            Require(panel.ToolScript.Text.Length == 0 && panel.ToolList.Items.Count > 1 &&
                !ui.Window.CoLocalEngineLibrary.IsVisible && !ui.Window.CoIssueLibrary.IsVisible &&
                !ui.Window.CoExtractWorkbench.IsVisible, "Tool tab leaked another page or eagerly read a script.");
            panel.UseSemantic.IsChecked = false;
            panel.ToolSearch.Text = "voice-align";
            Click(panel.FindTools);
            ui.Ready();
            ui.SelectFirst();
            Require(panel.ToolMeta.Text.Contains("voice-align") && panel.ToolUsage.Text.Length > 0 &&
                !panel.LocalActions.IsVisible && !panel.SourceCode.IsVisible && panel.ToolScript.Text.Length == 0,
                "Official tool was mutable or missing.");
            panel.ToolSearch.Clear();
            panel.ToolSource.SelectedIndex = 2;
            ui.Ready();
            Require(panel.ToolList.Items.Count == 1, "Local filtering failed.");
            ui.SelectFirst();
            Require(panel.LocalActions.IsVisible && !panel.RestoreTool.IsEnabled && panel.ToolScript.IsReadOnly &&
                panel.ToolScript.Text.Contains("analyse only") && panel.ToolHints.Text.Contains("pillow") &&
                panel.ToolVerification.Text.Contains("三份"), "Incomplete local detail.");
            string export = Path.Combine(ui.Home, "tool.json");
            panel.ChooseExportPath = _ => export;
            Click(panel.ExportTool);
            ui.Ready();
            Require(File.Exists(export) && DataJson.Load<ToolDetails>(export).Script == Script,
                "Exported script is incomplete. " + panel.ToolNotice.Text);
            ui.Library.Save(Card, "print('update')", 1);
            panel.ConfirmChange = _ => true;
            Click(panel.DeleteTool);
            ui.Ready();
            Require(ui.Library.Get(Card.Id).Revision == 2 && panel.ToolNotice.IsVisible, "Concurrent update was overwritten.");
            Click(panel.RefreshTools);
            ui.Ready();
            ui.SelectFirst();
            Require(panel.RestoreTool.IsEnabled, "Missing backup.");
            ui.Screenshot();
            Click(panel.RestoreTool);
            ui.Ready();
            Require(ui.Library.Get(Card.Id) is { Revision: 3, Script: Script }, "Backup restore failed.");
            panel.ConfirmChange = _ => false;
            Click(panel.DeleteTool);
            ui.Ready();
            Require(ui.Library.Get(Card.Id).Revision == 3, "Cancellation removed the tool.");
            panel.ConfirmChange = _ => true;
            Click(panel.DeleteTool);
            ui.Ready();
            Require(panel.NoTools.IsVisible && panel.ToolList.Items.Count == 0 && panel.ToolScript.Text == "",
                "Delete left a stale script or list row.");
            Click(ui.Window.CoExtractIssuesTab);
            Require(!panel.IsVisible && ui.Window.CoIssueLibrary.IsVisible &&
                !Equals(ui.Window.CoExtractToolsTab.Tag, "selected"), "Feedback and tools occupy the same tab.");
        });

        test("A4 desktop requires both confirmations, offline export and private single-event receipt use the reviewed bytes", () =>
        {
            using var ui = new Fixture(root, "tool-submission-ui", Script);
            ui.Local();
            var relay = new FakeRelay();
            ui.Window.CreateTelemetryHandler = () => relay;
            ui.Review(ui.Panel.SubmitTool, "确认加入发件箱", accept: false);
            ui.Ready();
            Require(ui.Outbox.ListPending().Count == 0 && relay.Calls == 0, "Cancelling review enqueued or sent code.");
            string approved = ui.Review(ui.Panel.SubmitTool, "确认加入发件箱", accept: true);
            ui.Ready();
            var item = ui.Outbox.ListPending().Single();
            Require(ui.Outbox.ReadPendingJson(item.EventId) == approved && relay.Calls == 0, "Wrong reviewed payload or auto-send.");
            Click(ui.Panel.ToolOutboxButton);
            var queue = ui.Window.TelemetrySettingsView;
            ui.Wait(() => queue.SendToolButton.IsEnabled && queue.SendToolButton.IsVisible, "Tool outbox selection");
            Require(!queue.FlushTelemetryButton.IsVisible && !queue.ExportTelemetryButton.IsVisible &&
                queue.ToolPostHint.IsVisible && queue.DeleteTelemetryButton.IsEnabled, "Batch actions are available for code.");
            string exported = Path.Combine(ui.Home, "post.json");
            queue.ChooseTelemetryExportPath = () => exported;
            Click(queue.ExportToolPostButton);
            ui.Wait(() => queue.ExportToolPostButton.IsEnabled, "Tool export");
            Require(File.Exists(exported) && File.ReadAllText(exported) == approved && relay.Calls == 0,
                "Manual export sent or modified the post.");
            ui.Review(queue.SendToolButton, "确认发送此投稿", accept: false);
            ui.Wait(() => queue.SendToolButton.IsEnabled, "Send cancellation");
            Require(relay.Calls == 0 && ui.Outbox.ListPending().Count == 1, "Cancelled send transmitted code.");
            ui.Library.Save(Card, "print('newer')", 1);
            string sent = ui.Review(queue.SendToolButton, "确认发送此投稿", accept: true);
            ui.Wait(() => queue.TelemetryPendingList.Items.Count == 0 && queue.RefreshTelemetryButton.IsEnabled, "Delivery");
            Require(approved == sent && relay.Calls == 2 && relay.Body == approved &&
                queue.TelemetryStatusText.Text.Contains("私密审核"), "Submitted data differs from the reviewed revision.");
        });

        test("A4 desktop oversized preview can export complete code without queueing or sending", () =>
        {
            string script = string.Concat(Enumerable.Repeat("# sprite layout check\n", 1750));
            using var ui = new Fixture(root, "tool-oversize-ui", script);
            ui.Local();
            string path = Path.Combine(ui.Home, "offline.json");
            ui.Panel.ChooseExportPath = _ => path;
            string json = ui.Review(ui.Panel.SubmitTool, "离线导出", accept: true);
            ui.Ready();
            using var doc = JsonDocument.Parse(json);
            Require(File.Exists(path) && File.ReadAllText(path) == json &&
                doc.RootElement.GetProperty("payload").GetProperty("script").GetString() == script &&
                ui.Outbox.ListPending().Count == 0, "Oversize fallback truncated the script or enqueued it.");
        });

        test("A4 desktop rejects changed revisions and withdraws queued tools without deleting local code", () =>
        {
            using var ui = new Fixture(root, "tool-withdraw-ui", Script);
            ui.Local();
            var relay = new FakeRelay();
            ui.Window.CreateTelemetryHandler = () => relay;
            ui.Review(ui.Panel.SubmitTool, "确认加入发件箱", accept: true,
                beforeConfirm: () => ui.Library.Save(Card, "print('changed')", 1));
            ui.Ready();
            Require(ui.Outbox.ListPending().Count == 0 && ui.Panel.ToolNotice.Text.Contains("重新预览"),
                "Review was granted to a changed revision.");
            Click(ui.Panel.RefreshTools);
            ui.Ready();
            ui.Review(ui.Panel.SubmitTool, "确认加入发件箱", accept: true);
            ui.Ready();
            Click(ui.Panel.ToolOutboxButton);
            var queue = ui.Window.TelemetrySettingsView;
            ui.Wait(() => queue.SendToolButton.IsEnabled && queue.SendToolButton.IsVisible, "Open queue");
            Click(queue.DeleteTelemetryButton);
            ui.Wait(() => queue.TelemetryPendingList.Items.Count == 0 && queue.RefreshTelemetryButton.IsEnabled, "Withdraw");
            Require(ui.Outbox.ListPending().Count == 0 && ui.Library.Get(Card.Id).Revision == 2 && relay.Calls == 0,
                "Withdrawing a tool deleted local code or submitted it.");
        });
    }

    private static void Click(Button button)
    {
        Require(button.IsVisible && button.IsEnabled, $"Unavailable action {button.Name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        button.UpdateLayout();
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string Home;
        internal readonly MainWindow Window;
        internal readonly ToolLibrary Library;
        internal readonly TelemetryOutbox Outbox;
        internal ToolLibraryPanel Panel => Window.CoToolLibrary;

        internal Fixture(string root, string name, string script)
        {
            Home = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            Library = new(Home);
            Outbox = new(Home);
            Library.Save(Card, script, 0);
            Window = new MainWindow(true, Path.Combine(Home, "Data", "settings.json"))
            { Width = 1080, Height = 720, ShowInTaskbar = false };
            Window.Show();
            Window.CoExtractToolsTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Ready();
        }

        internal void Wait(Func<bool> until, string description)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            do
            {
                Window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Window.UpdateLayout();
                if (until()) return;
                Thread.Sleep(5);
            } while (DateTime.UtcNow < deadline);
            throw new Exception($"{description} timed out. {Panel.ToolNotice.Text} {Window.TelemetrySettingsView.TelemetryStatusText.Text}");
        }

        internal void Ready() => Wait(() => Panel.IsVisible && Panel.ToolWorkspace.IsEnabled, "Tool workspace");

        internal void SelectFirst()
        {
            Panel.ToolList.SelectedIndex = 0;
            Ready();
            Require(Panel.ToolDetail.IsVisible, "No detail. " + Panel.ToolNotice.Text);
        }

        internal void Local()
        {
            Panel.ToolSource.SelectedIndex = 2;
            Ready();
            SelectFirst();
        }

        internal string Review(Button action, string positive, bool accept, Action? beforeConfirm = null)
        {
            string? raw = null;
            bool complete = false;
            var poll = new DispatcherTimer(DispatcherPriority.Background, Window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
            poll.Tick += (_, _) =>
            {
                if (Window.OwnedWindows.OfType<Window>().SingleOrDefault() is not { } modal) return;
                poll.Stop();
                try
                {
                    var grid = (Grid)modal.Content;
                    var tabs = grid.Children.OfType<TabControl>().Single();
                    raw = ((TextBox)((TabItem)tabs.Items[2]).Content).Text;
                    var buttons = grid.Children.OfType<Grid>().Single().Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                    var submit = buttons.Single(b => Equals(b.Content, positive));
                    var cancel = buttons.Single(b => b.IsDefault && b.IsCancel);
                    beforeConfirm?.Invoke();
                    if (accept) Click(submit);
                    else modal.DialogResult = false;
                    complete = cancel.IsCancel;
                }
                catch
                {
                    if (modal.IsVisible) modal.DialogResult = false;
                }
            };
            poll.Start();
            try
            {
                Click(action);
                Wait(() => complete, $"Review {positive}");
                return raw!;
            }
            finally { poll.Stop(); }
        }

        internal void Screenshot()
        {
            var view = Window.RootVisual;
            var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(Home, "tools.png"));
            png.Save(file);
        }

        public void Dispose() => Window.Close();
    }

    private sealed class FakeRelay : HttpMessageHandler
    {
        internal int Calls;
        internal string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"kvConfigured":true,"privateToolReview":true,"supportedKinds":["community-tool"]}""") };
            Body = await request.Content!.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(Body);
            return new(HttpStatusCode.Accepted) { Content = new StringContent(JsonSerializer.Serialize(new
                { ok = true, review = "private", eventId = doc.RootElement.GetProperty("eventId").GetString(), status = "accepted" })) };
        }
    }
}
