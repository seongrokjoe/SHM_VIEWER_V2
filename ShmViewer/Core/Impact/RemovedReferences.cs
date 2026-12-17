using ShmViewer.Core.Parser;
using System.Text.RegularExpressions;

namespace ShmViewer.Core.Impact;

/// <summary>헤더 한 개의 원문, 주석을 지운 사본, 선언 목록</summary>
internal sealed class ScannedSource
{
    private int[]? _lineStarts;

    public ScannedSource(HeaderSource source, string stripped, List<HeaderDeclaration> declarations)
    {
        Source = source;
        Stripped = stripped;
        Declarations = declarations;
    }

    public HeaderSource Source { get; }
    public string Stripped { get; }
    public List<HeaderDeclaration> Declarations { get; }

    public int LineOf(int index) => HeaderSourceScanner.LineNumber(_lineStarts ??= HeaderSourceScanner.LineStarts(Source.Content), index);

    public static ScannedSource Create(HeaderSource source, List<HeaderDeclaration>? declarations = null)
        => new(source, HeaderSourceScanner.StripComments(source.Content), declarations ?? HeaderSourceScanner.Scan(source.Content));

    /// <summary>내용이 그대로인 파일은 이전 결과를 다시 쓴다.</summary>
    public static List<ScannedSource> CreateAll(IReadOnlyList<HeaderSource> sources, IReadOnlyList<ScannedSource>? previous = null)
        => sources.Select((s, i) => previous != null && i < previous.Count && ReferenceEquals(previous[i].Source.Content, s.Content)
            ? previous[i] : Create(s)).ToList();
}

/// <summary>삭제된 이름이 쓰인 자리의 종류</summary>
public enum ReferenceSiteKind
{
    /// <summary>enum 멤버의 값 식 (MAX_UNIT = (MAX_A + MAX_B))</summary>
    EnumValue,
    /// <summary>#define 값</summary>
    DefineValue,
    /// <summary>const 초기값</summary>
    ConstValue,
    /// <summary>struct 멤버, typedef 등 선언문 안</summary>
    Declaration,
    /// <summary>#ifdef 등 선언이 아닌 곳</summary>
    Other
}

/// <summary>변경점을 적용하면 없어지는 이름을 아직 쓰는 곳 하나 (같은 선언 안에서 여러 번 쓰면 하나로 묶는다)</summary>
public sealed record RemovedReference(
    ReferenceSiteKind Site,
    string DeclarationLabel,
    string Name,
    string? EnumName,
    string? Expression,
    IReadOnlyList<string> RemovedNames,
    string Path,
    int Line,
    string LineText,
    int Count)
{
    public bool IsValue => Site is ReferenceSiteKind.EnumValue or ReferenceSiteKind.DefineValue or ReferenceSiteKind.ConstValue;

    public string Title => Site switch
    {
        ReferenceSiteKind.EnumValue => $"enum {EnumName} · {Name}",
        ReferenceSiteKind.DefineValue => $"#define {Name}",
        ReferenceSiteKind.ConstValue => $"const {Name}",
        ReferenceSiteKind.Declaration => $"{DeclarationLabel} {Name}",
        _ => "선언 밖"
    };

    public string Location => $"{System.IO.Path.GetFileName(Path)}:{Line}";
    public string RemovedText => string.Join(", ", RemovedNames);
    public string Summary => $"{Title} ({Location}) — 삭제된 {RemovedText} 참조";
}

/// <summary>
/// 변경점(멤버/상수 삭제, 선언 교체)으로 없어지는 이름을 수정본에서 아직 쓰는 곳을 찾는다.
/// 이런 곳을 함께 고치지 않으면 컴파일 오류가 나고, clang은 오류 난 값을 임의로 채우므로 계산 결과가 틀어진다.
/// </summary>
public static class RemovedReferenceFinder
{
    private static readonly Regex Identifier = new(@"(?<!\w)[A-Za-z_]\w*", RegexOptions.Compiled);

    /// <summary>
    /// 원본에 변경점을 적용해 확인한다. 변경점끼리 충돌하면 빈 목록을 돌려준다. (충돌은 분석할 때 오류로 알린다)
    /// scans를 주면 원본 선언 목록을 다시 만들지 않는다.
    /// </summary>
    public static IReadOnlyList<RemovedReference> Find(IReadOnlyList<HeaderSource> sources, IReadOnlyList<HeaderChange> changes,
        IReadOnlyList<List<HeaderDeclaration>>? scans = null)
    {
        if (sources.Count == 0 || changes.Count == 0) return Array.Empty<RemovedReference>();
        scans ??= sources.Select(s => HeaderSourceScanner.Scan(s.Content)).ToList();
        var applied = HeaderChangeApplier.Apply(sources, changes, scans);
        if (applied.Errors.Count > 0) return Array.Empty<RemovedReference>();

        var after = applied.Sources.Select((s, i) => ReferenceEquals(s.Content, sources[i].Content)
            ? ScannedSource.Create(s, scans[i]) : ScannedSource.Create(s)).ToList();
        return Find(scans, after);
    }

