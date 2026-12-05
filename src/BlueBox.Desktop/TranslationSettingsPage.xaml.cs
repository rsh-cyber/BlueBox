using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class TranslationSettingsPage : UserControl
{
    private const string LocalEnginePreset = "llama-server";
    private static readonly string LocalEngineDefaultUrl = TextTranslationEngine.DefaultBaseUrl(LocalEnginePreset);
    private static readonly EndpointPreset[] EndpointPresets =
    [
        new(LocalEnginePreset, "蓝匣内置离线引擎 / 本地 llama-server（OpenAI 兼容）", LocalEngineDefaultUrl),
        new("ollama", "本地 Ollama（OpenAI 兼容）", "http://127.0.0.1:11434/v1"),
        new("lm-studio", "本地 LM Studio（OpenAI 兼容）", "http://127.0.0.1:1234/v1"),
        new("openai-compatible", "远端 OpenAI 兼容 API", "https://api.openai.com/v1"),
        new("mymemory", "MyMemory 免费翻译（免密钥 · 即开即用）", "https://api.mymemory.translated.net/get"),
        new("libretranslate", "LibreTranslate（开源免密 / 自建兼容）", "http://127.0.0.1:5000"),
        new("deepl-free", "DeepL API Free（传统机翻）", "https://api-free.deepl.com/v2"),
        new("deepl-pro", "DeepL API Pro（传统机翻）", "https://api.deepl.com/v2"),
        new("baidu", "百度翻译 API（传统机翻）", "https://fanyi-api.baidu.com/api/trans/vip/translate"),
        new("tencent", "腾讯翻译 TMT（传统机翻）", "https://tmt.tencentcloudapi.com"),
    ];

    private static readonly Choice[] TencentRegions =
    [
        new("ap-guangzhou", "广州 (ap-guangzhou)"),
        new("ap-beijing", "北京 (ap-beijing)"),
        new("ap-shanghai", "上海 (ap-shanghai)"),
        new("ap-chengdu", "成都 (ap-chengdu)"),
        new("ap-hongkong", "香港 (ap-hongkong)"),
        new("ap-tokyo", "东京 (ap-tokyo)"),
        new("ap-singapore", "新加坡 (ap-singapore)"),
    ];

    private static readonly Choice[] Languages =
    [
        new("zh-Hans", "简体中文"),
        new("zh-Hant", "繁体中文"),
        new("en", "英语"),
        new("ja", "日语"),
    ];

    private static readonly Choice[] PromptPresets =
    [
        new("galgame-general", "Galgame 通用"),
        new("sakura-v1.5", "SakuraLLM v1.5"),
        new("galtransl", "GalTransl"),
        new("custom", "自定义"),
    ];

    private TranslationSettingsStore? _store;
    private ProjectSession? _project;
    private bool _projectContextChanged;
    private TranslationSettings _savedSettings = new();
    private CancellationTokenSource? _endpointRequest;
    private IReadOnlyList<string>? _fetchedModels;
    private string? _explicitLocalModelId;
    private bool _endpointEditedManually;
    private bool _updatingModelList;
    private ObservableCollection<GlossaryRow> _globalGlossary = [];
    private ObservableCollection<GlossaryRow> _projectGlossary = [];
    private bool _loadingForm;
    private bool _globalGlossaryLoaded;
    private bool _projectGlossaryLoaded;

    public TranslationSettingsPage()
    {
        InitializeComponent();
        TranslationPresetBox.ItemsSource = EndpointPresets;
        TranslationRegionBox.ItemsSource = TencentRegions;
        TranslationTargetLanguageBox.ItemsSource = Languages;
        TranslationPromptPresetBox.ItemsSource = PromptPresets;
    }

    public event EventHandler? SettingsSaved;
    internal Func<HttpMessageHandler>? CreateEndpointHandler { get; set; }

    internal void UpdateProjectContext(ProjectSession? project)
    {
        if (!ReferenceEquals(_project, project) &&
            !(_project is { } previous && project != null && RecentProject.SameRoot(previous.Root, project.Root) &&
              previous.Document.ProjectId == project.Document.ProjectId && previous.Document.Imported == project.Document.Imported))
            _projectContextChanged = true;
        _project = project;
    }

    internal void Bind(TranslationSettingsStore store, ProjectSession? project,
        LocalTranslationCatalog? localCatalog = null, LocalLlamaServerManager? localManager = null)
    {
        UpdateProjectContext(project);
        bool localEngineChanged = localCatalog != null && localManager != null &&
            (!ReferenceEquals(_localCatalog, localCatalog) || !ReferenceEquals(_localManager, localManager));
        if (ReferenceEquals(_store, store) && !_projectContextChanged && !localEngineChanged)
        {
            RefreshLocalEngineUi();
            return;
        }

        CancelPendingRequests();
        _store = store;
        _projectContextChanged = false;
        if (localEngineChanged && localCatalog != null && localManager != null)
            BindLocalEngine(localCatalog, localManager);
        _savedSettings = new();
        _globalGlossary = [];
        _projectGlossary = [];
        _globalGlossaryLoaded = false;
        _projectGlossaryLoaded = false;
        TranslationStatusLabel.Text = "";
        TranslationSaveStatusLabel.Text = "";
        _explicitLocalModelId = null;
        _endpointEditedManually = false;
        ResetFetchedModels();

        try
        {
            _savedSettings = store.Load();
            _globalGlossary = ReadGlossaryRows(_savedSettings.GlobalGlossary);
            _globalGlossaryLoaded = true;
        }
        catch (Exception error) when (IsStorageError(error))
        {
            TranslationSaveStatusLabel.Text = "无法读取翻译设置，请检查设置文件。";
        }

        if (project is not null)
        {
            try
            {
                _projectGlossary = ReadGlossaryRows(TranslationSettingsStore.LoadProjectGlossary(project));
                _projectGlossaryLoaded = true;
            }
            catch (Exception error) when (IsStorageError(error))
            {
                // The project scope reports its load failure when selected.
            }
        }

        _loadingForm = true;
        try
        {
            TranslationPresetBox.SelectedValue = _savedSettings.PresetId;
            TranslationBaseUrlBox.Text = _savedSettings.BaseUrl;
            TranslationAppIdBox.Text = _savedSettings.AppId;
            SelectRegion(_savedSettings.Region);
            TranslationApiKeyBox.Clear();
            TranslationModelBox.Text = _savedSettings.Model;
            TranslationTargetLanguageBox.SelectedValue = _savedSettings.TargetLanguage;
            TranslationPromptPresetBox.SelectedValue = _savedSettings.PromptPreset;
            TranslationSystemPromptBox.Text = _savedSettings.CustomSystemPrompt;
            TranslationUserPromptBox.Text = _savedSettings.CustomUserPrompt;
            TranslationContextWindowBox.Text = _savedSettings.ContextWindow.ToString(CultureInfo.CurrentCulture);
            TranslationStreamBox.IsChecked = _savedSettings.Stream;
            TranslationGlossaryProtectionBox.IsChecked = _savedSettings.GlossaryPlaceholderProtection;
            TranslationTemperatureBox.Text = _savedSettings.Temperature.ToString(CultureInfo.CurrentCulture);
            TranslationTimeoutBox.Text = _savedSettings.TimeoutSeconds.ToString(CultureInfo.CurrentCulture);
            TranslationRequestIntervalBox.Text = _savedSettings.RequestIntervalMs.ToString(CultureInfo.CurrentCulture);
            TranslationMaxConcurrencyBox.Text = _savedSettings.MaxConcurrency.ToString(CultureInfo.CurrentCulture);
            TranslationProjectGlossaryOption.IsEnabled = project is not null;
            TranslationGlossaryScopeBox.SelectedValue = "global";
        }
        finally
        {
            _loadingForm = false;
        }
        UpdateProviderFields();
        UpdateApiKeyControls();
        UpdatePromptFields();
        BindGlossaryScope();
    }

    internal void CancelPendingRequests()
    {
        if (_endpointRequest is not { } request) return;
        _endpointRequest = null;
        request.Cancel();
        SetEndpointButtonsEnabled(true);
        TranslationStatusLabel.Text = "";
    }

    private void PageVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) CancelPendingRequests();
    }

    private string SelectedPresetId => TranslationPresetBox.SelectedValue as string ?? _savedSettings.PresetId;

    private void SelectRegion(string? region)
    {
        string value = TencentRegions.Any(choice => choice.Id == region) ? region! : "ap-guangzhou";
        TranslationRegionBox.SelectedValue = value;
    }

    private void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingForm || TranslationPresetBox.SelectedItem is not EndpointPreset preset) return;
        string previousPreset = e.RemovedItems.OfType<EndpointPreset>().FirstOrDefault()?.Id ?? _savedSettings.PresetId;
        bool switchedKind = TextTranslationEngine.ProviderKind(previousPreset) != TextTranslationEngine.ProviderKind(preset.Id);
        var profile = TranslationSettingsStore.GetSavedProvider(_savedSettings, preset.Id);
        var saved = switchedKind || profile?.PresetId == preset.Id ? profile : null;
        _explicitLocalModelId = null;
        _endpointEditedManually = false;

        _loadingForm = true;
        try
        {
            if (saved != null)
            {
                bool samePreset = string.Equals(saved.PresetId, preset.Id, StringComparison.Ordinal);
                TranslationBaseUrlBox.Text = samePreset && !string.IsNullOrWhiteSpace(saved.BaseUrl)
                    ? saved.BaseUrl
                    : preset.BaseUrl;
                TranslationModelBox.Text = saved.Model;
                TranslationAppIdBox.Text = saved.AppId;
                SelectRegion(saved.Region);
            }
            else
            {
                TranslationBaseUrlBox.Text = preset.BaseUrl;
                if (switchedKind)
                {
                    TranslationAppIdBox.Clear();
                    SelectRegion("ap-guangzhou");
                }
            }
            TranslationApiKeyBox.Clear();
            if (preset.Id == LocalEnginePreset && RunningLocalServer is { } running)
                UseRunningLocalEndpoint(running);
        }
        finally
        {
            _loadingForm = false;
        }
        InvalidateEndpointResponse();
        UpdateProviderFields();
        UpdateApiKeyControls();
        UpdatePromptFields();
    }

    private void RegionChanged(object sender, SelectionChangedEventArgs e) => InvalidateEndpointResponse();

    private void UpdateProviderFields()
    {
        string presetId = SelectedPresetId;
        bool isOpenAi = TextTranslationEngine.IsOpenAiCompatible(presetId);
        bool isMyMemory = presetId == "mymemory";
        bool isLibre = presetId == "libretranslate";
        bool isBaidu = presetId == "baidu";
        bool isTencent = presetId == "tencent";
        bool isDeepL = presetId is "deepl-free" or "deepl-pro";

        SetProviderHint(presetId == LocalEnginePreset
            ? LocalProviderHint()
            : isMyMemory
            ? "免密钥公开免费机翻：无需填写任何 Key，直接点「保存设置」即可翻译（匿名每日 5,000 字符；选填联系邮箱可提至 50,000 字符/天）。"
            : isLibre
                ? "开源免密翻译协议：支持本地自建（默认 http://127.0.0.1:5000）或公开社区镜像；免密节点留空 API Key 即可直接保存使用。"
                : "");

        TranslationAppIdRow.Visibility = isBaidu || isTencent || isMyMemory ? Visibility.Visible : Visibility.Collapsed;
        TranslationRegionPanel.Visibility = isTencent ? Visibility.Visible : Visibility.Collapsed;
        TranslationApiKeySection.Visibility = isMyMemory ? Visibility.Collapsed : Visibility.Visible;
        AppIdLabel.Text = isMyMemory ? "联系邮箱（可选，留空即可；填写可提升每日免费额度）" :
            isTencent ? "腾讯云 SecretId" : "百度 AppID";
        ApiKeyLabel.Text = isDeepL ? "DeepL Auth Key" :
            isBaidu ? "百度密钥 (Secret Key)" :
            isTencent ? "腾讯云 SecretKey" :
            isLibre ? "API Key（可选，免密节点留空即可）" : "API Key";

        TranslationModelRow.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationFetchModelsButton.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationPromptPresetPanel.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationContextPanel.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationTemperaturePanel.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationStreamBox.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        TranslationGlossaryProtectionBox.Visibility = isOpenAi ? Visibility.Collapsed : Visibility.Visible;
        FetchedModelsLabel.Text = presetId == LocalEnginePreset ? "本地已安装 / 已拉取的模型" : "已拉取的模型";
        RefreshModelChoices();
    }

    private void RefreshLocalProviderLinkage()
    {
        if (SelectedPresetId != LocalEnginePreset) return;
        SetProviderHint(LocalProviderHint());
        RefreshModelChoices();
    }

    private void SetProviderHint(string hint)
    {
        TranslationProviderHint.Text = hint;
        TranslationProviderHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EndpointTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingForm || _store is null) return;
        if (ReferenceEquals(sender, TranslationBaseUrlBox))
        {
            _endpointEditedManually = true;
            _explicitLocalModelId = null;
            UpdateApiKeyControls();
            InvalidateEndpointResponse();
            return;
        }

        if (!string.Equals(_explicitLocalModelId, TranslationModelBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            _explicitLocalModelId = null;
        CancelPendingRequests();
        RefreshModelChoices(clearSelection: true);
        TranslationStatusLabel.Text = "";
    }

    private void ApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingForm || _store is null) return;
        UpdateApiKeyControls();
        InvalidateEndpointResponse();
    }

    private void InvalidateEndpointResponse()
    {
        if (_loadingForm || _store is null) return;
        CancelPendingRequests();
        ResetFetchedModels();
        TranslationStatusLabel.Text = "";
    }

    private void ResetFetchedModels()
    {
        _fetchedModels = null;
        RefreshModelChoices(clearSelection: true);
    }

    private void RefreshModelChoices(bool clearSelection = false)
    {
        var models = _fetchedModels ?? [];
        if (SelectedPresetId == LocalEnginePreset)
            models = _installedLocalModels.Select(entry => entry.Id).Concat(models).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _updatingModelList = true;
        try
        {
            if (TranslationModelList.ItemsSource is not IEnumerable<string> current || !current.SequenceEqual(models))
                TranslationModelList.ItemsSource = models.Count == 0 ? null : models;
            if (clearSelection) TranslationModelList.SelectedIndex = -1;
            TranslationModelList.IsEnabled = models.Count > 0;
        }
        finally { _updatingModelList = false; }
    }

    private void UpdateApiKeyControls()
    {
        bool hasSavedKey = TranslationSettingsStore.HasSavedApiKeyForEndpoint(_savedSettings,
            TranslationBaseUrlBox.Text.Trim(), SelectedPresetId);
        using var password = TranslationApiKeyBox.SecurePassword;
        bool hasInput = password.Length > 0;
        TranslationSavedKeyHint.Visibility = hasSavedKey && !hasInput ? Visibility.Visible : Visibility.Collapsed;
        TranslationClearApiKeyButton.IsEnabled = hasSavedKey || hasInput;
        AutomationProperties.SetHelpText(TranslationApiKeyBox, hasSavedKey
            ? "留空可保留已保存的密钥。密钥仅用于绑定的协议、主机和端口。输入并保存新密钥可更新绑定。"
            : TextTranslationEngine.IsOpenAiCompatible(SelectedPresetId) ? "本地免密服务可以留空。" : "请输入该机翻服务的 API 密钥。");
    }

    private void ClearApiKey(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        string presetId = SelectedPresetId;
        string baseUrl = TranslationBaseUrlBox.Text.Trim();
        bool hasSavedKey = TranslationSettingsStore.HasSavedApiKeyForEndpoint(_savedSettings, baseUrl, presetId);
        InvalidateEndpointResponse();
        if (hasSavedKey)
        {
            try
            {
                _savedSettings = _store.ClearApiKeyForEndpoint(baseUrl, presetId);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                TranslationStatusLabel.Text = "无法清除已保存的密钥，请检查设置文件。";
                return;
            }
        }

        TranslationApiKeyBox.Clear();
        UpdateApiKeyControls();
        TranslationStatusLabel.Text = "已清除密钥。";
        if (hasSavedKey) SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private void FetchedModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingForm || _updatingModelList || TranslationModelList.SelectedItem is not string model) return;
        CancelPendingRequests();
        _explicitLocalModelId = SelectedPresetId == LocalEnginePreset && IsLocalEndpoint(TranslationBaseUrlBox.Text.Trim())
            ? _installedLocalModels.FirstOrDefault(entry => string.Equals(entry.Id, model, StringComparison.OrdinalIgnoreCase))?.Id
            : null;
        _loadingForm = true;
        try { TranslationModelBox.Text = model; }
        finally { _loadingForm = false; }
    }

    private async void FetchModels(object sender, RoutedEventArgs e) => await CheckEndpointAsync(fetchModels: true);

    private async void TestConnection(object sender, RoutedEventArgs e) => await CheckEndpointAsync(fetchModels: false);

    private async Task CheckEndpointAsync(bool fetchModels)
    {
        if (_store is null || _endpointRequest is not null || _localEngineClosing) return;
        string operation = fetchModels ? "拉取模型" : "测试连接";
        string typedKey = TranslationApiKeyBox.Password;
        TranslationSettings settings;
        try
        {
            settings = ReadEndpointSettings();
            if (settings.PresetId != LocalEnginePreset || settings.BaseUrl.Length > 0)
                TextTranslationEngine.NormalizeEndpointUri(settings.BaseUrl, settings.PresetId);
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        {
            TranslationStatusLabel.Text = error.Message;
            return;
        }
        bool usedDefaultLocalAddress = settings.PresetId == LocalEnginePreset && IsDefaultLocalEndpoint(settings.BaseUrl);

        using var request = new CancellationTokenSource();
        _endpointRequest = request;
        SetEndpointButtonsEnabled(false);
        TranslationStatusLabel.Text = $"正在{operation}…";
        if (fetchModels) ResetFetchedModels();
        try
        {
            (settings, bool managed) = await ResolveEndpointAsync(settings, operation, request.Token);
            if (!ReferenceEquals(_endpointRequest, request)) return;
            if (settings.PresetId == LocalEnginePreset && settings.BaseUrl.Length == 0)
                settings = settings with { BaseUrl = LocalEngineDefaultUrl };

            // Managed llama starts without API authentication. Never forward a form key to a chosen dynamic port.
            string apiKey = managed ? "" : typedKey;
            if (!managed && string.IsNullOrWhiteSpace(apiKey))
            {
                try { apiKey = TranslationSettingsStore.GetApiKeyForEndpoint(_savedSettings, settings.BaseUrl, settings.PresetId); }
                catch (Exception error) when (IsStorageError(error))
                {
                    TranslationStatusLabel.Text = "无法读取已保存的密钥，请重新输入密钥。";
                    return;
                }
            }

            using var translator = TextTranslationEngine.CreateTranslator(settings, apiKey, CreateEndpointHandler?.Invoke());
            if (fetchModels)
            {
                var models = await translator.ListModelsAsync(request.Token);
                if (!ReferenceEquals(_endpointRequest, request)) return;
                _fetchedModels = models;
                RefreshModelChoices();
                TranslationStatusLabel.Text = models.Count == 0
                    ? "接口未返回可选模型，可手动输入模型名。"
                    : $"已拉取 {models.Count} 个模型，可从下拉框选择。";
            }
            else
            {
                await translator.TestConnectionAsync(request.Token);
                if (ReferenceEquals(_endpointRequest, request)) TranslationStatusLabel.Text = "连接成功。";
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or
                                      UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(_endpointRequest, request))
            {
                bool needsLocalSetup = usedDefaultLocalAddress && IsDefaultLocalEndpoint(settings.BaseUrl) &&
                    _localCatalog is { IsEngineBundled: true } && _installedLocalModels.Count == 0;
                string detail = needsLocalSetup && error is TranslationProviderException
                    ? "未检测到外部 llama-server 服务。蓝匣内置 llama-server.exe 已就绪，请先在上方下载或导入至少一个 GGUF 模型后再测试，或点击「检测引擎与显卡」自检。"
                    : error.Message;
                TranslationStatusLabel.Text = $"{operation}失败。{detail}";
            }
        }
        finally
        {
            if (ReferenceEquals(_endpointRequest, request))
            {
                _endpointRequest = null;
                SetEndpointButtonsEnabled(true);
            }
        }
    }

    private async Task<(TranslationSettings Settings, bool Managed)> ResolveEndpointAsync(TranslationSettings settings,
        string operation, CancellationToken token)
    {
        if (settings.PresetId != LocalEnginePreset || !IsLocalEndpoint(settings.BaseUrl) || IsManualLocalEndpoint(settings) ||
            _localCatalog is not { } catalog || _localManager is not { } manager)
            return (settings, false);

        if (RunningLocalServer is { } running && (settings.Model.Length == 0 ||
            string.Equals(settings.Model, running.ModelId, StringComparison.OrdinalIgnoreCase)))
        {
            UseRunningLocalEndpoint(running);
            return (settings with { BaseUrl = running.BaseUrl!, Model = running.ModelId! }, true);
        }
        if (!catalog.IsEngineBundled) return (settings, false);

        string managedId = ManagedModelId(settings);
        var entry = catalog.FindById(managedId.Length > 0 ? managedId : settings.Model);
        if (entry == null && settings.Model.Length == 0 && IsDefaultLocalEndpoint(settings.BaseUrl))
            entry = _installedLocalModels.FirstOrDefault();
        if (entry == null) return (settings, false);
        if (HasActiveLocalOperations)
            throw new InvalidOperationException("本地引擎正在执行其他操作，请稍后再测试。");
        if (!catalog.IsDownloaded(entry))
            throw new InvalidOperationException($"本地模型「{entry.DisplayName}」尚未下载或文件缺失，请先在上方下载或导入。");

        TranslationStatusLabel.Text = $"正在自动启动蓝匣内置引擎（{entry.DisplayName}）并{operation}…";
        var started = await StartLocalEngineForEndpointAsync(catalog, manager, entry, token);
        token.ThrowIfCancellationRequested();
        UseRunningLocalEndpoint(started);
        return (settings with { BaseUrl = started.BaseUrl!, Model = started.ModelId! }, true);
    }

    private void UseRunningLocalEndpoint(LocalServerStatus status)
    {
        if (status is not { BaseUrl: { Length: > 0 } url, ModelId: { Length: > 0 } model })
            throw new InvalidOperationException("本地离线引擎未返回有效的接口与模型。");
        bool changed = !string.Equals(TranslationBaseUrlBox.Text, url, StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(TranslationModelBox.Text, model, StringComparison.OrdinalIgnoreCase);
        bool wasLoading = _loadingForm;
        _loadingForm = true;
        try
        {
            TranslationBaseUrlBox.Text = url;
            TranslationModelBox.Text = model;
            TranslationApiKeyBox.Clear();
            _explicitLocalModelId = model;
            _endpointEditedManually = false;
        }
        finally { _loadingForm = wasLoading; }
        if (changed) ResetFetchedModels();
        UpdateApiKeyControls();
    }

    private static bool IsLocalEndpoint(string baseUrl) => baseUrl.Length == 0 ||
        (Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) && address.IsLoopback &&
         address.Scheme is "http" or "https");

    private static bool IsDefaultLocalEndpoint(string baseUrl) => baseUrl.Length == 0 ||
        (Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) && address.IsLoopback &&
         address.Scheme == Uri.UriSchemeHttp && address.Port == 8080 &&
         address.AbsolutePath.TrimEnd('/') is "" or "/v1");

    private bool IsManualLocalEndpoint(TranslationSettings endpoint)
    {
        if (IsDefaultLocalEndpoint(endpoint.BaseUrl) ||
            string.Equals(_explicitLocalModelId, endpoint.Model, StringComparison.OrdinalIgnoreCase))
            return false;
        if (_endpointEditedManually) return true;
        var saved = TranslationSettingsStore.GetSavedProvider(_savedSettings, LocalEnginePreset);
        return saved is { PresetId: LocalEnginePreset, LocalModelId: "" } &&
            string.Equals(saved.BaseUrl, endpoint.BaseUrl, StringComparison.OrdinalIgnoreCase);
    }

    private void SetEndpointButtonsEnabled(bool isEnabled)
    {
        TranslationFetchModelsButton.IsEnabled = isEnabled;
        TranslationTestButton.IsEnabled = isEnabled;
    }

    private void PromptPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingForm && _store is not null) UpdatePromptFields();
    }

    private void UpdatePromptFields()
    {
        bool custom = TextTranslationEngine.IsOpenAiCompatible(SelectedPresetId) &&
            TranslationPromptPresetBox.SelectedValue is "custom";
        TranslationCustomPromptFields.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        TranslationCustomPromptFields.IsEnabled = custom;
    }

    private TranslationSettings ReadEndpointSettings() => _savedSettings with
    {
        PresetId = SelectedPresetId,
        BaseUrl = TranslationBaseUrlBox.Text.Trim(),
        Model = TranslationModelBox.Text.Trim(),
        AppId = TranslationAppIdBox.Text.Trim(),
        Region = TranslationRegionBox.SelectedValue as string ?? "ap-guangzhou",
        TargetLanguage = TranslationTargetLanguageBox.SelectedValue as string ?? _savedSettings.TargetLanguage,
        TimeoutSeconds = ReadInteger(TranslationTimeoutBox, "超时", 5, 600),
    };

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        TranslationSettings settings;
        try
        {
            var endpoint = ReadEndpointSettings();
            bool isOpenAi = TextTranslationEngine.IsOpenAiCompatible(endpoint.PresetId);
            settings = endpoint with
            {
                TargetLanguage = TranslationTargetLanguageBox.SelectedValue as string ?? _savedSettings.TargetLanguage,
                PromptPreset = TranslationPromptPresetBox.SelectedValue as string ?? _savedSettings.PromptPreset,
                CustomSystemPrompt = TranslationSystemPromptBox.Text,
                CustomUserPrompt = TranslationUserPromptBox.Text,
                ContextWindow = isOpenAi ? ReadInteger(TranslationContextWindowBox, "上下文句数", 0, 10) : _savedSettings.ContextWindow,
                Stream = TranslationStreamBox.IsChecked == true,
                GlossaryPlaceholderProtection = TranslationGlossaryProtectionBox.IsChecked == true,
                Temperature = isOpenAi ? ReadTemperature(TranslationTemperatureBox.Text) : _savedSettings.Temperature,
                RequestIntervalMs = ReadInteger(TranslationRequestIntervalBox, "请求间隔", 0, 10000),
                MaxConcurrency = ReadInteger(TranslationMaxConcurrencyBox, "并发数", 1, 4),
                LocalModelId = ManagedModelId(endpoint),
            };
            if (settings.BaseUrl.Length > 0) TextTranslationEngine.NormalizeEndpointUri(settings.BaseUrl, settings.PresetId);
            if (settings.PresetId == "mymemory" && settings.AppId.Length > 0)
            {
                using var _ = new MyMemoryTranslator(settings with { BaseUrl = settings.BaseUrl.Length > 0 ? settings.BaseUrl : TextTranslationEngine.DefaultBaseUrl("mymemory") });
            }
        }
        catch (Exception error) when (error is FormatException or ArgumentException)
        {
            TranslationSaveStatusLabel.Text = error.Message;
            return;
        }

        try
        {
            string apiKey = TranslationApiKeyBox.Password;
            if (!string.IsNullOrWhiteSpace(apiKey) && settings.BaseUrl.Length == 0)
            {
                TranslationSaveStatusLabel.Text = "请先填写接口地址，再保存此密钥。";
                return;
            }
            settings = settings with { GlobalGlossary = _store.Load().GlobalGlossary };
            _savedSettings = _store.Save(settings, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            TranslationSaveStatusLabel.Text = "无法保存翻译设置，请检查设置文件和写入权限。";
            return;
        }

        CancelPendingRequests();
        // The entered key now belongs to this saved endpoint.
        _loadingForm = true;
        TranslationApiKeyBox.Clear();
        _loadingForm = false;
        UpdateProviderFields();
        UpdateApiKeyControls();
        TranslationSaveStatusLabel.Text = "翻译设置已保存。";
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private string ManagedModelId(TranslationSettings endpoint)
    {
        if (endpoint.PresetId != LocalEnginePreset || !IsLocalEndpoint(endpoint.BaseUrl)) return "";
        if (_explicitLocalModelId is { } selected && string.Equals(endpoint.Model, selected, StringComparison.OrdinalIgnoreCase))
            return selected;
        var profile = TranslationSettingsStore.GetSavedProvider(_savedSettings, endpoint.PresetId);
        if (profile is not { PresetId: LocalEnginePreset } || IsManualLocalEndpoint(endpoint) ||
            !string.Equals(endpoint.Model, profile.Model, StringComparison.OrdinalIgnoreCase))
            return "";
        if (profile.LocalModelId is string savedId)
            return string.Equals(endpoint.Model, savedId, StringComparison.OrdinalIgnoreCase) ? savedId : "";

        // Older inactive profiles only saved the endpoint and model, not the managed selection.
        return string.Equals(endpoint.BaseUrl, profile.BaseUrl, StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var address) && address.IsLoopback &&
            _localCatalog?.FindById(endpoint.Model) is { } local ? local.Id : "";
    }

    private static int ReadInteger(TextBox box, string label, int minimum, int maximum)
    {
        if (int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value) &&
            value >= minimum && value <= maximum)
            return value;
        throw new FormatException($"{label}请输入 {minimum} 到 {maximum} 的整数。");
    }

    private static double ReadTemperature(string input)
    {
        const NumberStyles styles = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite |
                                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if ((double.TryParse(input, styles, CultureInfo.CurrentCulture, out double value) ||
             double.TryParse(input, styles, CultureInfo.InvariantCulture, out value)) && value >= 0 && value <= 1.5)
            return value;
        throw new FormatException("温度请输入 0 到 1.5 的数字。");
    }

    private bool UseProjectGlossary => TranslationGlossaryScopeBox.SelectedValue is "project";

    private ObservableCollection<GlossaryRow> CurrentGlossary => UseProjectGlossary ? _projectGlossary : _globalGlossary;

    private bool CanEditGlossary => UseProjectGlossary
        ? _projectGlossaryLoaded && _project is { Document.Imported: false }
        : _globalGlossaryLoaded;

    private static ObservableCollection<GlossaryRow> ReadGlossaryRows(IEnumerable<GlossaryEntry> entries) =>
        new(entries.Select(entry => new GlossaryRow(entry.Source, entry.Target, entry.Note)));

    private void GlossaryScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingForm && _store is not null) BindGlossaryScope();
    }

    private void BindGlossaryScope()
    {
        TranslationGlossaryGrid.IsReadOnly = !CanEditGlossary;
        TranslationGlossaryGrid.ItemsSource = CurrentGlossary;
        TranslationAddGlossaryButton.IsEnabled = CanEditGlossary;
        TranslationDeleteGlossaryButton.IsEnabled = CanEditGlossary && TranslationGlossaryGrid.SelectedItems.Count > 0;
        TranslationSaveGlossaryButton.IsEnabled = CanEditGlossary;
        TranslationImportSpeakersButton.IsEnabled = CanEditGlossary && _project is not null;
        TranslationGlossaryStatusLabel.Text = UseProjectGlossary
            ? !_projectGlossaryLoaded ? "无法读取当前项目术语表。" :
              _project is { Document.Imported: true } ? "当前项目以只读方式导入。" : ""
            : !_globalGlossaryLoaded ? "无法读取全局术语表。" : "";
    }

    private void GlossarySelectionChanged(object sender, SelectionChangedEventArgs e) =>
        TranslationDeleteGlossaryButton.IsEnabled = CanEditGlossary && TranslationGlossaryGrid.SelectedItems.Count > 0;

    private void AddGlossaryEntry(object sender, RoutedEventArgs e)
    {
        if (!CanEditGlossary || !CommitGlossaryEdit()) return;
        var row = new GlossaryRow();
        CurrentGlossary.Add(row);
        TranslationGlossaryGrid.SelectedItem = row;
        TranslationGlossaryGrid.ScrollIntoView(row);
        TranslationGlossaryGrid.CurrentCell = new DataGridCellInfo(row, TranslationGlossaryGrid.Columns[0]);
        TranslationGlossaryGrid.Focus();
        TranslationGlossaryGrid.BeginEdit();
        TranslationGlossaryStatusLabel.Text = "";
    }

    private void DeleteGlossaryEntries(object sender, RoutedEventArgs e)
    {
        if (!CanEditGlossary || !CommitGlossaryEdit()) return;
        foreach (var row in TranslationGlossaryGrid.SelectedItems.OfType<GlossaryRow>().ToArray())
            CurrentGlossary.Remove(row);
        TranslationGlossaryStatusLabel.Text = "";
    }

    private void ImportSpeakers(object sender, RoutedEventArgs e)
    {
        if (_project is null || !CanEditGlossary || !CommitGlossaryEdit()) return;
        var glossary = CurrentGlossary;
        var sources = new HashSet<string>(glossary.Select(row => row.Source.Trim()), StringComparer.Ordinal);
        var speakers = _project.Lines.Select(line => line.Speaker?.Trim())
            .Where(speaker => !string.IsNullOrEmpty(speaker)).OrderBy(speaker => speaker, StringComparer.CurrentCultureIgnoreCase);
        int added = 0;
        foreach (string? speaker in speakers)
        {
            if (speaker is not null && sources.Add(speaker))
            {
                glossary.Add(new GlossaryRow(speaker));
                added++;
            }
        }
        TranslationGlossaryStatusLabel.Text = added > 0
            ? $"已导入 {added} 位说话人，保存术语表后生效。"
            : "当前项目没有可新增的说话人。";
    }

    private bool CommitGlossaryEdit() => TranslationGlossaryGrid.CommitEdit(DataGridEditingUnit.Cell, true) &&
                                         TranslationGlossaryGrid.CommitEdit(DataGridEditingUnit.Row, true);

    private void SaveGlossary(object sender, RoutedEventArgs e)
    {
        if (_store is null || !CanEditGlossary || !CommitGlossaryEdit()) return;
        List<GlossaryEntry> entries = [];
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in CurrentGlossary)
        {
            string source = row.Source.Trim();
            string target = row.Target.Trim();
            string note = row.Note.Trim();
            if (source.Length == 0)
            {
                if (target.Length == 0 && note.Length == 0) continue;
                TranslationGlossaryStatusLabel.Text = "填写译文或备注的词条需要原文。";
                return;
            }
            if (!sources.Add(source))
            {
                TranslationGlossaryStatusLabel.Text = "术语表有重复的原文，请合并后保存。";
                return;
            }
            entries.Add(new GlossaryEntry(source, target, note));
        }

        try
        {
            if (UseProjectGlossary && _project is { } project)
                TranslationSettingsStore.SaveProjectGlossary(project, entries);
            else
                _savedSettings = _store.Save(_store.Load() with { GlobalGlossary = entries });
        }
        catch (Exception error) when (IsStorageError(error))
        {
            TranslationGlossaryStatusLabel.Text = "无法保存术语表，请检查写入权限。";
            return;
        }

        UpdateApiKeyControls();
        TranslationGlossaryStatusLabel.Text = "术语表已保存。";
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            InvalidOperationException or ArgumentException or CryptographicException or NotSupportedException;

    private sealed record EndpointPreset(string Id, string Name, string BaseUrl);

    private sealed record Choice(string Id, string Name);

    private sealed class GlossaryRow(string source = "", string target = "", string note = "")
    {
        public string Source { get; set; } = source;
        public string Target { get; set; } = target;
        public string Note { get; set; } = note;
    }
}
