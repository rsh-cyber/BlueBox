using PsbList = System.Collections.Generic.IReadOnlyList<object?>;
using PsbMap = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace BlueBox.Core;

internal sealed class PsbPoseVariables
{
    private const int MaximumControls = 1024, MaximumOptions = 256;
    private const double MaximumValue = 1_048_576;
    private readonly Dictionary<string, double> values = new(StringComparer.Ordinal);

    private PsbPoseVariables() { }

    internal bool TryGetValue(string key, out double value) => values.TryGetValue(key, out value);

    // EPSelectorControl initializes with Select(0, 0, 0), before any timeline
    // starts. Its options address enabled EPTransitionControls by label.
    // Eluna runtime.rs: init_selector_states and apply_selector_target.
    internal static PsbPoseVariables Read(PsbMap? metadata)
    {
        var reset = new PsbPoseVariables();
        HashSet<string>? transitions = null;
        var selectors = new HashSet<string>(StringComparer.Ordinal);
        foreach (object? item in List(metadata, "selectorControl", MaximumControls))
        {
            if (item is not PsbMap selector) throw Bad("选择器记录无效。");
            if (!Enabled(selector)) continue;
            CheckKeys(selector, "label", "enabled", "optionList", "comment");
            var label = Label(selector);
            transitions ??= ReadTransitions(metadata);
            if (!selectors.Add(label) || transitions.Contains(label)) throw Bad("选择器标签与活动控制器冲突。");
            reset.Set(label, 0);

            var options = List(selector, "optionList", MaximumOptions);
            var optionLabels = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] is not PsbMap option) throw Bad("选择器选项无效。");
                CheckKeys(option, "label", "onValue", "offValue");
                string target = Label(option);
                if (!optionLabels.Add(target)) throw Bad("选择器的选项标签重复。");
                double on = Number(Get(option, "onValue"));
                double off = Number(Get(option, "offValue"));
                if (on == off) throw Bad("选择器没有不同的启用和关闭值。");
                // Native keeps the serialized index even when a target is not present.
                if (transitions.Contains(target)) reset.Set(target, i == 0 ? on : off);
            }
        }
        return reset;
    }

    private void Set(string key, double value)
    {
        if (!values.TryAdd(key, value) && values[key] != value)
            throw Bad("多个选择器写入了相互冲突的归零值。");
    }

    private static HashSet<string> ReadTransitions(PsbMap? metadata)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (object? item in List(metadata, "transitionControl", MaximumControls))
        {
            if (item is not PsbMap transition) throw Bad("选择器引用的过渡控制记录无效。");
            if (!Enabled(transition)) continue;
            CheckKeys(transition, "label", "enabled", "comment");
            if (!labels.Add(Label(transition))) throw Bad("活动过渡控制的标签重复。");
        }
        return labels;
    }

    private static PsbList List(PsbMap? map, string key, int maximum)
    {
        if (Get(map, key) is not { } value) return [];
        if (value is not PsbList list || list.Count > maximum) throw Bad("选择器列表无效或超过预算。");
        return list;
    }

    private static string Label(PsbMap map)
    {
        if (Get(map, "label") is not string { Length: > 0 and <= 512 } label ||
            string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))
            throw Bad("选择器或过渡控制的变量标签无效。");
        return label;
    }

    private static bool Enabled(PsbMap map) => Get(map, "enabled") switch
    {
        null => true,
        bool enabled => enabled,
        object value => Number(value) switch
        {
            0 => false,
            1 => true,
            _ => throw Bad("选择器或过渡控制的启用标记无效。")
        }
    };

    private static void CheckKeys(PsbMap map, params string[] known)
    {
        foreach (string key in map.Keys)
            if (!known.Contains(key, StringComparer.Ordinal)) throw Bad("活动选择器或过渡控制包含未获验证的字段。");
    }

    private static double Number(object? value)
    {
        double number = value switch
        {
            int i => i, uint u => u, long l => l, float f => f, double d => d,
            _ => double.NaN
        };
        if (!double.IsFinite(number) || Math.Abs(number) > MaximumValue) throw Bad("选择器的变量值无效或越界。");
        return number;
    }

    private static object? Get(PsbMap? map, string key) => map != null && map.TryGetValue(key, out var value) ? value : null;

    private static InvalidDataException Bad(string reason) => new(reason);
}
