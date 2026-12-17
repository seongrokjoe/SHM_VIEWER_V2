using ShmViewer.Core.Parser;
using System.Text;

namespace ShmViewer.Core.Impact;

/// <summary>사용자가 입력한 변경점 하나. 파일은 고치지 않고 메모리의 수정본을 만들 때만 쓴다.</summary>
public abstract record HeaderChange
{
    public abstract string Category { get; }
    public abstract string Description { get; }
    /// <summary>이 변경이 직접 바꾸는 심볼 이름 (결과에서 '직접 입력'으로 표시)</summary>
    public abstract IEnumerable<string> Symbols { get; }
}

/// <summary>#define 또는 const 값 변경</summary>
public sealed record ConstantValueChange(HeaderSymbolKind Kind, string Name, string OldExpression, string NewExpression) : HeaderChange
{
    public override string Category => Kind == HeaderSymbolKind.Define ? "#define" : "const";
    public override string Description => $"{Name}: {OldExpression} → {NewExpression}";
    public override IEnumerable<string> Symbols => new[] { Name };
}

/// <summary>#define 또는 const 삭제</summary>
public sealed record ConstantRemoval(HeaderSymbolKind Kind, string Name, string OldExpression) : HeaderChange
{
    public override string Category => Kind == HeaderSymbolKind.Define ? "#define" : "const";
    public override string Description => $"{Name} 삭제 (기존 값 {OldExpression})";
    public override IEnumerable<string> Symbols => new[] { Name };
}

public sealed record EnumMemberRemoval(string EnumName, string MemberName) : HeaderChange
{
    public override string Category => "enum";
    public override string Description => $"{EnumName}: {MemberName} 삭제";
    public override IEnumerable<string> Symbols => new[] { MemberName };
}

/// <summary>enum 멤버의 명시 값 변경. NewExpression이 비어 있으면 명시 값을 지워 자동(이전+1)으로 만든다.</summary>
public sealed record EnumMemberValueChange(string EnumName, string MemberName, string? OldExpression, string? NewExpression) : HeaderChange
{
    public override string Category => "enum";
    public override string Description => $"{EnumName}: {MemberName} {Format(OldExpression)} → {Format(NewExpression)}";
    public override IEnumerable<string> Symbols => new[] { MemberName };
    private static string Format(string? expression) => string.IsNullOrWhiteSpace(expression) ? "(자동)" : "= " + expression;
}

/// <summary>enum 멤버 추가. AfterMember가 null이면 맨 앞에 넣는다.</summary>
public sealed record EnumMemberAddition(string EnumName, string MemberName, string? ValueExpression, string? AfterMember) : HeaderChange
{
    public override string Category => "enum";
    public override string Description => $"{EnumName}: {MemberName}{(string.IsNullOrWhiteSpace(ValueExpression) ? string.Empty : " = " + ValueExpression)} 추가 ({(AfterMember == null ? "맨 앞" : AfterMember + " 뒤")})";
    public override IEnumerable<string> Symbols => new[] { MemberName };
}

/// <summary>사용자가 붙여넣은 선언문. 같은 종류·이름의 원래 선언을 통째로 바꾸고, 없으면 새 선언으로 넣는다.</summary>
public sealed record DeclarationReplacement(HeaderSymbolKind Kind, IReadOnlyList<string> Names, string DisplayName, string Text, bool ReplacesExisting) : HeaderChange
{
    public override string Category => "선언문";
    public override string Description => $"{KindLabel(Kind)} {DisplayName} {(ReplacesExisting ? "선언 교체" : "새 선언 추가")}";
    public override IEnumerable<string> Symbols => Names;

    public static string KindLabel(HeaderSymbolKind kind) => kind switch
    {
        HeaderSymbolKind.Define => "#define",
        HeaderSymbolKind.Const => "const",
        HeaderSymbolKind.Enum => "enum",
        HeaderSymbolKind.Record => "struct",
        _ => "typedef"
    };

