using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task043EndpointKeyTests
{
    private const string DeepSeek = "https://api.deepseek.com/v1";
    private const string Ollama = "http://127.0.0.1:11434/v1";
    private const string Llama = "http://127.0.0.1:8080/v1";
    private const string FixtureKey = "task043-test-credential";

    internal static void RunCore(string root, Action<string, Action> test)
    {
        test("TASK-043 密钥提示与实际取用共用接口来源匹配", () =>
        {
            var saved = SaveFixtureKey(root, "key-origin").Load();
            string sameOrigin = "https://API.DEEPSEEK.COM:443/another/path";
            Check(TranslationSettingsStore.HasSavedApiKeyForEndpoint(saved, sameOrigin) &&
                TranslationSettingsStore.GetApiKeyForEndpoint(saved, sameOrigin) == FixtureKey,
                "同协议、主机、端口的接口应匹配已保存的密钥。");

            foreach (var (url, preset) in new (string, string)[]
            {
                (Ollama, "ollama"),
                (Llama, "llama-server"),
                ("http://api.deepseek.com/v1", "openai-compatible"),
                ("https://api.deepseek.com:8443/v1", "openai-compatible"),
                ("https://api.deepseek.com.example.invalid/v1", "openai-compatible"),
                ("无效的接口", "openai-compatible"),
            })
            {
                Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(saved, url, preset) &&
                    TranslationSettingsStore.GetApiKeyForEndpoint(saved, url, preset).Length == 0,
                    "提示或取用未拒绝不同来源的接口 " + url);
            }
            Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(saved, DeepSeek, "deepl-free"),
                "未选中对应服务类型时不应匹配密钥。");
        });

        test("TASK-043 查询旧配置的已保存密钥不尝试解密", () =>
        {
            var profile = new ProviderProfile("openai-compatible", DeepSeek, EncryptedApiKey: "invalid-base64!");
            var legacy = new TranslationSettings
            {
                PresetId = "mymemory",
                SavedProviders = new(StringComparer.Ordinal) { ["openai"] = profile },
            };
            Check(TranslationSettingsStore.HasSavedApiKeyForEndpoint(legacy, DeepSeek, "openai-compatible"),
                "旧配置无显式来源时，应按保存的接口地址匹配且不检查密文能否解密。");
            Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(legacy, Ollama, "ollama"),
                "旧配置的密钥仅能与原保存来源匹配。");
            bool readRejected = false;
            try { TranslationSettingsStore.GetApiKeyForEndpoint(legacy, DeepSeek, "openai-compatible"); }
            catch (CryptographicException) { readRejected = true; }
            Check(readRejected, "真实取用应报告损坏的密文。");

            legacy.SavedProviders["openai"] = profile with { EncryptedApiKeyOrigin = "" };
            Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(legacy, DeepSeek, "openai-compatible"),
                "显式空来源的密钥不应重新绑定到现有接口。");
        });

        test("TASK-043 原子清除已绑定的非当前服务密钥并保留其他服务", () =>
        {
            const string fixture = "key-clear-inactive";
            const string libreUrl = "http://127.0.0.1:5000";
            const string deepLUrl = "https://api-free.deepl.com/v2";
            const string libreKey = "task043-libre-fixture-credential";
            const string deepLKey = "task043-deepl-fixture-credential";
            var store = SaveFixtureKey(root, fixture);
            var libre = store.Save(store.Load() with { PresetId = "libretranslate", BaseUrl = libreUrl }, libreKey);
            store.Save(libre with { PresetId = "deepl-free", BaseUrl = deepLUrl }, deepLKey);

            string path = Path.Combine(root, fixture, "translator-settings.json");
            byte[] saved = File.ReadAllBytes(path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            DateTime writeTime = File.GetLastWriteTimeUtc(path);
            var unchanged = store.ClearApiKeyForEndpoint(Ollama, "ollama");
            Check(TranslationSettingsStore.HasSavedApiKeyForEndpoint(unchanged, DeepSeek, "openai-compatible") &&
                saved.AsSpan().SequenceEqual(File.ReadAllBytes(path)) && File.GetLastWriteTimeUtc(path) == writeTime,
                "来源不匹配时不应清除密钥或重写设置文件。");

            store.ClearApiKeyForEndpoint("https://api.deepseek.com/v2", "openai-compatible");
            var updated = store.Load();
            Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(updated, DeepSeek, "openai-compatible"),
                "按匹配来源清除后，重新加载仍有非当前服务的密钥。");
            Check(updated.PresetId == "deepl-free" && updated.BaseUrl == deepLUrl &&
                TranslationSettingsStore.GetApiKeyForEndpoint(updated, deepLUrl) == deepLKey &&
                TranslationSettingsStore.GetApiKeyForEndpoint(updated, libreUrl, "libretranslate") == libreKey,
                "清除非当前服务密钥时改变了生效配置或影响了其他密钥。");
        });
    }

    internal static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-043 WPF 密钥提示随接口来源和预设切换实时更新", () =>
        {
            var (page, _) = NewKeyPage(root, "key-hint");
            var preset = Get<ComboBox>(page, "TranslationPresetBox");
            var url = Get<TextBox>(page, "TranslationBaseUrlBox");
            CheckKeyState(page, visible: true, canClear: true);

            preset.SelectedValue = "ollama";
            Check(url.Text == Ollama, "切到 Ollama 时接口地址不正确。");
            CheckKeyState(page, visible: false, canClear: false);
            preset.SelectedValue = "llama-server";
            Check(url.Text == Llama, "切到未启动的 llama-server 时接口地址不正确。");
            CheckKeyState(page, visible: false, canClear: false);

            preset.SelectedValue = "openai-compatible";
            Check(url.Text == DeepSeek && Get<TextBox>(page, "TranslationModelBox").Text == "deepseek-chat",
                "返回已保存的预设时，未恢复 DeepSeek 接口与模型。");
            CheckKeyState(page, visible: true, canClear: true);

            url.Text = "https://api.deepseek.com:8443/v1";
            CheckKeyState(page, visible: false, canClear: false);
            url.Text = "https://API.DEEPSEEK.COM:443/v2";
            CheckKeyState(page, visible: true, canClear: true);
            url.Text = "无效的接口";
            CheckKeyState(page, visible: false, canClear: false);
            url.Text = DeepSeek;
            CheckKeyState(page, visible: true, canClear: true);
        });

        test("TASK-043 WPF 清空其他接口的临时输入时保留已保存的密钥", () =>
        {
            var (page, store) = NewKeyPage(root, "key-clear");
            Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = "ollama";
            var password = Get<PasswordBox>(page, "TranslationApiKeyBox");
            password.Password = "unsaved-test-value";
            CheckKeyState(page, visible: false, canClear: true);
            Get<Button>(page, "TranslationClearApiKeyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(password.Password.Length == 0, "清除按钮未清除当前输入的临时密钥。");
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(store.Load(), DeepSeek) == FixtureKey,
                "清除其他接口的临时输入时影响了 DeepSeek 已保存的密钥。");

            Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = "openai-compatible";
            CheckKeyState(page, visible: true, canClear: true);
            Get<Button>(page, "TranslationClearApiKeyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckKeyState(page, visible: false, canClear: false);
            Check(TranslationSettingsStore.GetApiKeyForEndpoint(store.Load(), DeepSeek).Length == 0,
                "清除按钮未删除当前接口所绑定的密钥。");
        });
    }

    private static (TranslationSettingsPage Page, TranslationSettingsStore Store) NewKeyPage(string root, string name)
    {
        var store = SaveFixtureKey(root, name);
        var page = new TranslationSettingsPage();
        page.Bind(store, null);
        return (page, store);
    }

    private static TranslationSettingsStore SaveFixtureKey(string root, string name)
    {
        var store = new TranslationSettingsStore(Path.Combine(root, name, "translator-settings.json"));
        store.Save(new TranslationSettings { PresetId = "openai-compatible", BaseUrl = DeepSeek, Model = "deepseek-chat" }, FixtureKey);
        return store;
    }

    private static T Get<T>(FrameworkElement page, string name) where T : FrameworkElement =>
        page.FindName(name) is T control ? control : throw new InvalidDataException("缺少控件 " + name);

    private static void CheckKeyState(TranslationSettingsPage page, bool visible, bool canClear)
    {
        Check(Get<FrameworkElement>(page, "TranslationSavedKeyHint").Visibility ==
                (visible ? Visibility.Visible : Visibility.Collapsed) &&
            Get<Button>(page, "TranslationClearApiKeyButton").IsEnabled == canClear,
            "接口 " + Get<TextBox>(page, "TranslationBaseUrlBox").Text + " 的密钥提示或清除按钮状态不正确。");
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidDataException(failure);
    }
}
