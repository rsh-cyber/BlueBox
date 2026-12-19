using System.Text;

namespace BlueBox.Core;

public static class BlindTestMode
{
    public const string MarkerFileName = "BlueBox.blind-test";
    public const string MarkerValue = "bluebox-blind-test-v1";

    public const string AgentInstructions =
        "本次为指定测试包的独立盲测。仅使用当前测试包随附的蓝匣、说明和用户指定的原始游戏样本，可用本机通用脚本运行时执行本轮自写脚本。" +
        "开始前说明是否已被提供此样本的旧结果或解法。记录为“无已知泄露”“发现先验”或“无法确认”，不抄录旧答案。发现先验时仅作有先验复测。" +
        "使用本轮编号。CLI 在子命令前加 --receipts auto，MCP 在本轮服务器启动参数中启用回执。kirikiri inspect 只读盘点例外，保留轮次，省略 --receipts 和 --recheck。分别记录检索、试读、外部自报和独立复核。" +
        "从全新输出目录开始，可在本轮工作目录自行编写探测、解析和验真脚本。已有提取项目、待审提案、开发源码、" +
        "其他蓝匣构建、外部工具的现成读取方案、历史对话及联网资料均在本轮范围外。" +
        "逐包记录实测结果、实际执行程序和可复现证据，区分已验证、未读通及待核。" +
        "只描述本轮可见库的命中情况，不能据此断言完整库缺失。应用内隔离，宿主未隔离。不要遍历轮次目录的上级。";

    public const string ProposalGuidance =
        "此包用于独立盲测，可能按测试设计裁剪读取能力。按实际读取结果起标题，分别写明主体封包和外围文件的试读、导出数量。" +
        "标明本次实际使用的构建；只有发布清单或独立证据确认应随包提供时，才能将配置差异定性为漏装。";

    // A redirected settings or output directory does not change the executing build.
    public static bool IsActive
    {
        get
        {
            var marker = new FileInfo(Path.Combine(AppContext.BaseDirectory, MarkerFileName));
            try
            {
                if (!marker.Exists || (marker.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                using var file = marker.OpenRead();
                if (file.Length > 128) return false;
                using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                return reader.ReadToEnd().TrimEnd('\r', '\n') == MarkerValue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