    internal static List<RemovedReference> Find(IEnumerable<List<HeaderDeclaration>> before, IReadOnlyList<ScannedSource> after)
    {
        var removed = DefinedNames(before);
        removed.ExceptWith(DefinedNames(after.Select(a => a.Declarations)));
        if (removed.Count == 0) return new();

        var groups = new Dictionary<string, Group>(StringComparer.Ordinal);
        var order = new List<Group>();
        foreach (var source in after)
            foreach (Match match in Identifier.Matches(source.Stripped))
            {
                if (!removed.Contains(match.Value)) continue;
                var site = Site(source, match.Index);
                var key = $"{site.Kind}|{site.Label}|{site.Name}|{site.EnumName}|{source.Source.Path}"
                    + (site.Kind == ReferenceSiteKind.Other ? "|" + source.LineOf(match.Index) : string.Empty);
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new Group(site, source, match.Index);
                    groups[key] = group;
                    order.Add(group);
                }
                if (!group.Names.Contains(match.Value)) group.Names.Add(match.Value);
                group.Count++;
            }

        return order.Select(g => new RemovedReference(g.Site.Kind, g.Site.Label, g.Site.Name, g.Site.EnumName, g.Site.Expression,
                g.Names, g.Source.Source.Path, g.Source.LineOf(g.Index),
                HeaderSourceScanner.LineTextAt(g.Source.Source.Content, g.Index), g.Count))
            .ToList();
    }

    /// <summary>헤더에 선언된 이름 전체 (#define, const, typedef, struct/union/enum 이름, enum 멤버)</summary>
    internal static HashSet<string> DefinedNames(IEnumerable<List<HeaderDeclaration>> scans)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declarations in scans)
            foreach (var d in declarations)
            {
                names.UnionWith(d.Names);
                foreach (var e in d.Enumerators) names.Add(e.Name);
            }
        return names;
    }

    internal sealed record SiteInfo(ReferenceSiteKind Kind, string Label, string Name, string? EnumName, string? Expression);

    private sealed class Group
    {
        public Group(SiteInfo site, ScannedSource source, int index) { Site = site; Source = source; Index = index; }
        public SiteInfo Site { get; }
        public ScannedSource Source { get; }
        public int Index { get; }
        public List<string> Names { get; } = new();
        public int Count { get; set; }
    }

    /// <summary>위치가 들어 있는 가장 안쪽 선언과, 값 식 안이면 그 값의 주인</summary>
    internal static SiteInfo Site(ScannedSource source, int index)
    {
        HeaderDeclaration? owner = null;
        foreach (var d in source.Declarations)
        {
            if (d.Start > index) break;
            if (index < d.End) owner = d; // 시작 위치 순서이므로 마지막으로 찾은 것이 가장 안쪽
        }
        if (owner == null) return new(ReferenceSiteKind.Other, string.Empty, string.Empty, null, null);

        switch (owner.Kind)
        {
            case HeaderSymbolKind.Define:
                return index >= owner.ValueStart && index < owner.ValueEnd
                    ? new(ReferenceSiteKind.DefineValue, "#define", owner.PrimaryName, null, owner.ValueExpression)
                    : new(ReferenceSiteKind.Other, string.Empty, string.Empty, null, null);
            case HeaderSymbolKind.Const:
            {
                var statement = source.Declarations.Where(d => d.Kind == HeaderSymbolKind.Const && d.Start == owner.Start).ToList();
                var value = statement.FirstOrDefault(d => index >= d.ValueStart && index < d.ValueEnd);
                return value != null
                    ? new(ReferenceSiteKind.ConstValue, "const", value.PrimaryName, null, value.ValueExpression)
                    : new(ReferenceSiteKind.Declaration, "const", statement[0].PrimaryName, null, null);
            }
            case HeaderSymbolKind.Enum:
            {
                var enumerator = owner.Enumerators.FirstOrDefault(e => e.ValueExpression != null && index >= e.ValueStart && index < e.End);
                return enumerator != null
                    ? new(ReferenceSiteKind.EnumValue, "enum", enumerator.Name, owner.Key, enumerator.ValueExpression)
                    : new(ReferenceSiteKind.Declaration, "enum", owner.Key, null, null);
            }
            case HeaderSymbolKind.Record:
                return new(ReferenceSiteKind.Declaration, owner.Keyword, owner.Key.Length > 0 ? owner.Key : $"(이름 없는 {owner.Keyword})", null, null);
            default:
                return new(ReferenceSiteKind.Declaration, "typedef", owner.PrimaryName, null, null);
        }
    }
}

