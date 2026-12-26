using FluxKnowledge.Application.Visibility;
using FluxKnowledge.Domain.Knowledge;

namespace FluxKnowledge.Application.IntegrationV1;

/// <summary>Selects passages from long replies without inventing text or cutting through a sentence.</summary>
public static class CodexReplySummary
{
    private const int SummaryBudget = 6_000;
    private const int MaximumExtract = 1_200;
    private const string Label = "Extractive summary of a long Codex reply. ";

    public static string? Create(string original, string normalised, ILocalPrivateContentDisclosure disclosure)
    {
        if (normalised.Length <= KnowledgeItem.MaximumBodyCharacters ||
            !disclosure.CanSummariseCodexReply(original) ||
            (original != normalised && !disclosure.CanSummariseCodexReply(normalised)))
            return null;

        var extracts = Extracts(normalised).ToArray();
        if (extracts.Length == 0) return null;
        var selected = new SortedSet<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var remaining = SummaryBudget;
        void Select(int index)
        {
            var text = extracts[index];
            if (text.Length + 3 > remaining || !seen.Add(text)) return;
            selected.Add(index);
            remaining -= text.Length + 3;
        }

        // Retain the opening and conclusion, then cover the reply progressively from the middle out.
        Select(0);
        Select(extracts.Length - 1);
        for (var parts = 2; parts < 2 * extracts.Length && remaining > 3; parts *= 2)
        {
            for (var i = 1; i < parts; i += 2)
                Select((int)((long)i * extracts.Length / parts));
        }

        // An encoded credential may be recognisable only in isolation, before joining it to prose.
        foreach (var index in selected)
        {
            var text = extracts[index];
            if (disclosure.Evaluate(text, LocalDisclosureKind.KnowledgeWrite).Withheld ||
                disclosure.Evaluate(KnowledgeItem.CanonicaliseBody(text), LocalDisclosureKind.KnowledgeRead).Withheld)
                return null;
        }

        var passages = string.Join(" … ", selected.Select(index => extracts[index]));
        var note = Label + passages;
        var stored = KnowledgeItem.CanonicaliseBody(note);
        if (disclosure.Evaluate(passages, LocalDisclosureKind.KnowledgeWrite).Withheld ||
            disclosure.Evaluate(note, LocalDisclosureKind.KnowledgeWrite).Withheld ||
            disclosure.Evaluate(stored, LocalDisclosureKind.KnowledgeRead).Withheld)
            return null;
        return note;
    }

    private static IEnumerable<string> Extracts(string reply)
    {
        foreach (var line in reply.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var start = 0;
            for (var i = 0; i < line.Length; i++)
            {
                if (i + 1 < line.Length &&
                    (line[i] is not ('.' or '!' or '?' or '؟' or '。') || !char.IsWhiteSpace(line[i + 1])))
                    continue;
                if (i + 1 - start <= MaximumExtract)
                {
                    var text = line[start..(i + 1)].Trim();
                    if (text.Any(char.IsLetterOrDigit)) yield return text;
                }
                start = i + 1;
            }
        }
    }
}
