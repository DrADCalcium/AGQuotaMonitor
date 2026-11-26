using System.Globalization;

namespace QuotaMonitor.Core;

public readonly record struct QuotaPoolLabel(string First, string? Second)
{
    public const int LineLimit = 8;

    public static QuotaPoolLabel Wrap(string name)
    {
        var text = new StringInfo(string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        if (text.LengthInTextElements <= LineLimit) return new(text.String, null);

        var first = LineLimit;
        for (var i = LineLimit; i > 0; i--)
        {
            if (text.SubstringByTextElements(i, 1) != " ") continue;
            first = i;
            break;
        }

        var remaining = new StringInfo(text.SubstringByTextElements(first).TrimStart());
        var second = remaining.LengthInTextElements <= LineLimit ? remaining.String :
            remaining.SubstringByTextElements(0, LineLimit - 1).TrimEnd() + "\u2026";
        return new(text.SubstringByTextElements(0, first), second);
    }
}