/// <summary>
/// 수정본에서 값을 믿을 수 없는 상수 (#define, const, enum 멤버).
/// 삭제된 이름을 쓰거나 컴파일 오류가 난 식은 clang이 오류를 복구하며 임의 값(enum은 앞 멤버+1)을 넣는다.
/// 그 값을 쓰는 다른 상수와 뒤따르는 자동 증가 enum 멤버도 함께 틀어진다.
/// </summary>
internal static class UnreliableSymbols
{
    private static readonly Regex Identifier = new(@"(?<!\w)[A-Za-z_]\w*", RegexOptions.Compiled);

    /// <summary>이름 → 계산할 수 없는 이유</summary>
    public static Dictionary<string, string> Compute(IReadOnlyList<ScannedSource> after, IReadOnlyList<RemovedReference> references,
        IReadOnlyList<ParseDiagnostic> newDiagnostics)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in references.Where(r => r.IsValue))
            result.TryAdd(reference.Name, $"삭제된 {reference.RemovedText} 참조");
        foreach (var (name, message) in DiagnosticOwners(after, newDiagnostics))
            result.TryAdd(name, "컴파일 오류: " + message);
        if (result.Count == 0) return result;

        // 이름 → 그 이름을 쓰는 상수 (enum 자동 증가는 바로 앞 멤버를 쓰는 것으로 본다)
        var dependents = new Dictionary<string, List<(string Name, bool Auto)>>(StringComparer.Ordinal);
        void Link(string from, string to, bool auto)
        {
            if (from == to) return;
            if (!dependents.TryGetValue(from, out var list)) dependents[from] = list = new();
            list.Add((to, auto));
        }
        foreach (var source in after)
            foreach (var d in source.Declarations)
            {
                if (d.Kind is HeaderSymbolKind.Define or HeaderSymbolKind.Const)
                    foreach (Match id in Identifier.Matches(d.ValueExpression)) Link(id.Value, d.PrimaryName, false);
                else if (d.Kind == HeaderSymbolKind.Enum)
                    for (var i = 0; i < d.Enumerators.Count; i++)
                    {
                        var e = d.Enumerators[i];
                        if (e.ValueExpression != null)
                            foreach (Match id in Identifier.Matches(e.ValueExpression)) Link(id.Value, e.Name, false);
                        else if (i > 0) Link(d.Enumerators[i - 1].Name, e.Name, true);
                    }
            }

        var queue = new Queue<string>(result.Keys);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!dependents.TryGetValue(name, out var list)) continue;
            foreach (var (dependent, auto) in list)
                if (result.TryAdd(dependent, auto ? $"앞 멤버 {name}의 값을 계산할 수 없음" : $"{name} 값을 계산할 수 없음"))
                    queue.Enqueue(dependent);
        }
        return result;
    }

    /// <summary>새 컴파일 오류가 난 줄에 있는 상수 값 (#define, const, enum 멤버)</summary>
    private static IEnumerable<(string Name, string Message)> DiagnosticOwners(IReadOnlyList<ScannedSource> after, IReadOnlyList<ParseDiagnostic> diagnostics)
    {
        var wanted = diagnostics.Where(d => d.LineText.Length > 0).GroupBy(d => d.LineText).ToDictionary(g => g.Key, g => g.First().Message);
        if (wanted.Count == 0) yield break;

        foreach (var source in after)
        {
            var text = source.Source.Content;
            var lineStart = 0;
            while (lineStart <= text.Length)
            {
                var lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0) lineEnd = text.Length;
                if (wanted.TryGetValue(text[lineStart..lineEnd].Trim(), out var message))
                    foreach (var name in ValueOwners(source, lineStart, lineEnd)) yield return (name, message);
                lineStart = lineEnd + 1;
            }
        }
    }

    private static IEnumerable<string> ValueOwners(ScannedSource source, int start, int end)
    {
        foreach (var d in source.Declarations)
        {
            if (d.Start >= end) break;
            if (d.End <= start) continue;
            if (d.Kind is HeaderSymbolKind.Define or HeaderSymbolKind.Const)
            {
                if (d.ValueStart < end && d.ValueEnd >= start) yield return d.PrimaryName;
            }
            else if (d.Kind == HeaderSymbolKind.Enum)
                foreach (var e in d.Enumerators.Where(e => e.NameStart < end && e.End >= start))
                    yield return e.Name;
        }
    }
}
