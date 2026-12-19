using System.IO;
using System.Windows;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckCgResume(string root)
    {
        string path = TopicCIntakeCommitTests.CreateCgFixture(root);
        string settings = Path.Combine(Path.GetDirectoryName(path)!, "portable", "Data", "settings.json");
        var window = new MainWindow(true, settings)
        {
            Width = 1080, Height = 720, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -15000, Top = -15000, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            window.Show();
            var original = ProjectRepository.OpenForBrowse(path);
            window.DisplaySession(original);
            Pump(window.CgInspection);
            window.UpdateLayout();
            Check(window.CgResumeBanner.IsVisible && window.CgResumeStart.IsEnabled &&
                window.CgResumeSummary.Text.Contains("1 / 16") && window.CgResumeSummary.Text.Contains("当前卷可用"),
                "Missing CG estimate on open. " + window.CgResumeSummary.Text);
            window.CgResumeTag.Text = "priority";
            Click(window.CgResumeStart);
            Check(!window.CanStartAction && window.CgResumePause.IsVisible && window.CgResumeBar.IsVisible,
                "The active batch did not show progress or prevent concurrent edits.");
            Pump(window.CgResumeOperation);
            Pump(window.CgInspection);
            Check(window.CanStartAction && window.CgResumeSummary.Text.Contains("剩余 13 张") &&
                window.CurrentSession?.Assets.Count == original.Assets.Count + 2 &&
                window.AssetList.SelectedItem is AssetRecord { BrowseCategory: "CG" } card &&
                Path.GetFileName(card.Name).StartsWith("priority", StringComparison.Ordinal) &&
                window.CgResumeTag.Text.Length == 0, "Filtered append did not open the new CG. " + window.StatusText.Text);
            Click(window.CgResumeStart);
            Click(window.CgResumePause);
            Check(!window.CgResumePause.IsEnabled, "Pause was not acknowledged.");
            Pump(window.CgResumeOperation);
            Pump(window.CgInspection);
            if (window.CgResumeBanner.Visibility == Visibility.Visible)
            {
                Click(window.CgResumeStart);
                Pump(window.CgResumeOperation);
            }
            Check(window.CanStartAction && !window.CgResumeBanner.IsVisible &&
                window.CurrentSession?.Document.CoExtraction?.HostEvidence?.CgCoverage is { UniqueImages: 16, RemainingPlans: 0 } &&
                window.AssetList.Items.Count == 16, "CG browser did not refresh after resume. " + window.StatusText.Text);
        }
        finally { window.Close(); }
    }
}