    /// <summary>붙여넣은 텍스트를 선언 단위로 나눈다. 알아볼 수 없는 부분이 있으면 errors에 담는다.</summary>
    public static List<DeclarationReplacement> Parse(string text, IReadOnlyList<HeaderSource> sources, out List<string> errors)
    {
        errors = new List<string>();
        var declarations = HeaderSourceScanner.Scan(text);
        // 다른 선언 안에 들어 있는 선언(중첩 struct 등)은 바깥 선언과 함께 바뀌므로 따로 다루지 않는다.
        // const int A = 1, B = 2; 처럼 한 문장(같은 범위)에서 나온 선언은 하나로 묶는다.
        var statements = declarations
            .Where(d => !declarations.Any(o => o.Start <= d.Start && d.End <= o.End && (o.Start, o.End) != (d.Start, d.End)))
            .GroupBy(d => (d.Start, d.End))
            .Select(g => g.ToList())
            .OrderBy(g => g[0].Start)
            .ToList();

        // 선언으로 인식되지 않은 텍스트가 남아 있으면 알려준다.
        var covered = new bool[text.Length];
        foreach (var group in statements)
            for (var i = group[0].Start; i < group[0].End && i < text.Length; i++) covered[i] = true;
        var stripped = HeaderSourceScanner.StripComments(text);
        var leftover = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
            if (!covered[i]) leftover.Append(stripped[i]);
        var rest = leftover.ToString().Trim();
        if (rest.Length > 0)
            errors.Add("선언으로 인식하지 못한 내용: " + (rest.Length > 80 ? rest[..80] + "…" : rest));

        var existing = sources.SelectMany(s => HeaderSourceScanner.Scan(s.Content)).ToList();
        var result = new List<DeclarationReplacement>();
        foreach (var group in statements)
        {
            var first = group[0];
            var names = group.SelectMany(d => d.Names).Distinct().ToList();
            if (names.Count == 0)
            {
                errors.Add($"이름이 없는 선언은 교체할 대상을 찾을 수 없습니다: {Abbreviate(first.Text)}");
                continue;
            }
            var replaces = existing.Any(d => d.Kind == first.Kind && names.Any(d.HasName));
            var display = first.Kind == HeaderSymbolKind.Const ? string.Join(", ", names) : first.Key;
            result.Add(new DeclarationReplacement(first.Kind, names, display, text[first.Start..first.End], replaces));
        }
        return result;
    }

    private static string Abbreviate(string text)
    {
        var single = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        return single.Length > 60 ? single[..60] + "…" : single;
    }
}

public sealed class ChangeApplication
{
    public List<HeaderSource> Sources { get; } = new();
    public List<string> Errors { get; } = new();
    public HashSet<string> DirectSymbols { get; } = new(StringComparer.Ordinal);
}

/// <summary>원문에 변경점을 적용해 메모리 수정본을 만든다.</summary>
public static class HeaderChangeApplier
{
    private sealed record TextEdit(int Start, int Length, string Text, HeaderChange Change, int Sequence);

