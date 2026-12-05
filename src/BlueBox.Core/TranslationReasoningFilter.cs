using System.Text;

namespace BlueBox.Core;

internal sealed class TranslationReasoningFilter(Action<string>? onDelta = null)
{
    private const string Opening = "<think>";
    private const string Closing = "</think>";
    private readonly StringBuilder result = new();
    private readonly StringBuilder unclassified = new();
    private readonly StringBuilder trailingWhitespace = new();
    private int thinkDepth;
    private int published;
    private string tagFragment = "";
    private bool answerBoundaryKnown;

    public void Append(string? content, bool hasSeparateReasoning = false)
    {
        // A plain prefix can still turn out to be prefill reasoning if a later chunk closes it.
        if (hasSeparateReasoning && thinkDepth == 0 && unclassified.Length == 0)
            ConfirmBoundary();
        if (string.IsNullOrEmpty(content)) return;

        ReadOnlySpan<char> remaining = tagFragment.Length == 0 ? content : tagFragment + content;
        tagFragment = "";
        while (!remaining.IsEmpty)
        {
            var tagStart = remaining.IndexOf('<');
            if (tagStart < 0)
            {
                AppendOutside(remaining);
                break;
            }
            AppendOutside(remaining[..tagStart]);
            remaining = remaining[tagStart..];
            if (remaining.StartsWith(Opening, StringComparison.OrdinalIgnoreCase))
            {
                thinkDepth++;
                remaining = remaining[Opening.Length..];
            }
            else if (remaining.StartsWith(Closing, StringComparison.OrdinalIgnoreCase))
            {
                if (thinkDepth > 0)
                    thinkDepth--;
                else
                    unclassified.Clear();
                if (thinkDepth == 0) ConfirmBoundary();
                remaining = remaining[Closing.Length..];
            }
            else if (Opening.AsSpan().StartsWith(remaining, StringComparison.OrdinalIgnoreCase) ||
                     Closing.AsSpan().StartsWith(remaining, StringComparison.OrdinalIgnoreCase))
            {
                tagFragment = remaining.ToString();
                break;
            }
            else
            {
                AppendOutside(remaining[..1]);
                remaining = remaining[1..];
            }
        }
        Publish();
    }

    public string Complete()
    {
        AppendOutside(tagFragment);
        ConfirmBoundary();
        Publish();
        return result.ToString();
    }

    private void AppendOutside(ReadOnlySpan<char> text)
    {
        if (thinkDepth > 0 || text.IsEmpty) return;
        if (answerBoundaryKnown)
            AppendConfirmed(text);
        else
            unclassified.Append(unclassified.Length == 0 ? text.TrimStart() : text);
    }

    private void ConfirmBoundary()
    {
        if (answerBoundaryKnown) return;
        answerBoundaryKnown = true;
        if (unclassified.Length == 0) return;
        AppendConfirmed(unclassified.ToString());
        unclassified.Clear();
    }

    private void AppendConfirmed(ReadOnlySpan<char> text)
    {
        if (result.Length == 0) text = text.TrimStart();
        var visible = text.TrimEnd();
        if (!visible.IsEmpty)
        {
            result.Append(trailingWhitespace).Append(visible);
            trailingWhitespace.Clear();
        }
        trailingWhitespace.Append(text[visible.Length..]);
    }

    private void Publish()
    {
        if (onDelta == null || published == result.Length) return;
        var delta = result.ToString(published, result.Length - published);
        published = result.Length;
        onDelta(delta);
    }
}
