using System.IO;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckSourceChoice(string root, bool multiple)
    {
        string work = Path.Combine(root, multiple ? "task106-choice" : "task106-damaged");
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        string source = TopicCBootstrapSelectionTests.Fixture(work, "game",
            other: multiple ? TopicCBresTests.BuildPlanFixture(unique: "Another") : null);
        var packages = new Dictionary<string, string> { ["hx"] = Path.Combine(source, "evimage.xp3") };
        if (!multiple)
        {
            packages.Add("bad", Path.Combine(source, "broken.xp3"));
            File.WriteAllBytes(packages["bad"], new byte[256]);
        }
        var initial = new CoTaskBinding("scan", "task106", "", "", source, 0, "fixture", "", Path.Combine(work, "stage"),
            packages, ["mock-inspect"], new(TimeSpan.FromMinutes(1), 4, CoTaskPolicy.DefaultNativeBytes, 8, 1));
        var binding = CoHxPlan.Prepare(initial, KirikiriEditionInventory.Inspect(source), default, out _);
        using var worker = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
        using var policy = new CoTaskPolicy(binding, worker);
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(source));
            Pump(window.ShowCoExtractionAsync());
            CheckBrief(window, sandbox: true);
            Check(window.CoRouteHint.Text.Contains("额外文件或多个主程序") &&
                window.CoRouteHint.Text.Contains("启动加密沙箱共解") && !window.CoGoRegularExtract.IsVisible &&
                window.CoExtractTechnicalTarget.Text.Contains("bootstrap-layout-verified"),
                "Static warnings obscured the available sandbox or were omitted from its recommendation.");

            // No installed worker or real game code is required for a static grant.
            window.AttachCoTaskCard("fixture", ["evimage.xp3"], false, binding, policy, worker);
            CheckSimpleView(window);
            CheckPrompt(window, pending: true);
            var native = window.CoTaskComponents.Children.OfType<CheckBox>().Single();
            var selector = window.CoTaskHxSource;
            var candidates = binding.HxPlanCandidates;
            bool Shows(CoHxCandidate option)
            {
                var text = window.CoTaskTechnicalText.Text;
                return text.Contains(option.Path) && text.Contains(option.Plan.SourceSha256) &&
                    text.Contains(option.Plan.BootstrapSha256);
            }
            Check(native.IsChecked == false && !window.CoTaskApprove.IsEnabled &&
                policy.AuthorizedBinding == null && window.CoTaskHxSourcePanel.IsVisible == multiple &&
                candidates.Length == (multiple ? 2 : 1) && Shows(candidates[0]),
                "The card pre-authorized a program, lost its hashes or displayed a redundant selector.");
            if (!multiple)
            {
                Check(window.CoTaskNativeNotice.IsVisible &&
                    window.CoTaskNativeNotice.Text.Contains("已自动跳过 1 个损坏或非标准封包") &&
                    window.CoTaskTechnicalText.Text.Contains("broken.xp3"),
                    "The card failed to explain the skipped package.");
                Toggle(native, true);
                Check(window.CoTaskPackageCount.Text.Contains("1/1"), "A malformed package could be selected for decryption.");
                Toggle(window.CoTaskProfileOnce, true);
                Click(window.CoTaskApprove);
                Check(policy.Snapshot() is { State: CoTaskState.Active, Packages: ["hx"] } &&
                    policy.AuthorizedBinding is { HxPlan.Packages: ["hx"] } && worker.ActualProcessStartCount == 0,
                    "The damaged package prevented or widened the valid source grant.");
                CheckPrompt(window, pending: false);
                Click(window.CoTaskRevokeProfile);
                bool revoked = false;
                window.WriteCoTaskClipboard = prompt => revoked = prompt.Contains("本次隔离权限已撤销") &&
                    prompt.Contains("不得调用沙箱解密或提取") && !prompt.Contains("已获得本次隔离沙箱授权") &&
                    !prompt.Contains("自由尝试") && !prompt.Contains("继续提取");
                Click(window.CoTaskCopyPrompt);
                Check(revoked && !window.CoProfileGranted && worker.ActualProcessStartCount == 0,
                    "A revoked sandbox was described as available to the agent.");
                return;
            }

            Check(selector.IsVisible && selector.SelectedIndex == 0 && selector.Items.Count == 2 &&
                selector.Items[0] is string original && original.Contains("Game.exe") && original.Contains("带签名文件") &&
                selector.Items[1] is string other && other.Contains("Game_crack.exe") && other.Contains("无签名文件") &&
                !original.Contains(source) && !other.Contains(source) && !HasInternalLabels(original + other),
                "The source picker lost ranked, friendly signature hints or exposed internal data.");
            Check(window.CoTaskPairing.IsVisible && window.CoTaskCode.IsVisible, "Pairing code was not directly visible.");
            Pair(window, work, CoTaskState.PendingDecision);
            var broker = window.CurrentCoTaskBroker;
            Toggle(native, true);
            Toggle(window.CoTaskProfileOnce, true);
            File.AppendAllText(candidates[0].Path, "changed");
            Click(window.CoTaskApprove);
            window.RenderCoTask();
            Check(policy.Snapshot().State == CoTaskState.PendingDecision && !window.CoProfileGranted &&
                window.CoTaskApproveHint.Text.Contains("主程序") && window.CoTaskApproveHint.Text.Contains("重新扫描"),
                "A stale selection was granted or its warning disappeared on refresh.");
            selector.SelectedIndex = -1;
            Check(!window.CoTaskApprove.IsEnabled && policy.AuthorizedBinding == null,
                "A cleared source picker authorized the default.");
            selector.SelectedIndex = 1;
            Check(Shows(candidates[1]) && !Shows(candidates[0]) && window.CoTaskApprove.IsEnabled &&
                policy.AuthorizedBinding == null, "Changing sources failed to refresh both hashes or granted consent early.");
            Click(window.CoTaskApprove);
            selector.SelectedIndex = 0;
            var chosen = candidates[1];
            Check(!selector.IsEnabled && selector.SelectedIndex == 1 && Shows(chosen) &&
                policy.Snapshot() is { State: CoTaskState.Active, Components: [CoHxPlan.Component], Packages: ["hx"] } &&
                policy.AuthorizedBinding is { HxPlan.Packages: ["hx"] } approved && approved.Components.Count == 1 &&
                approved.Components[CoHxPlan.Component] == chosen.Path &&
                approved.HxPlan.SourceSha256 == chosen.Plan.SourceSha256 &&
                approved.HxPlan.BootstrapSha256 == chosen.Plan.BootstrapSha256 &&
                !policy.Decide(true, ["hx"], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false, [CoHxPlan.Component], null, 0) &&
                window.CoTaskController == policy && window.CurrentCoTaskBroker == broker && broker?.IsPaired == true &&
                window.CoUserDecisionCount == 1 && window.CoTaskCardDisplayCount == 1 && worker.ActualProcessStartCount == 0,
                "Approval changed pairing, accepted a second selection or failed to freeze the selected executable.");
            CheckPairingHidden(window);
        }
        finally { window.Close(); }
    }
}