    /// <param name="scannedSources">원본을 이미 읽은 선언 목록 (없으면 여기서 만든다)</param>
    public static ChangeApplication Apply(IReadOnlyList<HeaderSource> sources, IReadOnlyList<HeaderChange> changes,
        IReadOnlyList<List<HeaderDeclaration>>? scannedSources = null)
    {
        var result = new ChangeApplication();
        var scans = scannedSources?.Count == sources.Count ? scannedSources.ToList() : sources.Select(s => HeaderSourceScanner.Scan(s.Content)).ToList();
        var edits = sources.Select(_ => new List<TextEdit>()).ToList();
        var prepend = new StringBuilder();
        var append = new StringBuilder();
        var sequence = 0;

        void Edit(int file, int start, int length, string text, HeaderChange change)
            => edits[file].Add(new TextEdit(start, length, text, change, sequence++));

        IEnumerable<(int File, HeaderDeclaration Declaration)> Find(Func<HeaderDeclaration, bool> predicate)
            => scans.SelectMany((list, file) => list.Where(predicate).Select(d => (file, d)));

        var removedEnumerators = changes.OfType<EnumMemberRemoval>().Select(r => (r.EnumName, r.MemberName)).ToHashSet();

        foreach (var change in changes)
        {
            foreach (var symbol in change.Symbols) result.DirectSymbols.Add(symbol);
            switch (change)
            {
                case ConstantValueChange value:
                {
                    var found = Find(d => d.Kind == value.Kind && d.HasName(value.Name)).ToList();
                    if (found.Count == 0) { result.Errors.Add($"{value.Category} {value.Name} 정의를 찾을 수 없습니다."); break; }
                    foreach (var (file, d) in found)
                        Edit(file, d.ValueStart, d.ValueEnd - d.ValueStart, (d.ValueStart == d.ValueEnd ? " " : string.Empty) + value.NewExpression.Trim(), change);
                    break;
                }
                case ConstantRemoval removal:
                {
                    var found = Find(d => d.Kind == removal.Kind && d.HasName(removal.Name)).ToList();
                    if (found.Count == 0) { result.Errors.Add($"{removal.Category} {removal.Name} 정의를 찾을 수 없습니다."); break; }
                    foreach (var (file, d) in found)
                    {
                        if (removal.Kind == HeaderSymbolKind.Const && scans[file].Count(o => o.Kind == HeaderSymbolKind.Const && o.Start == d.Start) > 1)
                        {
                            result.Errors.Add($"{removal.Name}은(는) 다른 상수와 한 문장에 선언되어 있어 삭제할 수 없습니다. 선언문 직접 입력으로 문장 전체를 바꿔 주세요.");
                            continue;
                        }
                        Edit(file, d.Start, d.End - d.Start, string.Empty, change);
                    }
                    break;
                }
                case EnumMemberRemoval removal:
                {
                    var found = FindEnumerator(scans, removal.EnumName, removal.MemberName);
                    if (found.Count == 0) { result.Errors.Add($"enum {removal.EnumName}에서 {removal.MemberName}을(를) 찾을 수 없습니다."); break; }
                    foreach (var (file, _, e) in found) Edit(file, e.NameStart, e.RemovalEnd - e.NameStart, string.Empty, change);
                    break;
                }
                case EnumMemberValueChange value:
                {
                    if (removedEnumerators.Contains((value.EnumName, value.MemberName)))
                    {
                        result.Errors.Add($"{value.EnumName}: 삭제하는 멤버 {value.MemberName}의 값은 바꿀 수 없습니다.");
                        break;
                    }
                    var found = FindEnumerator(scans, value.EnumName, value.MemberName);
                    if (found.Count == 0) { result.Errors.Add($"enum {value.EnumName}에서 {value.MemberName}을(를) 찾을 수 없습니다."); break; }
                    foreach (var (file, _, e) in found)
                    {
                        var hasValue = e.ValueExpression != null;
                        if (string.IsNullOrWhiteSpace(value.NewExpression))
                        {
                            if (hasValue) Edit(file, e.NameEnd, e.End - e.NameEnd, string.Empty, change);
                        }
                        else if (hasValue) Edit(file, e.ValueStart, e.End - e.ValueStart, value.NewExpression.Trim(), change);
                        else Edit(file, e.NameEnd, 0, " = " + value.NewExpression.Trim(), change);
                    }
                    break;
                }
                case EnumMemberAddition addition:
                {
                    var text = addition.MemberName.Trim() + (string.IsNullOrWhiteSpace(addition.ValueExpression) ? string.Empty : " = " + addition.ValueExpression.Trim());
                    if (addition.AfterMember == null)
                    {
                        var enums = Find(d => d.Kind == HeaderSymbolKind.Enum && d.Key == addition.EnumName).ToList();
                        if (enums.Count == 0) { result.Errors.Add($"enum {addition.EnumName}을(를) 찾을 수 없습니다."); break; }
                        foreach (var (file, d) in enums)
                            Edit(file, d.BodyStart, 0, " " + text + (d.Enumerators.Count > 0 ? "," : string.Empty), change);
                        break;
                    }
                    var anchors = FindEnumerator(scans, addition.EnumName, addition.AfterMember);
                    if (anchors.Count == 0) { result.Errors.Add($"enum {addition.EnumName}에서 {addition.AfterMember}을(를) 찾을 수 없습니다."); break; }
                    foreach (var (file, _, e) in anchors)
                    {
                        // 기준 멤버도 삭제되면 그 자리에 넣는다.
                        if (removedEnumerators.Contains((addition.EnumName, addition.AfterMember))) Edit(file, e.NameStart, 0, text + ", ", change);
                        else Edit(file, e.End, 0, ", " + text, change);
                    }
                    break;
                }
                case DeclarationReplacement replacement:
                {
                    var found = Find(d => d.Kind == replacement.Kind && replacement.Names.Any(d.HasName))
                        .GroupBy(x => (x.File, x.Declaration.Start)).Select(g => g.First()).ToList();
                    if (found.Count == 0)
                    {
                        (replacement.Kind == HeaderSymbolKind.Define ? prepend : append).AppendLine(replacement.Text);
                        break;
                    }
                    foreach (var (file, d) in found) Edit(file, d.Start, d.End - d.Start, replacement.Text, change);
                    break;
                }
            }
        }

        for (var file = 0; file < sources.Count; file++)
        {
            var content = ApplyEdits(sources[file], edits[file], result.Errors);
            if (file == 0 && prepend.Length > 0) content = prepend + content;
            if (file == sources.Count - 1 && append.Length > 0) content = content + Environment.NewLine + append;
            result.Sources.Add(new HeaderSource(sources[file].Path, content));
        }
        if (sources.Count == 0 && changes.Count > 0) result.Errors.Add("헤더 파일이 없습니다.");
        return result;
    }

