using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

// Only editing is modal. The review and outbox lists live inside AI 共解.
public partial class IssueProposalWindow : Window
{
    private readonly IssueProposalStore store;
    private readonly Dictionary<string, TextBox> fields = [];
    private IssueEvidence evidence;
    private readonly JsonElement? report;
    private readonly string? workbenchSummary;
    private IssuePackageChoice? selected;
    private readonly IssueProposal? current;
    private bool loading = true, dirty;
    internal string? SavedProposalId { get; private set; }

    internal IssueProposalWindow(IssueProposalStore store, IssueEvidence evidence, IssueProposal? p = null,
        JsonElement? input = null, string? workbenchSummary = null)
    {
        InitializeComponent();
        this.store = store;
        this.evidence = evidence;
        current = p;
        report = input;
        this.workbenchSummary = workbenchSummary;
        Title = p == null ? "蓝匣 · 起草问题反馈" : "蓝匣 · 编辑问题反馈";
        Closing += (_, e) => e.Cancel = dirty && MessageBox.Show(this, "放弃尚未保存的修改？", "问题反馈",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes;
        foreach (var (name, label) in new (string, string)[] {
            ("Title", "标题"), ("Reproduction", "最短复现步骤"), ("Actual", "实际表现"),
            ("EvidenceRefs", "对应证据编号，用逗号分隔"), ("Expected", "预期结果"), ("Impact", "影响范围"),
            ("ProposedChange", "希望解决的问题"), ("Acceptance", "如何验证已解决"),
            ("Inference", "推断（选填）"), ("MissingEvidence", "待补证据（选填）") })
        {
            int limit = IssueProposalStore.DraftField(name).Limit;
            Editor.Children.Add(new TextBlock { Text = $"{label}（最多 {limit} 字符）", Margin = new(0, 7, 0, 4) });
            var box = new TextBox { Name = name + "Field", TextWrapping = TextWrapping.Wrap, Padding = new(7),
                AcceptsReturn = name is not ("Title" or "EvidenceRefs"), MaxLength = limit };
            box.TextChanged += (_, _) => Changed();
            Editor.Children.Add(box);
            fields.Add(name, box);
        }
        Category.SelectionChanged += (_, _) => Changed();
        if (p == null && report is { } raw && IssueProposalRouting.PackageChoices(raw) is { Count: > 0 } choices)
        {
            var id = IssueProposalRouting.TargetId(evidence);
            selected = choices.FirstOrDefault(choice => IssueProposalRouting.PackageId(choice.Source) == id);
            TargetPackage.ItemsSource = choices;
            TargetPackage.SelectedItem = selected;
            TargetPicker.Visibility = Visibility.Visible;
        }
        LoadEvidence();
    }

    private bool needsUserDescription;

    private IssueDraft NewDraft()
    {
        var draft = IssueProposalRouting.DraftFor(evidence);
        needsUserDescription = false;
        if (workbenchSummary == null) return draft;
        bool scan = evidence.Command == "scan";
        string actual = workbenchSummary;
        if (scan && selected is { } target)
            actual += "\n所选封包的扫描结果为「" + IssueProposalRouting.SelectionLabel(target.Reason) + "」。";
        if (draft.Actual.Length > 0)
        {
            // Leave room for WPF newline expansion within the receiver's 1200 character limit.
            foreach (var line in draft.Actual.Split('\n'))
            {
                if (actual.Length + line.Length > 1130)
                {
                    actual += "\n其余信息见证据明细。";
                    break;
                }
                actual += "\n" + line;
            }
        }
        // When the workbench only saw a generic normal-route target with no auto-detected
        // package or task failure, leave key narrative fields blank so users describe the
        // actual game and symptom instead of submitting an untouched boilerplate template.
        bool genericNormal = draft.Title.Length == 0 && draft.Actual.Length == 0 &&
            workbenchSummary.Trim() == "AI 共解工作台。工作台提供常规共解入口。";
        if (genericNormal)
        {
            needsUserDescription = true;
            return draft with
            {
                Title = "",
                Reproduction = scan ? "在提取资源中选择游戏文件夹，扫描后进入 AI 共解工作台。"
                    : "从资源库选择项目，进入 AI 共解工作台。",
                Actual = "",
                Expected = "",
                Impact = draft.Impact.Length > 0 ? draft.Impact : "请说明具体受影响的功能或资源。",
                ProposedChange = "",
                Acceptance = draft.Acceptance.Length > 0 ? draft.Acceptance : "请写明如何确认问题已解决。"
            };
        }
        return draft with
        {
            Title = draft.Title.Length > 0 ? draft.Title : scan ? "请核查共解工作台的封包识别结果" : "请核查共解项目的处理结果",
            Reproduction = scan ? "在提取资源中选择游戏文件夹，扫描后进入 AI 共解工作台，查看封包识别和处理建议。"
                : "从资源库选择项目，进入 AI 共解工作台，查看项目诊断和逐包处理结果。",
            Actual = actual,
            Expected = draft.Expected.Length > 0 ? draft.Expected : "能确认哪些封包可以处理，哪些需要进一步核查。",
            Impact = draft.Impact.Length > 0 ? draft.Impact : "需要核对当前目标的可处理范围和下一步操作。",
            ProposedChange = draft.ProposedChange.Length > 0 ? draft.ProposedChange : "请根据随附的封包证据检查识别结果和处理建议。",
            Acceptance = draft.Acceptance.Length > 0 ? draft.Acceptance : "用同一发行版复核，确认工作台的提示与各封包实际处理结果一致。"
        };
    }

    private void LoadEvidence()
    {
        loading = true;
        var p = current;
        var d = p?.Draft ?? NewDraft();
        Category.SelectedIndex = d.Category switch { "compatibility" => 1, "feature" => 2, _ => 0 };
        foreach (var (name, box) in fields)
            box.Text = name == "EvidenceRefs" ? string.Join(", ", d.EvidenceRefs) :
                (string?)typeof(IssueDraft).GetProperty(name)?.GetValue(d) ?? "";
        // Category and citations form the identity shared by the CLI and the desktop.
        Category.IsEnabled = p == null;
        fields["EvidenceRefs"].IsReadOnly = p != null;
        loading = dirty = false;
        State.Text = p == null ? "起草问题反馈" : $"编辑问题反馈 · 第 {p.Revision} 版";
        Receipt.Text = IssueProposalRouting.Guidance(evidence) + "\n可在复现步骤补充公开作品名、商店发行版和补丁状态。请勿填写本机路径、账户、凭据或原始素材。";
        string versionLabel = BlindTestMode.IsActive ? "报告版本" : "故障版本";
        Facts.Text = $"{(evidence.Origin == "observed" ? "本次观测" : "外部导入")} · {evidence.Command} · {versionLabel} {evidence.AppVersion ?? "未知"}\n" +
            string.Join("\n", evidence.Facts.Select(f => $"{f.Id}   {f.Name} = {f.Value}")) +
            (evidence.Missing.Length == 0 ? "" : "\n待补字段  " + string.Join("、", evidence.Missing));
        TargetDetail.Text = IssueProposalRouting.TargetSummary(evidence) +
            (evidence.Missing.Contains("additionalFacts") ? "  已优先保留目标包，更多事实见本机报告。" : "");
        Notice.Text = needsUserDescription
            ? "未检测到明确报错或封包故障。请先在「标题」「实际表现」「预期结果」「希望解决的问题」写明公开作品名与具体现象后再保存。"
            : "保存后在待确认提案中审核。";
    }

    private void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || current != null || report is not { } raw || TargetPackage.SelectedItem is not IssuePackageChoice choice)
            return;
        try
        {
            if (!dirty || MessageBox.Show(this, "切换封包会重新生成草稿，放弃当前未保存的修改？", "反馈目标包",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                evidence = store.Prepare(raw, evidence.Origin == "observed", "./" + choice.Source);
                selected = choice;
                LoadEvidence();
                return;
            }
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
        loading = true;
        TargetPackage.SelectedItem = selected;
        loading = false;
    }

    private void Changed()
    {
        if (!loading) dirty = true;
    }

    private void SaveDraft(object sender, RoutedEventArgs e)
    {
        try
        {
            string Value(string name) => fields[name].Text.Trim();
            var d = new IssueDraft { EvidenceId = evidence.EvidenceId, Category = (string)((ComboBoxItem)Category.SelectedItem).Tag,
                Title = Value("Title"), Reproduction = Value("Reproduction"), Actual = Value("Actual"), Expected = Value("Expected"),
                Impact = Value("Impact"), ProposedChange = Value("ProposedChange"), Acceptance = Value("Acceptance"),
                Inference = Value("Inference"), MissingEvidence = Value("MissingEvidence"),
                EvidenceRefs = Value("EvidenceRefs").Split([',','，',' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) };
            SavedProposalId = (current == null ? store.Submit(d) : store.Edit(current.ProposalId, current.Revision, d)).ProposalId;
            dirty = false;
            DialogResult = true;
        }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }
}
