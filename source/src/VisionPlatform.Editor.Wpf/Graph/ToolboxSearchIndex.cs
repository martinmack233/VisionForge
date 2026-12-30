using System.Text;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;

namespace VisionPlatform.Editor.Wpf.Graph;

public sealed record ToolboxSearchResult(NodeAuthoringDefinition Definition, string EnglishName,
    string? OperationHint = null, string? EnglishOperationHint = null)
{
    public string TypeId => Definition.TypeId;
    public string DisplayName => UiText.Term(Definition.DisplayName, false);
    public string Category => Definition.Category;
}

internal sealed class ToolboxSearchIndex(IEnumerable<NodeAuthoringDefinition> definitions)
{
    private static readonly int Missing = int.MaxValue;
    private readonly Entry[] _entries = definitions.Select(CreateEntry).ToArray();

    private sealed record Label(string Compact, string[] Words);
    private sealed record Operation(Label[] Labels, string ChineseHint, string EnglishHint);
    private sealed record Entry(ToolboxSearchResult Result, Label[] Labels, Operation[] Operations);

    public IEnumerable<(ToolboxSearchResult Result, (int Whole, int Weakest, int Total, int Source) Rank)> Find(
        string search, string category, IReadOnlySet<string>? allowed)
    {
        var words = Split(search);
        var terms = words.Distinct(StringComparer.Ordinal).ToArray();
        // Preserve word repetition and order when checking a full display name or alias.
        var compact = string.Concat(words);
        foreach (var entry in _entries)
        {
            if (allowed is not null && !allowed.Contains(entry.Result.TypeId) ||
                category != "全部算法" && category != entry.Result.Category) continue;
            if (terms.Length == 0)
            {
                yield return (entry.Result, (0, 0, 0, 0));
                continue;
            }

            var primary = terms.Select(term => Rank(term, entry.Labels)).ToArray();
            var best = primary.ToArray();
            var operationRanks = new List<(Operation Operation, int[] Scores)>();
            foreach (var operation in entry.Operations)
            {
                var scores = terms.Select(term => Rank(term, operation.Labels)).ToArray();
                for (var i = 0; i < scores.Length; i++) best[i] = Math.Min(best[i], scores[i]);
                operationRanks.Add((operation, scores));
            }
            if (best.Contains(Missing)) continue;
            var directExact = IsExact(compact, entry.Labels);
            var anyExact = directExact || entry.Operations.Any(op => IsExact(compact, op.Labels));
            var hint = GetHint(compact, primary, best, operationRanks);
            var result = hint is null ? entry.Result : entry.Result with
            { OperationHint = hint.ChineseHint, EnglishOperationHint = hint.EnglishHint };
            yield return (result, (anyExact ? 0 : 1, best.Max(), best.Sum(), directExact || primary.SequenceEqual(best) ? 0 : 1));
        }
    }

    private static Operation? GetHint(string compact, int[] primary, int[] best,
        List<(Operation Operation, int[] Scores)> operations)
    {
        Operation? hint = null;
        var exact = false;
        var ambiguous = false;
        foreach (var (operation, scores) in operations)
        {
            var wholeOperation = IsExact(compact, operation.Labels);
            if (exact && !wholeOperation) continue;
            var contributes = wholeOperation;
            var covers = true;
            for (var i = 0; i < scores.Length; i++)
            {
                covers &= Math.Min(primary[i], scores[i]) == best[i];
                contributes |= scores[i] < primary[i];
            }
            if (!covers || !contributes) continue;
            if (hint is not null && exact == wholeOperation) ambiguous = true;
            else { hint = operation; exact = wholeOperation; ambiguous = false; }
        }
        return ambiguous ? null : hint;
    }