    private static List<(int File, HeaderDeclaration Enum, EnumeratorDeclaration Enumerator)> FindEnumerator(
        List<List<HeaderDeclaration>> scans, string enumName, string memberName)
        => scans.SelectMany((list, file) => list
                .Where(d => d.Kind == HeaderSymbolKind.Enum && d.Key == enumName)
                .SelectMany(d => d.Enumerators.Where(e => e.Name == memberName).Select(e => (file, d, e))))
            .ToList();

    private static string ApplyEdits(HeaderSource source, List<TextEdit> edits, List<string> errors)
    {
        if (edits.Count == 0) return source.Content;

        // 같은 위치에 같은 내용(중복 입력)은 한 번만 적용한다.
        var unique = edits.GroupBy(e => (e.Start, e.Length, e.Text)).Select(g => g.First()).ToList();
        // 같은 위치에서는 삽입을 먼저, 그다음 교체/삭제를 적용한다.
        var ordered = unique.OrderBy(e => e.Start).ThenBy(e => e.Length == 0 ? 0 : 1).ThenBy(e => e.Sequence).ToList();

        for (var i = 0; i < ordered.Count; i++)
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var a = ordered[i];
                var b = ordered[j];
                if (Overlaps(a, b))
                {
                    errors.Add($"{System.IO.Path.GetFileName(source.Path)}: 변경점이 같은 위치에서 겹칩니다 — \"{a.Change.Description}\" / \"{b.Change.Description}\"");
                    return source.Content;
                }
            }

        var builder = new StringBuilder(source.Content.Length + 256);
        var cursor = 0;
        foreach (var edit in ordered)
        {
            builder.Append(source.Content, cursor, edit.Start - cursor);
            builder.Append(edit.Text);
            cursor = edit.Start + edit.Length;
        }
        builder.Append(source.Content, cursor, source.Content.Length - cursor);
        return builder.ToString();
    }

    private static bool Overlaps(TextEdit a, TextEdit b)
    {
        if (a.Length == 0 && b.Length == 0) return false;
        if (a.Length == 0) return b.Start < a.Start && a.Start < b.Start + b.Length;
        if (b.Length == 0) return a.Start < b.Start && b.Start < a.Start + a.Length;
        return a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;
    }
}
