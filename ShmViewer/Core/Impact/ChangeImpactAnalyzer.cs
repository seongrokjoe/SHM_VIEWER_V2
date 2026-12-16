using ShmViewer.Core.Model;
using ShmViewer.Core.Parser;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.IO;
using System.Text.RegularExpressions;

namespace ShmViewer.Core.Impact;

/// <summary>
/// 변경점을 적용한 수정본을 원본과 똑같이 clang으로 파싱한 뒤 두 결과를 비교한다.
/// 컴파일러가 계산한 값을 비교하므로 #define 연쇄, enum 자동 증가, 중첩 구조체 offset 이동까지 반영된다.
/// </summary>
public sealed class ChangeImpactAnalyzer
{
    private const int MaxReferences = 50;
    private readonly Func<IReadOnlyList<HeaderSource>, ParseResult> _parse;
    /// <summary>결과 노드 상한. 넘으면 나머지 하위 항목은 생략하고 표시한다.</summary>
    internal int MaxResultNodes { get; init; } = 200_000;

    public ChangeImpactAnalyzer(Func<IReadOnlyList<HeaderSource>, ParseResult>? parse = null)
        => _parse = parse ?? (sources => new HeaderParserService().ParseSources(sources));

    public ParseResult ParseBaseline(IReadOnlyList<HeaderSource> sources) => _parse(sources);

    public ImpactAnalysis Analyze(IReadOnlyList<HeaderSource> sources, IReadOnlyList<string> targets,
        IReadOnlyList<HeaderChange> changes, ParseResult? baseline = null, CancellationToken cancellation = default)
    {
        var watch = Stopwatch.StartNew();
        var analysis = new ImpactAnalysis();
        if (changes.Count == 0) { analysis.Errors.Add("변경점을 먼저 입력하세요."); return analysis; }

        var applied = HeaderChangeApplier.Apply(sources, changes);
        if (applied.Errors.Count > 0) { analysis.Errors.AddRange(applied.Errors); return analysis; }

        baseline ??= _parse(sources);
        cancellation.ThrowIfCancellationRequested();
        var modified = _parse(applied.Sources);
        cancellation.ThrowIfCancellationRequested();

        var beforeScan = Scan(sources);
        var afterScan = Scan(applied.Sources);
        var symbols = CompareSymbols(baseline.Database, modified.Database, beforeScan, afterScan, applied);
        analysis.Symbols.AddRange(symbols.Impacts);

        var comparer = new LayoutComparer(baseline.Database, modified.Database, symbols, MaxResultNodes);
        foreach (var target in targets.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct())
        {
            cancellation.ThrowIfCancellationRequested();
            analysis.Structs.Add(comparer.Compare(target));
        }
        analysis.Truncated = comparer.Truncated;

        AddDiagnostics(analysis, baseline, modified, applied.Sources);
        analysis.Elapsed = watch.Elapsed;
        return analysis;
    }

    // ─── 심볼 비교 ───

    internal sealed record ScannedSource(HeaderSource Source, string Stripped, List<HeaderDeclaration> Declarations);

    private static List<ScannedSource> Scan(IReadOnlyList<HeaderSource> sources)
        => sources.Select(s => new ScannedSource(s, HeaderSourceScanner.StripComments(s.Content), HeaderSourceScanner.Scan(s.Content))).ToList();

    internal sealed class SymbolComparison
    {
        public List<SymbolImpact> Impacts { get; } = new();
        /// <summary>값이 바뀌었거나 없어진 심볼 → "10 → 20" 같은 설명</summary>
        public Dictionary<string, string> ChangedValues { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);
        /// <summary>enum 이름 → 값이 바뀐 멤버 요약</summary>
        public Dictionary<string, string> ChangedEnums { get; } = new(StringComparer.Ordinal);
        /// <summary>멤버가 삭제·추가되어 뒤쪽 값이 밀린 enum의 멤버 이름 → enum 이름</summary>
        public Dictionary<string, string> ShiftedEnumMembers { get; } = new(StringComparer.Ordinal);
    }