    private static Entry CreateEntry(NodeAuthoringDefinition definition)
    {
        var english = definition.EnglishDisplayName ?? UiText.EnglishLabel(definition.TypeId);
        var translated = UiText.GetEnglishExact(definition.DisplayName);
        var labels = CreateLabels([definition.DisplayName, UiText.Term(definition.DisplayName, false), english, translated, definition.TypeId, .. definition.SearchAliases]);
        var operations = new List<Operation>();
        if (definition.SearchOperations.Count > 0)
        {
            var fields = ParameterMetadataService.Describe(definition).Fields
                .Where(field => field.Kind == ParameterKind.Enum).ToDictionary(field => field.Path, StringComparer.Ordinal);
            foreach (var group in definition.SearchOperations.GroupBy(operation => operation.ParameterPath))
            {
                if (!fields.TryGetValue(group.Key, out var field)) continue;
                var choices = EnumPresentation.Choices(field).ToDictionary(choice => choice.Key, StringComparer.Ordinal);
                var fieldEnglish = EnumPresentation.EnglishLabel(field.Label, field.Path);
                foreach (var operation in group)
                {
                    if (!choices.TryGetValue(operation.Value, out var choice)) continue;
                    operations.Add(new(CreateLabels([choice.Label, choice.EnglishLabel, choice.Key, .. operation.Aliases]),
                        $"{field.Label} → {choice.Label}", $"{fieldEnglish} → {choice.EnglishLabel}"));
                }
            }
        }
        return new(new(definition, english), labels, operations.ToArray());
    }

    private static Label[] CreateLabels(IEnumerable<string> labels) => labels.Where(s => !string.IsNullOrWhiteSpace(s))
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(s =>
        {
            var words = Split(UiText.EnglishLabel(s));
            return new Label(string.Concat(words), words);
        }).Where(label => label.Compact.Length > 0).ToArray();

    private static bool IsExact(string term, Label[] labels) => labels.Any(label => label.Compact == term);

    private static int Rank(string term, Label[] labels)
    {
        if (IsExact(term, labels)) return 0;
        if (labels.Any(label => label.Compact.StartsWith(term, StringComparison.Ordinal))) return 1;
        if (labels.Any(label => label.Compact.Contains(term, StringComparison.Ordinal))) return 2;
        if (term.Length >= 2 && term.EnumerateRunes().All(IsHan) &&
            labels.Any(label => Abbreviates(term, label.Compact))) return 3;
        if (term.Length >= 5 && IsEnglishWord(term) && labels.Any(label =>
            (IsEnglishWord(label.Compact) && OneEdit(term, label.Compact)) ||
            label.Words.Any(word => IsEnglishWord(word) && OneEdit(term, word)))) return 3;
        return Missing;
    }

    private static bool Abbreviates(string term, string label)
    {
        if (term.Length >= label.Length) return false;
        for (var start = label.IndexOf(term[0]); start >= 0 && start <= label.Length - term.Length;
            start = label.IndexOf(term[0], start + 1))
        {
            var matched = 1;
            var limit = Math.Min(label.Length, start + term.Length + 2);
            for (var i = start + 1; i < limit; i++)
                if (label[i] == term[matched] && ++matched == term.Length) return true;
        }
        return false;
    }

    private static bool IsEnglishWord(string value) => value.Length >= 4 && value.All(c => c is >= 'a' and <= 'z');

    private static bool OneEdit(string first, string second)
    {
        if (Math.Abs(first.Length - second.Length) > 1) return false;
        if (first.Length > second.Length) (first, second) = (second, first);
        var i = 0;
        while (i < first.Length && first[i] == second[i]) i++;
        if (i == first.Length) return true;
        if (first.Length < second.Length) return first.AsSpan(i).SequenceEqual(second.AsSpan(i + 1));
        return first.AsSpan(i + 1).SequenceEqual(second.AsSpan(i + 1)) ||
            (i + 1 < first.Length && first[i] == second[i + 1] && first[i + 1] == second[i] &&
             first.AsSpan(i + 2).SequenceEqual(second.AsSpan(i + 2)));
    }

    private static string[] Split(string value)
    {
        var result = new List<string>();
        var word = new StringBuilder();
        var wasHan = false;
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).ToLowerInvariant().EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune)) { FinishWord(); continue; }
            var han = IsHan(rune);
            if (han != wasHan) FinishWord();
            word.Append(rune.ToString());
            wasHan = han;
        }
        FinishWord();
        return result.ToArray();

        void FinishWord()
        {
            if (word.Length == 0) return;
            result.Add(word.ToString());
            word.Clear();
        }
    }

    private static bool IsHan(Rune rune) =>
        rune.Value is >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af;
}
