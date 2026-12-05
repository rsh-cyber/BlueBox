namespace BlueBox.Core;

internal sealed record SiglusVoiceCue(int Number, int? CharacterNumber, int Offset, string Operation);

internal sealed record SiglusDisplayLine(string Text, string Speaker, string Kind, int Offset, int InstructionOffset,
    int SourceLine, int StringSlot, int StringOffset, int? NameSlot, int? NameOffset, int ReadFlag, SiglusVoiceCue? Voice);

internal sealed record SiglusScenarioResult(IReadOnlyList<SiglusDisplayLine> Lines, IReadOnlyList<string> Pending);

internal static class SiglusScenario
{
    private const int MaxDisplayCharacters = 32_768, MaxSpeakerCharacters = 1024;
    internal static SiglusScenarioResult Read(SiglusCompiledScene scene, CancellationToken token,
        SiglusStringEncoding encoding = SiglusStringEncoding.Either)
    {
        var lines = new List<SiglusDisplayLine>();
        var pending = new List<string>();
        int sourceLine = -1;
        SiglusSceneEvent? name = null;
        SiglusVoiceCue? voice = null;
        bool nameUncertain = false, voiceUncertain = false, reportedLongText = false;

        void CloseVoice()
        {
            if (voice != null)
                pending.Add($"0x{voice.Offset:X} · KOE {voice.Number} 与后续文案之间缺少同源行、同执行段证据。");
            voice = null;
            voiceUncertain = false;
        }

        foreach (var item in scene.Events)
        {
            token.ThrowIfCancellationRequested();
            int offset = scene.CodeOffset + item.Offset;
            switch (item.Kind)
            {
                case SiglusEventKind.SourceLine:
                    CloseVoice();
                    sourceLine = item.Value;
                    name = null;
                    nameUncertain = false;
                    break;
                case SiglusEventKind.Boundary:
                    CloseVoice();
                    nameUncertain |= name != null;
                    name = null;
                    break;
                case SiglusEventKind.Name:
                    name = item;
                    nameUncertain = false;
                    break;
                case SiglusEventKind.Voice:
                    if (voice != null || voiceUncertain)
                    {
                        pending.Add($"0x{offset:X} · 同一段文案前有多个 KOE 调用，归属待核。");
                        voice = null;
                        voiceUncertain = true;
                    }
                    else voice = new(item.Value, item.Character < 0 ? null : item.Character, offset, VoiceCommand(item.Command));
                    break;
                case SiglusEventKind.DynamicVoice:
                    pending.Add($"0x{offset:X} · KOE 实参需运行时求值，编号待核。");
                    voice = null;
                    voiceUncertain = true;
                    break;
                case SiglusEventKind.WindowVoice:
                    pending.Add($"0x{offset:X} · 独立消息窗的 KOE 归属待核。");
                    break;
                case SiglusEventKind.Text:
                case SiglusEventKind.WindowText:
                    string? text = scene.TextAt(item.Value, encoding);
                    string? speaker = item.Kind == SiglusEventKind.WindowText ? null : name == null ? "" : scene.TextAt(name.Value.Value, encoding);
                    if (text == null)
                        pending.Add($"0x{offset:X} · 显示指令的值或字符串掩码待核。");
                    else if (text.Length > MaxDisplayCharacters)
                    {
                        if (!reportedLongText) pending.Add($"0x{offset:X} · 单槽显示超出字数预算，原脚本已保留。");
                        reportedLongText = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (speaker?.Length > MaxSpeakerCharacters) speaker = null;
                        bool unknownSpeaker = nameUncertain || speaker == null;
                        if (unknownSpeaker)
                            pending.Add($"0x{offset:X} · 显示指令的说话人待核。");
                        string kind = unknownSpeaker ? "script-text" : string.IsNullOrWhiteSpace(speaker) ? "narration" : "dialogue";
                        lines.Add(new(text, speaker ?? "", kind, offset, item.Offset, sourceLine, item.Value,
                            scene.StringOffset(item.Value), name is { Value: >= 0 } ? name.Value.Value : null,
                            name == null ? null : scene.CodeOffset + name.Value.Offset, item.ReadFlag, voice));
                    }
                    voice = null;
                    voiceUncertain = false;
                    break;
            }
        }
        CloseVoice();
        return new(lines, pending);
    }

    private static string VoiceCommand(int command) => command switch
    {
        90 => "koe_play_wait",
        91 => "koe_play_wait_key",
        _ => "koe",
    };
}
