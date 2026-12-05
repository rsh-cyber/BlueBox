using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class OrganizeRulesEditor : UserControl
{
    private const string EmptyLayer = """{"schemaVersion":1}""";
    private const string Example = """
        {
          "schemaVersion": 1,
          "classificationRules": [
            {
              "id": "gallery-images",
              "priority": 10,
              "kinds": ["image"],
              "extensions": [".png"],
              "pathSegments": ["gallery"],
              "targetCategory": "鉴赏用图",
              "evidence": "来自 gallery 目录"
            }
          ],
          "categoryFolders": { "鉴赏用图": "鉴赏/插图" },
          "textViews": { "byScript": true }
        }
        """;
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerOptions.Default)
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions Compact = new(Pretty) { WriteIndented = false };

    private readonly ObservableCollection<FolderRow> folders = [];
    private OrganizeRuleFile? file;
    private JsonObject? draft;
    private string? folderError;
    private string? savedText;
    private bool rendering = true;
    private bool canReorganize;
    private bool valid;
    private bool diskValid;
    public event EventHandler? ReorganizeRequested;

    public bool CanReorganize
    {
        get => canReorganize;
        set { canReorganize = value; UpdateActions(); }
    }

    internal (string Path, string Revision)? ReorganizationRule =>
        ReorganizeButton.IsEnabled && file is { } saved ? (saved.FilePath, saved.Revision) : null;

    internal void ShowDiskChange(OrganizeRuleFileChangedException error)
    {
        diskValid = false;
        RulesDiskStatus.Text = "磁盘规则已变更。";
        Feedback(error.Message, true);
        UpdateActions();
    }

    public OrganizeRulesEditor()
    {
        InitializeComponent();
        FolderMappings.ItemsSource = folders;
        rendering = false;
        UpdateActions();
    }

    public void Configure(string path)
    {
        RulesPath.Text = path;
        file = null;
        try
        {
            file = new OrganizeRuleFile(path);
            RulesPath.Text = file.FilePath;
            DisplayFile();
        }
        catch (Exception ex) when (IsEditorError(ex)) { ShowReadFailure(ex); }
    }

    private static bool IsEditorError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException;

    private void DisplayFile()
    {
        if (file == null) return;
        SetSource(file.Exists ? file.Text ?? "" : EmptyLayer);
        savedText = RulesJson.Text;
        diskValid = valid;
        RulesDiskStatus.Text = !file.Exists ? "尚无便携规则文件，当前使用低层内置规则或上层覆盖。" :
            diskValid ? "便携规则文件已生效，可由上层规则覆盖。" : "磁盘规则无效，整理时会跳过便携层。";
        if (!valid)
        {
            JsonSection.IsExpanded = true;
            if (file.ReadError != null) Feedback(file.ReadError + " 可载入示例模板或编辑 JSON 修复。", true);
        }
        UpdateActions();
    }

    private void ShowReadFailure(Exception ex)
    {
        file = null;
        SetSource("");
        savedText = null;
        diskValid = false;
        RulesDiskStatus.Text = "规则文件读取失败。";
        Feedback(ex.Message, true);
        UpdateActions();
    }

    private static string? ValidationError(string json)
    {
        try { OrganizeRules.ValidateJson(json); return null; }
        catch (JsonException ex) { return $"JSON 格式错误（第 {(ex.LineNumber ?? 0) + 1} 行）。{ex.Message}"; }
        catch (Exception ex) when (IsEditorError(ex)) { return ex.Message; }
    }

    public bool ValidateDraft()
    {
        string? error = folderError ?? ValidationError(RulesJson.Text);
        valid = error == null;
        Feedback(error ?? "规则校验通过。", !valid);
        UpdateActions();
        return valid;
    }

    public bool SaveDraft()
    {
        if (file == null || !ValidateDraft()) return false;
        try
        {
            file.Save(RulesJson.Text);
            savedText = RulesJson.Text;
            diskValid = true;
            RulesDiskStatus.Text = "便携规则文件已生效，可由上层规则覆盖。";
            Feedback("规则已保存。", false);
            UpdateActions();
            return true;
        }
        catch (Exception ex) when (IsEditorError(ex)) { Feedback(ex.Message, true); return false; }
    }

    public void LoadExample() => SetSource(Example);

    private void SetSource(string source)
    {
        rendering = true;
        try { RulesJson.Text = source; }
        finally { rendering = false; }
        ReadSource();
    }

    private void SourceChanged(object sender, TextChangedEventArgs e)
    {
        if (!rendering) ReadSource();
    }

    private void ReadSource()
    {
        folderError = null;
        draft = ValidateDraft() ? JsonNode.Parse(RulesJson.Text)!.AsObject() : null;
        rendering = true;
        try
        {
            VisualForm.IsEnabled = draft != null;
            PopulateRuleList(0);
            folders.Clear();
            if (draft?["categoryFolders"] is JsonObject mappings)
                foreach (var (key, value) in mappings) folders.Add(new(key, (string)value!, FoldersEdited));
            foreach (var box in new[] { ByScript, StoryFullText, BySpeaker, TranslationViews })
                box.IsChecked = (bool?)draft?["textViews"]?[(string)box.Tag];
        }
        finally { rendering = false; }
        ShowSelectedRule();
    }

    private JsonArray? Rules => draft?["classificationRules"] as JsonArray;
    private JsonObject? SelectedRule => Rules is { } rules && RuleList.SelectedIndex >= 0 && RuleList.SelectedIndex < rules.Count
        ? rules[RuleList.SelectedIndex]?.AsObject() : null;

    private static string RuleLabel(JsonNode? rule) => (string?)rule?["id"] is { Length: > 0 } id ? id : "（未命名规则）";

    private void PopulateRuleList(int selected)
    {
        RuleList.Items.Clear();
        if (Rules is { } rules)
            foreach (var item in rules) RuleList.Items.Add(new ComboBoxItem { Content = RuleLabel(item) });
        RuleList.SelectedIndex = Math.Min(selected, RuleList.Items.Count - 1);
    }

    private void SelectedRuleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering) ShowSelectedRule();
    }

    private void ShowSelectedRule()
    {
        var rule = SelectedRule;
        rendering = true;
        try
        {
            RuleForm.Visibility = rule == null ? Visibility.Collapsed : Visibility.Visible;
            RemoveRuleButton.IsEnabled = rule != null;
            if (rule == null) return;
            foreach (var field in new[] { RuleId, RulePriority, RuleTargetCategory, RuleTargetGroup, RuleEvidence,
                RuleEngines, RuleKinds, RuleExtensions, RulePrefixes, RuleSegments, RuleGlobs })
            {
                var value = rule[(string)field.Tag];
                field.Text = value is JsonArray list ? string.Join(Environment.NewLine, list.Select(item => (string?)item)) : value?.ToString() ?? "";
            }
            RuleEnabled.IsChecked = (bool?)rule["enabled"] ?? true;
            RuleOverride.IsChecked = (bool?)rule["overrideBuiltin"] ?? false;
        }
        finally { rendering = false; }
    }

    private void EditRuleText(object sender, TextChangedEventArgs e)
    {
        if (rendering || SelectedRule is not { } rule) return;
        var field = (TextBox)sender;
        string key = (string)field.Tag;
        string value = field.Text;
        if (value.Length == 0) rule.Remove(key);
        else if (key == "priority" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) rule[key] = number;
        else if (key is "engines" or "kinds" or "extensions" or "pathPrefixes" or "pathSegments" or "fileNameGlobs")
            rule[key] = new JsonArray(value.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
        else rule[key] = value;
        if (key == "id") ((ComboBoxItem)RuleList.SelectedItem).Content = RuleLabel(rule);
        Preview();
    }

    private void EditRuleToggle(object sender, RoutedEventArgs e)
    {
        if (rendering || SelectedRule is not { } rule) return;
        var box = (CheckBox)sender;
        rule[(string)box.Tag] = box.IsChecked == true;
        Preview();
    }

    private void ChangeRuleList(int selected)
    {
        rendering = true;
        try { PopulateRuleList(selected); }
        finally { rendering = false; }
        ShowSelectedRule();
        Preview();
    }

    private void AddRule(object sender, RoutedEventArgs e)
    {
        if (draft == null) return;
        var rules = (JsonArray)(draft["classificationRules"] ??= new JsonArray());
        var ids = rules.Select(item => (string?)item?["id"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int suffix = 1;
        while (ids.Contains("rule-" + suffix)) suffix++;
        rules.Add(new JsonObject { ["id"] = "rule-" + suffix, ["targetCategory"] = "其他图像" });
        ChangeRuleList(rules.Count - 1);
    }

    private void RemoveRule(object sender, RoutedEventArgs e)
    {
        if (SelectedRule == null) return;
        int index = RuleList.SelectedIndex;
        Rules!.RemoveAt(index);
        ChangeRuleList(index);
    }

    private void EditView(object sender, RoutedEventArgs e)
    {
        if (rendering || draft == null) return;
        var box = (CheckBox)sender;
        var views = (JsonObject)(draft["textViews"] ??= new JsonObject());
        if (box.IsChecked.HasValue) views[(string)box.Tag] = box.IsChecked.Value;
        else views.Remove((string)box.Tag);
        Preview();
    }

    private void AddFolder(object sender, RoutedEventArgs e)
    {
        folders.Add(new("", "", FoldersEdited));
        FoldersEdited();
    }

    private void RemoveFolder(object sender, RoutedEventArgs e)
    {
        folders.Remove((FolderRow)((Button)sender).DataContext);
        FoldersEdited();
    }

    private void FoldersEdited()
    {
        if (rendering || draft == null) return;
        var mappings = new JsonObject();
        folderError = null;
        foreach (var row in folders)
        {
            if (!mappings.TryAdd(row.Category, row.Folder))
            {
                folderError = $"分类名称重复：{row.Category}。请修正后更新 JSON 预览。";
                ValidateDraft();
                return;
            }
        }
        draft["categoryFolders"] = mappings;
        Preview();
    }

    private sealed class FolderRow(string category, string folder, Action changed)
    {
        private string currentCategory = category;
        private string currentFolder = folder;
        public string Category { get => currentCategory; set { currentCategory = value; changed(); } }
        public string Folder { get => currentFolder; set { currentFolder = value; changed(); } }
    }

    private void Preview()
    {
        string json = draft!.ToJsonString(Pretty);
        if (Encoding.UTF8.GetByteCount(json) > OrganizeRules.MaxFileBytes) json = draft.ToJsonString(Compact);
        rendering = true;
        try { RulesJson.Text = json; }
        finally { rendering = false; }
        ValidateDraft();
    }

    private void Feedback(string message, bool error)
    {
        RuleValidation.Text = message;
        RuleValidation.Foreground = error ? Brushes.Firebrick : Brushes.DarkSlateGray;
    }

    private void UpdateActions()
    {
        SaveRulesButton.IsEnabled = file != null && valid;
        DeleteRulesButton.IsEnabled = file?.Exists == true;
        ReorganizeButton.IsEnabled = canReorganize && file != null && diskValid && valid && RulesJson.Text == savedText;
    }

    private void ClickValidate(object sender, RoutedEventArgs e) => ValidateDraft();
    private void ClickSave(object sender, RoutedEventArgs e) => SaveDraft();
    private void ClickExample(object sender, RoutedEventArgs e) => LoadExample();
    private void ClickReorganize(object sender, RoutedEventArgs e)
    {
        if (ReorganizeButton.IsEnabled) ReorganizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool Confirm(string message) => (Window.GetWindow(this) is { } owner
        ? MessageBox.Show(owner, message, "整理规则", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
        : MessageBox.Show(message, "整理规则", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)) == MessageBoxResult.Yes;

    private void ClickReload(object sender, RoutedEventArgs e)
    {
        if (file == null) { Configure(RulesPath.Text); return; }
        if ((folderError != null || RulesJson.Text != savedText) && !Confirm("重新载入将丢弃尚未保存的规则修改。继续吗？")) return;
        try { file.Reload(); DisplayFile(); }
        catch (Exception ex) when (IsEditorError(ex)) { Feedback(ex.Message, true); }
    }

    private void ClickDelete(object sender, RoutedEventArgs e)
    {
        if (file?.Exists != true || !File.Exists(file.FilePath)) return;
        if (!Confirm($"删除此便携规则文件并丢弃当前草稿？其余规则层仍按优先级生效。\n{file.FilePath}")) return;
        try { file.Delete(); DisplayFile(); }
        catch (Exception ex) when (IsEditorError(ex)) { Feedback(ex.Message, true); }
    }
}