    private static SymbolComparison CompareSymbols(TypeDatabase before, TypeDatabase after,
        List<ScannedSource> beforeScan, List<ScannedSource> afterScan, ChangeApplication applied)
    {
        var result = new SymbolComparison();
        var direct = applied.DirectSymbols;

        // #define / const
        foreach (var kind in new[] { HeaderSymbolKind.Define, HeaderSymbolKind.Const })
        {
            var label = kind == HeaderSymbolKind.Define ? "#define" : "const";
            var beforeValues = ConstantValues(beforeScan, before, kind);
            var afterValues = ConstantValues(afterScan, after, kind);
            foreach (var (name, (value, location)) in beforeValues)
            {
                if (!afterValues.TryGetValue(name, out var now))
                {
                    result.Removed.Add(name);
                    result.ChangedValues[name] = $"{value} → 삭제됨";
                    result.Impacts.Add(new(label, name, null, value, null, SymbolChangeKind.Removed, direct.Contains(name), location, FindReferences(afterScan, name)));
                }
                else if (now.Value != value)
                {
                    result.ChangedValues[name] = $"{value} → {now.Value}";
                    result.Impacts.Add(new(label, name, null, value, now.Value, SymbolChangeKind.Changed, direct.Contains(name), location, Array.Empty<string>()));
                }
            }
            foreach (var (name, (value, location)) in afterValues.Where(p => !beforeValues.ContainsKey(p.Key)))
                result.Impacts.Add(new(label, name, null, null, value, SymbolChangeKind.Added, direct.Contains(name), location, Array.Empty<string>()));
        }

        // enum 멤버
        var beforeOwners = EnumOwners(before);
        var afterOwners = EnumOwners(after);
        var enumSummaries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var structuralEnums = new HashSet<string>(StringComparer.Ordinal);
        void Note(string owner, string text, bool structural)
        {
            if (!enumSummaries.TryGetValue(owner, out var list)) enumSummaries[owner] = list = new();
            list.Add(text);
            if (structural) structuralEnums.Add(owner);
        }

        foreach (var (name, value) in before.EnumConstants)
        {
            var owner = beforeOwners.GetValueOrDefault(name) ?? string.Empty;
            var location = EnumeratorLocation(beforeScan, name);
            if (!after.EnumConstants.TryGetValue(name, out var now))
            {
                result.Removed.Add(name);
                result.ChangedValues[name] = $"{value} → 삭제됨";
                Note(owner, $"{name} 삭제", true);
                result.Impacts.Add(new("enum 멤버", name, owner, value.ToString(), null, SymbolChangeKind.Removed, direct.Contains(name), location, FindReferences(afterScan, name)));
            }
            else if (now != value)
            {
                result.ChangedValues[name] = $"{value} → {now}";
                Note(owner, $"{name}: {value} → {now}", false);
                result.Impacts.Add(new("enum 멤버", name, owner, value.ToString(), now.ToString(), SymbolChangeKind.Changed, direct.Contains(name), location, Array.Empty<string>()));
            }
        }
        foreach (var (name, value) in after.EnumConstants.Where(p => !before.EnumConstants.ContainsKey(p.Key)))
        {
            var owner = afterOwners.GetValueOrDefault(name) ?? string.Empty;
            Note(owner, $"{name} 추가 (= {value})", true);
            result.Impacts.Add(new("enum 멤버", name, owner, null, value.ToString(), SymbolChangeKind.Added, direct.Contains(name), EnumeratorLocation(afterScan, name), Array.Empty<string>()));
        }
        foreach (var (owner, notes) in enumSummaries.Where(p => p.Key.Length > 0))
        {
            result.ChangedEnums[owner] = notes.Count <= 3 ? string.Join(", ", notes) : string.Join(", ", notes.Take(3)) + $" 외 {notes.Count - 3}개";
            if (!structuralEnums.Contains(owner)) continue;
            foreach (var member in after.Enums.GetValueOrDefault(owner)?.Members.Keys ?? Enumerable.Empty<string>())
                result.ShiftedEnumMembers[member] = owner;
        }

        // struct / union 크기
        foreach (var (name, type) in before.Structs.Where(p => !p.Value.IsAnonymousRecord))
        {
            if (!after.Structs.TryGetValue(name, out var now))
            {
                result.Removed.Add(name);
                result.Impacts.Add(new(type.IsUnion ? "union" : "struct", name, null, $"{type.TotalSize} bytes", null, SymbolChangeKind.Removed,
                    direct.Contains(name), RecordLocation(beforeScan, name), FindReferences(afterScan, name)));
            }
            else if (now.TotalSize != type.TotalSize)
                result.Impacts.Add(new(type.IsUnion ? "union" : "struct", name, null, $"{type.TotalSize} bytes", $"{now.TotalSize} bytes", SymbolChangeKind.Changed,
                    direct.Contains(name), RecordLocation(beforeScan, name), Array.Empty<string>()));
        }
        foreach (var (name, type) in after.Structs.Where(p => !p.Value.IsAnonymousRecord && !before.Structs.ContainsKey(p.Key)))
            result.Impacts.Add(new(type.IsUnion ? "union" : "struct", name, null, null, $"{type.TotalSize} bytes", SymbolChangeKind.Added,
                direct.Contains(name), RecordLocation(afterScan, name), Array.Empty<string>()));

        var order = new[] { "enum 멤버", "#define", "const", "struct", "union" };
        var sorted = result.Impacts.OrderByDescending(i => i.IsDirect).ThenBy(i => Array.IndexOf(order, i.Kind)).ThenBy(i => i.Owner).ToList();
        result.Impacts.Clear();
        result.Impacts.AddRange(sorted);
        return result;
    }

    /// <summary>이름 → (표시 값, 위치). 정수로 평가되면 숫자, 아니면 식 그대로.</summary>
    private static Dictionary<string, (string Value, string Location)> ConstantValues(List<ScannedSource> scan, TypeDatabase db, HeaderSymbolKind kind)
    {
        var values = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var source in scan)
            foreach (var d in source.Declarations.Where(d => d.Kind == kind))
            {
                var name = d.PrimaryName;
                if (values.ContainsKey(name) || kind == HeaderSymbolKind.Define && d.ValueExpression.Length == 0) continue;
                string value;
                if (kind == HeaderSymbolKind.Const && db.Constants.TryGetValue(name, out var constant)) value = constant.ToString();
                else if (kind == HeaderSymbolKind.Define && db.TryResolveConstant(d.ValueExpression, out var number)) value = number.ToString();
                else value = d.ValueExpression;
                values[name] = (value, $"{Path.GetFileName(source.Source.Path)}:{d.Line}");
            }
        return values;
    }

    private static Dictionary<string, string> EnumOwners(TypeDatabase db)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in db.Enums.Values)
            foreach (var member in e.Members.Keys) owners.TryAdd(member, e.Name);
        return owners;
    }

    // 이름 → 처음 나온 "파일:줄" 색인. 구조체·enum 멤버가 수천 개여도 위치를 바로 찾는다.
    private static readonly ConditionalWeakTable<List<ScannedSource>, Dictionary<string, string>> EnumeratorIndex = new();
    private static readonly ConditionalWeakTable<List<ScannedSource>, Dictionary<string, string>> RecordIndex = new();

    private static string EnumeratorLocation(List<ScannedSource> scan, string name)
        => EnumeratorIndex.GetValue(scan, s => BuildIndex(s, d => d.Kind == HeaderSymbolKind.Enum
                ? d.Enumerators.Select(e => (e.Name, e.Line)) : Enumerable.Empty<(string, int)>()))
            .GetValueOrDefault(name) ?? string.Empty;

    private static string RecordLocation(List<ScannedSource> scan, string name)
        => RecordIndex.GetValue(scan, s => BuildIndex(s, d => d.Kind == HeaderSymbolKind.Record
                ? d.Names.Select(n => (n, d.Line)) : Enumerable.Empty<(string, int)>()))
            .GetValueOrDefault(name) ?? string.Empty;

    private static Dictionary<string, string> BuildIndex(List<ScannedSource> scan, Func<HeaderDeclaration, IEnumerable<(string Name, int Line)>> select)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in scan)
            foreach (var declaration in source.Declarations)
                foreach (var (name, line) in select(declaration))
                    index.TryAdd(name, $"{Path.GetFileName(source.Source.Path)}:{line}");
        return index;
    }

    /// <summary>수정본에서 이 이름을 아직 쓰는 곳 (주석 제외)</summary>
    private static IReadOnlyList<string> FindReferences(List<ScannedSource> scan, string name)
    {
        var references = new List<string>();
        foreach (var source in scan)
            foreach (var index in HeaderSourceScanner.FindWord(source.Stripped, name))
            {
                references.Add($"{Path.GetFileName(source.Source.Path)}:{HeaderSourceScanner.LineOf(source.Source.Content, index)}  {HeaderSourceScanner.LineTextAt(source.Source.Content, index)}");
                if (references.Count >= MaxReferences) return references;
            }
        return references;
    }

    // ─── 컴파일 오류 ───

    private static void AddDiagnostics(ImpactAnalysis analysis, ParseResult baseline, ParseResult modified, IReadOnlyList<HeaderSource> sources)
    {
        var existing = baseline.Diagnostics.GroupBy(d => d).ToDictionary(g => g.Key, g => g.Count());
        Dictionary<string, string>? lineLocations = null;
        foreach (var diagnostic in modified.Diagnostics)
        {
            if (existing.TryGetValue(diagnostic, out var count) && count > 0) { existing[diagnostic] = count - 1; continue; }
            lineLocations ??= IndexLines(sources);
            var location = diagnostic.LineText.Length > 0 ? lineLocations.GetValueOrDefault(diagnostic.LineText) ?? string.Empty : string.Empty;
            analysis.Diagnostics.Add($"컴파일 오류{(location.Length > 0 ? " · " + location : string.Empty)}: {diagnostic.Message}"
                + (diagnostic.LineText.Length > 0 ? $"{Environment.NewLine}    {diagnostic.LineText}" : string.Empty));
        }
        foreach (var unresolved in modified.UnresolvedTypes.Except(baseline.UnresolvedTypes))
            analysis.Diagnostics.Add("타입/배열 크기 확인 실패: " + unresolved);
    }

    /// <summary>줄 내용 → 처음 나온 "파일:줄". clang 오류는 합쳐진 헤더 기준이라 원래 파일 위치를 줄 내용으로 찾는다.</summary>
    private static Dictionary<string, string> IndexLines(IReadOnlyList<HeaderSource> sources)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var lines = source.Content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                index.TryAdd(lines[i].Trim(), $"{Path.GetFileName(source.Path)}:{i + 1}");
        }
        return index;
    }

    // ─── 구조체 배치 비교 ───

    private sealed class LayoutComparer
    {
        private static readonly Regex IdentifierPattern = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);
        private readonly TypeDatabase _before;
        private readonly TypeDatabase _after;
        private readonly SymbolComparison _symbols;
        /// <summary>결과 노드 상한. 넘으면 나머지 하위 항목은 생략하고 표시한다.</summary>
        private readonly int _maxNodes;
        private readonly Dictionary<(string, string), bool> _changedTypes = new();
        private readonly Dictionary<(TypeInfo, TypeInfo), List<(MemberInfo? Before, MemberInfo? After)>> _aligned = new();
        private readonly Dictionary<(MemberInfo, MemberInfo), MemberChange> _intrinsic = new();
        private int _nodeCount;
        public bool Truncated { get; private set; }

        public LayoutComparer(TypeDatabase before, TypeDatabase after, SymbolComparison symbols, int maxNodes)
        {
            _before = before;
            _after = after;
            _symbols = symbols;
            _maxNodes = maxNodes;
        }

        public StructImpact Compare(string name)
        {
            var before = _before.ResolveType(name);
            var after = _after.ResolveType(name);
            if (before == null && after == null)
                return new StructImpact { StructName = name, Note = "원본과 수정본 모두에서 구조체를 찾지 못했습니다." };

            var root = new ImpactNode
            {
                Name = name,
                Path = name,
                TypeBefore = before?.Name,
                TypeAfter = after?.Name,
                OffsetBefore = before == null ? null : 0,
                OffsetAfter = after == null ? null : 0,
                SizeBefore = before?.TotalSize,
                SizeAfter = after?.TotalSize
            };
            if (before == null) { root.Kinds = ImpactKind.Added; root.Reasons.Add("수정본에서 새로 생긴 구조체"); }
            else if (after == null) { root.Kinds = ImpactKind.Removed; root.Reasons.Add("수정본에서 구조체가 없어짐 (이름이 바뀌었거나 삭제됨)"); }
            else
            {
                if (before.TotalSize != after.TotalSize)
                {
                    root.Kinds |= ImpactKind.SizeChanged;
                    root.Reasons.Add($"전체 크기 {before.TotalSize} → {after.TotalSize} bytes ({Delta(after.TotalSize - before.TotalSize)})");
                }
                if (TypeChanged(before, after)) AddChildren(root, before, after, 0, 0, name);
            }

            return new StructImpact
            {
                StructName = name,
                Root = root,
                Note = root.Kinds == ImpactKind.None ? "영향 없음" : null
            };
        }

        private void AddChildren(ImpactNode parent, TypeInfo before, TypeInfo after, int baseBefore, int baseAfter, string path)
        {
            if (!_aligned.TryGetValue((before, after), out var pairs))
                _aligned[(before, after)] = pairs = Align(before.Members, after.Members).ToList();

            foreach (var (b, a) in pairs)
            {
                if (_nodeCount >= _maxNodes)
                {
                    Truncated = true;
                    parent.Reasons.Add($"결과가 너무 많아 일부 하위 항목을 생략했습니다 (최대 {_maxNodes:N0}개)");
                    break;
                }
                var node = CompareMember(b, a, baseBefore, baseAfter, path);
                if (node.Kinds == ImpactKind.None) continue;
                parent.Children.Add(node);
                _nodeCount++;
            }
            if (parent.Children.Count > 0) parent.Kinds |= ImpactKind.ChildrenChanged;
        }

        /// <summary>
        /// 멤버 쌍 자체의 변화 (offset의 기준 위치와 무관). 같은 구조체가 여러 곳에 들어 있으면 같은 멤버 쌍이 반복되므로
        /// 한 번만 계산해 둔다.
        /// </summary>
        private sealed record MemberChange(ImpactKind Kinds, string[] Reasons, string[] References);

        private MemberChange Intrinsic(MemberInfo b, MemberInfo a)
        {
            if (_intrinsic.TryGetValue((b, a), out var cached)) return cached;

            var kinds = ImpactKind.None;
            var reasons = new List<string>();
            var references = ReferencedChanges(a.DeclaratorText, a.Name).Concat(ReferencedChanges(b.DeclaratorText, b.Name)).Distinct().ToArray();
            var broken = IdentifiersIn(a.DeclaratorText, a.Name).Where(_symbols.Removed.Contains).ToList();

            if (BaseType(b) != BaseType(a))
            {
                kinds |= ImpactKind.TypeChanged;
                reasons.Add($"타입 변경: {BaseType(b)} → {BaseType(a)}");
            }
            if (!b.ArrayDims.SequenceEqual(a.ArrayDims))
            {
                kinds |= ImpactKind.CountChanged;
                reasons.Add($"배열 크기 변경: {Dims(b)} → {Dims(a)}" + (references.Length > 0 ? $" ({string.Join(", ", references)})" : string.Empty));
                var shifted = IdentifiersIn(a.DeclaratorText, a.Name).Select(id => _symbols.ShiftedEnumMembers.GetValueOrDefault(id)).FirstOrDefault(e => e != null);
                if (shifted != null) reasons.Add($"enum {shifted}의 멤버가 삭제·추가되어 배열 인덱스와 enum 값의 대응이 달라질 수 있음");
            }
            if (b.IsBitField != a.IsBitField || b.BitFieldWidth != a.BitFieldWidth || b.BitFieldOffset != a.BitFieldOffset)
            {
                kinds |= ImpactKind.BitFieldChanged;
                reasons.Add($"비트필드 변경: {b.BitFieldWidth}bit @ {b.BitFieldOffset} → {a.BitFieldWidth}bit @ {a.BitFieldOffset}");
            }
            if (b.ResolvedEnum != null && a.ResolvedEnum != null && _symbols.ChangedEnums.TryGetValue(a.ResolvedEnum.Name, out var enumChange))
            {
                kinds |= ImpactKind.EnumMeaningChanged;
                reasons.Add($"enum {a.ResolvedEnum.Name} 값 변경 — 저장된 값의 의미가 달라짐 ({enumChange})");
            }
            if (broken.Count > 0)
            {
                kinds |= ImpactKind.BrokenReference;
                reasons.Add($"삭제된 {string.Join(", ", broken)} 참조 — 컴파일 오류 예상");
            }

            cached = new MemberChange(kinds, reasons.ToArray(), references);
            _intrinsic[(b, a)] = cached;
            return cached;
        }

        private ImpactNode CompareMember(MemberInfo? b, MemberInfo? a, int baseBefore, int baseAfter, string parentPath)
        {
            var member = (a ?? b)!;
            var name = member.EffectiveName;
            var path = $"{parentPath}.{name}";
            var node = new ImpactNode
            {
                Name = name,
                Path = path,
                TypeBefore = b == null ? null : FormatType(b),
                TypeAfter = a == null ? null : FormatType(a),
                OffsetBefore = b == null ? null : baseBefore + b.Offset,
                OffsetAfter = a == null ? null : baseAfter + a.Offset,
                SizeBefore = b?.Size,
                SizeAfter = a?.Size
            };

            if (b == null) { node.Kinds = ImpactKind.Added; node.Reasons.Add("멤버 추가"); return node; }
            if (a == null)
            {
                node.Kinds = ImpactKind.Removed;
                node.Reasons.Add("멤버 삭제");
                // 삭제된 심볼을 배열 크기로 쓰던 멤버는 clang이 선언 자체를 버릴 수 있다.
                var broken = IdentifiersIn(b.DeclaratorText, b.Name).Where(_symbols.Removed.Contains).ToList();
                if (broken.Count > 0)
                {
                    node.Kinds |= ImpactKind.BrokenReference;
                    node.Reasons[0] = $"삭제된 {string.Join(", ", broken)} 참조 — 컴파일 오류 예상 (수정본에서 멤버를 해석하지 못함)";
                }
                return node;
            }

            var change = Intrinsic(b, a);
            node.Kinds = change.Kinds;
            node.Reasons.AddRange(change.Reasons);

            if (b.ResolvedType != null && a.ResolvedType != null && !b.IsPointer && !a.IsPointer && TypeChanged(b.ResolvedType, a.ResolvedType))
                AddChildren(node, b.ResolvedType, a.ResolvedType, node.OffsetBefore!.Value, node.OffsetAfter!.Value, path + (a.ArrayCount > 1 ? "[]" : string.Empty));

            if (b.Size != a.Size)
            {
                node.Kinds |= ImpactKind.SizeChanged;
                var detail = (node.Kinds & ImpactKind.CountChanged) != 0 || (node.Kinds & ImpactKind.TypeChanged) != 0 ? string.Empty
                    : (node.Kinds & ImpactKind.ChildrenChanged) != 0 ? " — 하위 멤버 변경"
                    : change.References.Length > 0 ? $" ({string.Join(", ", change.References)})" : " — 타입 정의 변경";
                node.Reasons.Add($"크기 {b.Size} → {a.Size} bytes ({Delta(a.Size - b.Size)}){detail}");
            }
            else if ((node.Kinds & ImpactKind.ChildrenChanged) != 0 && node.Reasons.Count == 0)
                node.Reasons.Add("크기는 같지만 하위 멤버가 바뀜");

            // 부모 안에서의 위치가 바뀐 경우만 이동으로 본다. 부모가 통째로 밀려 따라 움직인 것은 부모 줄에 이미 표시된다.
            if (b.Offset != a.Offset)
            {
                node.Kinds |= ImpactKind.OffsetShifted;
                node.Reasons.Add($"offset 이동 {Delta(a.Offset - b.Offset)} (앞쪽 멤버 크기 변경)");
            }
            return node;
        }

        /// <summary>구조체 정의 자체(상대 offset·크기·타입·enum 의미)가 달라졌는지</summary>
        private bool TypeChanged(TypeInfo before, TypeInfo after)
        {
            var key = (before.Name, after.Name);
            if (_changedTypes.TryGetValue(key, out var cached)) return cached;
            _changedTypes[key] = false; // 순환 참조 방지

            var changed = before.TotalSize != after.TotalSize || before.IsUnion != after.IsUnion;
            if (!changed)
                foreach (var (b, a) in Align(before.Members, after.Members))
                {
                    if (b == null || a == null || b.Offset != a.Offset || b.Size != a.Size || !b.ArrayDims.SequenceEqual(a.ArrayDims)
                        || BaseType(b) != BaseType(a) || b.BitFieldWidth != a.BitFieldWidth || b.BitFieldOffset != a.BitFieldOffset
                        || a.ResolvedEnum != null && _symbols.ChangedEnums.ContainsKey(a.ResolvedEnum.Name)
                        || IdentifiersIn(a.DeclaratorText, a.Name).Any(_symbols.Removed.Contains)
                        || b.ResolvedType != null && a.ResolvedType != null && !a.IsPointer && TypeChanged(b.ResolvedType, a.ResolvedType))
                    {
                        changed = true;
                        break;
                    }
                }

            _changedTypes[key] = changed;
            return changed;
        }

        /// <summary>이름으로 멤버를 짝짓는다. 삭제된 멤버는 원래 앞에 있던 멤버 뒤에 둔다.</summary>
        private static IEnumerable<(MemberInfo? Before, MemberInfo? After)> Align(List<MemberInfo> before, List<MemberInfo> after)
        {
            var beforeMembers = before.Where(m => !m.IsPaddingOnly).ToList();
            var afterMembers = after.Where(m => !m.IsPaddingOnly).ToList();
            var beforeByName = new Dictionary<string, MemberInfo>(StringComparer.Ordinal);
            var afterByName = new Dictionary<string, MemberInfo>(StringComparer.Ordinal);
            foreach (var m in beforeMembers) beforeByName.TryAdd(m.Name, m);
            foreach (var m in afterMembers) afterByName.TryAdd(m.Name, m);

            var removedAfter = new Dictionary<string, List<MemberInfo>>(StringComparer.Ordinal);
            var previous = string.Empty;
            foreach (var m in beforeMembers)
            {
                if (afterByName.ContainsKey(m.Name)) { previous = m.Name; continue; }
                if (!removedAfter.TryGetValue(previous, out var list)) removedAfter[previous] = list = new();
                list.Add(m);
            }

            foreach (var removed in removedAfter.GetValueOrDefault(string.Empty) ?? new()) yield return (removed, null);
            foreach (var m in afterMembers)
            {
                yield return (beforeByName.GetValueOrDefault(m.Name), m);
                foreach (var removed in removedAfter.GetValueOrDefault(m.Name) ?? new()) yield return (removed, null);
            }
        }

        private IEnumerable<string> ReferencedChanges(string declarator, string memberName)
            => IdentifiersIn(declarator, memberName)
                .Where(_symbols.ChangedValues.ContainsKey)
                .Select(id => $"{id}: {_symbols.ChangedValues[id]}");

        private static IEnumerable<string> IdentifiersIn(string declarator, string memberName)
            => IdentifierPattern.Matches(declarator).Select(m => m.Value).Where(id => id != memberName).Distinct();

        private static string BaseType(MemberInfo m) => m.TypeName + (m.IsPointer && !m.TypeName.Contains('*') ? "*" : string.Empty);

        private static string Dims(MemberInfo m) => m.ArrayDims.Length == 0 ? "(배열 아님)" : string.Concat(m.ArrayDims.Select(d => $"[{d}]"));

        public static string FormatType(MemberInfo m)
            => BaseType(m) + string.Concat(m.ArrayDims.Select(d => $"[{d}]")) + (m.IsBitField ? $" : {m.BitFieldWidth}" : string.Empty);
    }

    private static string Delta(int value) => value >= 0 ? $"+{value}" : value.ToString();
}
