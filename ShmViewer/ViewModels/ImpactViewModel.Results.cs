using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShmViewer.Core.Impact;
using ShmViewer.Core.Parser;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;

namespace ShmViewer.ViewModels;

public partial class ImpactViewModel
{
    private readonly List<ImpactRowViewModel> _roots = new();

    public BulkObservableCollection<ImpactRowViewModel> Rows { get; } = new();
    public BulkObservableCollection<SymbolImpact> SymbolResults { get; } = new();
    public BulkObservableCollection<string> Diagnostics { get; } = new();

    [ObservableProperty] private ImpactAnalysis? _result;
    [ObservableProperty] private string _summary = "변경점을 입력하고 '영향 분석'을 누르세요.";
    [ObservableProperty] private string _errorText = string.Empty;
    /// <summary>결과는 나왔지만 일부 값을 믿을 수 없을 때의 안내</summary>
    [ObservableProperty] private string _resultWarning = string.Empty;
    [ObservableProperty] private bool _showOffsetOnly = true;
    [ObservableProperty] private ImpactRowViewModel? _selectedRow;
    [ObservableProperty] private SymbolImpact? _selectedSymbolResult;
    [ObservableProperty] private string _detailText = string.Empty;

    public bool HasError => ErrorText.Length > 0;
    public bool HasResultWarning => ResultWarning.Length > 0;
    public string SymbolTabHeader => $"심볼 변경 ({SymbolResults.Count})";
    public string DiagnosticTabHeader => $"컴파일 오류 ({Diagnostics.Count})";
    public string StructTabHeader => Result == null ? "구조체 영향" : $"구조체 영향 ({Result.Structs.Count(s => s.HasImpact)}/{Result.Structs.Count})";

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnResultWarningChanged(string value) => OnPropertyChanged(nameof(HasResultWarning));

    private static string UnreliableWarning(ImpactAnalysis analysis)
    {
        if (analysis.UnreliableSymbols.Count == 0) return string.Empty;
        var names = analysis.UnreliableSymbols.Keys.Take(5).ToList();
        var more = analysis.UnreliableSymbols.Count > names.Count ? $" 외 {analysis.UnreliableSymbols.Count - names.Count}개" : string.Empty;
        return $"⚠ 값을 계산할 수 없는 상수: {string.Join(", ", names)}{more}. 삭제된 이름을 쓰거나 컴파일 오류가 난 식은 clang이 임의 값을 넣으므로, "
            + "이 값을 쓰는 배열 크기·offset은 실제와 다릅니다. 식을 고친 뒤 다시 분석하세요. ('심볼 변경' 탭의 '계산 불가' 참고)";
    }
    partial void OnShowOffsetOnlyChanged(bool value)
    {
        foreach (var root in _roots) root.RefreshFilter();
        RebuildRows();
    }
    partial void OnSelectedRowChanged(ImpactRowViewModel? value) { if (value != null) DetailText = value.Detail; }
    partial void OnSelectedSymbolResultChanged(SymbolImpact? value) { if (value != null) DetailText = SymbolDetail(value); }

    private bool CanAnalyze() => !IsBusy && Changes.Count > 0 && TargetStructs.Count > 0 && HeaderFiles.Any(f => f.IsAvailable);

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync()
    {
        // 삭제한 항목을 아직 쓰는 곳이 있으면 값이 틀어지므로 먼저 알린다.
        await ReferenceCheck;
        if (ReferenceWarnings.Count > 0 && !_confirm(ReferenceConfirmMessage()))
        {
            Status = "분석하지 않았습니다. 결과 영역 위쪽 '삭제한 항목을 아직 쓰는 곳'을 먼저 고치세요.";
            return;
        }

        var version = ++_version;
        var paths = HeaderFiles.Where(f => f.IsAvailable).Select(f => f.Path).ToArray();
        var changes = Changes.ToList();
        var targets = TargetStructs.ToList();
        var cachedSources = _baselineSources;
        var cachedBaseline = _baseline;

        IsBusy = true;
        ErrorText = string.Empty;
        Status = "영향 분석 중... (원본과 수정본을 각각 파싱합니다)";
        try
        {
            var outcome = await Task.Run(() =>
            {
                // 분석 직전에 헤더를 다시 읽는다. 사용자가 파일을 고쳤으면 원본 파싱부터 다시 한다.
                var sources = ReadSources(paths);
                var baseline = cachedBaseline != null && SameContent(sources, cachedSources) ? cachedBaseline : null;
                List<CatalogSymbol>? catalog = null;
                if (baseline == null)
                {
                    baseline = _analyzer.ParseBaseline(sources);
                    catalog = HeaderSymbolCatalog.Build(sources, baseline.Database);
                }
                return (Analysis: _analyzer.Analyze(sources, targets, changes, baseline), Sources: sources, Baseline: baseline, Catalog: catalog);
            });
            if (_disposed || version != _version) return;

            if (outcome.Catalog != null) SetBaseline(outcome.Sources, outcome.Baseline, outcome.Catalog);
            if (!outcome.Analysis.Succeeded)
            {
                ErrorText = string.Join(Environment.NewLine, outcome.Analysis.Errors);
                Status = "분석하지 못했습니다. 변경점을 확인하세요.";
                return;
            }
            ShowResult(outcome.Analysis);
            Status = $"영향 분석 완료 ({outcome.Analysis.Elapsed.TotalSeconds:0.0}초)";
        }
        catch (Exception ex)
        {
            if (_disposed || version != _version) return;
            ErrorText = "분석 중 오류: " + ex.Message;
            Status = "분석 실패";
        }
        finally { if (!_disposed && version == _version) IsBusy = false; }
    }

    private static bool SameContent(IReadOnlyList<HeaderSource> a, IReadOnlyList<HeaderSource> b)
        => a.Count == b.Count && a.Zip(b).All(p => string.Equals(p.First.Path, p.Second.Path, StringComparison.OrdinalIgnoreCase) && p.First.Content == p.Second.Content);

    internal void ShowResult(ImpactAnalysis analysis)
    {
        Result = analysis;
        _roots.Clear();
        foreach (var structure in analysis.Structs)
            _roots.Add(ImpactRowViewModel.CreateRoot(structure, this));
        ExpandInitially();
        RebuildRows();

        SymbolResults.ReplaceAll(analysis.Symbols);
        Diagnostics.ReplaceAll(analysis.Diagnostics);

        var affected = analysis.Structs.Count(s => s.HasImpact);
        var direct = analysis.Structs.Sum(s => s.DirectCount);
        var containers = analysis.Structs.Sum(s => s.ContainerCount);
        var shifts = analysis.Structs.Sum(s => s.ShiftCount);
        var summary = new StringBuilder($"영향받은 구조체 {affected}/{analysis.Structs.Count}개 · 직접 영향 {direct:N0}개 · 하위 변경 {containers:N0}개 · offset 이동 {shifts:N0}개 · 바뀐 심볼 {analysis.Symbols.Count:N0}개");
        if (analysis.UnreliableSymbols.Count > 0) summary.Append($" · 계산 불가 {analysis.UnreliableSymbols.Count}개");
        if (analysis.Diagnostics.Count > 0) summary.Append($" · 새 컴파일 오류 {analysis.Diagnostics.Count}개");
        if (analysis.Truncated) summary.Append(" · 결과가 너무 많아 일부 하위 항목은 생략됨");
        Summary = summary.ToString();
        ResultWarning = UnreliableWarning(analysis);
        DetailText = string.Empty;
        foreach (var name in new[] { nameof(SymbolTabHeader), nameof(DiagnosticTabHeader), nameof(StructTabHeader) }) OnPropertyChanged(name);
    }

    private void ClearResult()
    {
        Result = null;
        _roots.Clear();
        Rows.Clear();
        SymbolResults.Clear();
        Diagnostics.Clear();
        ErrorText = DetailText = ResultWarning = string.Empty;
        Summary = "변경점을 입력하고 '영향 분석'을 누르세요.";
        foreach (var name in new[] { nameof(SymbolTabHeader), nameof(DiagnosticTabHeader), nameof(StructTabHeader) }) OnPropertyChanged(name);
    }

    internal bool IsVisible(ImpactNode node) => ShowOffsetOnly || node.Category != ImpactCategory.OffsetOnly;

    /// <summary>처음에는 얕은 단계부터 펼치되 보이는 줄이 이 수를 넘지 않게 한다. (영향이 수만 개여도 바로 표시)</summary>
    internal const int InitialVisibleRowLimit = 2000;
    /// <summary>펼치기/접기로 바뀌는 줄이 이보다 많으면 목록을 한 번에 다시 만든다.</summary>
    private const int IncrementalRowLimit = 300;

    private void ExpandInitially()
    {
        foreach (var root in _roots) root.SetExpandedRecursive(false, keepRoot: true);
        var visible = _roots.Sum(r => 1 + r.VisibleChildren.Count());
        var queue = new Queue<ImpactRowViewModel>(_roots.SelectMany(r => r.VisibleChildren));
        while (queue.Count > 0)
        {
            var row = queue.Dequeue();
            var children = row.VisibleChildren.ToList();
            if (children.Count == 0 || visible + children.Count > InitialVisibleRowLimit) continue;
            row.SetExpandedSilently(true);
            visible += children.Count;
            foreach (var child in children) queue.Enqueue(child);
        }
    }

    private void RebuildRows()
    {
        var selected = SelectedRow;
        var rows = new List<ImpactRowViewModel>();
        foreach (var root in _roots) AppendVisible(rows, root);
        Rows.ReplaceAll(rows);
        if (selected != null && rows.Contains(selected)) SelectedRow = selected;
    }

    private static void AppendVisible(List<ImpactRowViewModel> rows, ImpactRowViewModel row)
    {
        rows.Add(row);
        if (!row.IsExpanded) return;
        foreach (var child in row.VisibleChildren) AppendVisible(rows, child);
    }

    internal void OnRowExpansionChanged(ImpactRowViewModel row)
    {
        var index = Rows.IndexOf(row);
        if (index < 0) return;
        if (row.IsExpanded)
        {
            var descendants = VisibleDescendants(row).Take(IncrementalRowLimit + 1).ToList();
            if (descendants.Count > IncrementalRowLimit) { RebuildRows(); return; }
            var insert = index + 1;
            foreach (var descendant in descendants) Rows.Insert(insert++, descendant);
        }
        else
        {
            var end = index + 1;
            while (end < Rows.Count && Rows[end].Depth > row.Depth) end++;
            if (end - index - 1 > IncrementalRowLimit) { RebuildRows(); return; }
            for (var i = end - 1; i > index; i--) Rows.RemoveAt(i);
        }
    }

    private static IEnumerable<ImpactRowViewModel> VisibleDescendants(ImpactRowViewModel row)
    {
        foreach (var child in row.VisibleChildren)
        {
            yield return child;
            if (!child.IsExpanded) continue;
            foreach (var descendant in VisibleDescendants(child)) yield return descendant;
        }
    }

    [RelayCommand]
    private void ExpandAll() => SetExpanded(true);

    [RelayCommand]
    private void CollapseAll() => SetExpanded(false);

    private void SetExpanded(bool expanded)
    {
        foreach (var root in _roots) root.SetExpandedRecursive(expanded, keepRoot: !expanded);
        RebuildRows();
    }

    [RelayCommand]
    private void CopyDetail()
    {
        if (DetailText.Length == 0) return;
        try { Clipboard.SetText(DetailText); } catch { /* 클립보드 사용 중이면 무시 */ }
    }

    private static string SymbolDetail(SymbolImpact symbol)
    {
        var text = new StringBuilder();
        text.AppendLine($"{symbol.Kind} {symbol.Name}{(symbol.Owner is { Length: > 0 } owner ? $"  (enum {owner})" : string.Empty)}");
        text.AppendLine($"{symbol.ChangeLabel} · {symbol.OriginLabel} · {symbol.Location}");
        text.AppendLine($"이전: {symbol.Before ?? "(없음)"}");
        text.AppendLine($"이후: {symbol.After ?? "(없음)"}");
        if (symbol.Warning != null)
        {
            text.AppendLine();
            text.AppendLine($"⚠ 값을 계산할 수 없음: {symbol.Warning}");
            text.AppendLine("  clang이 오류를 복구하며 임의 값을 넣으므로, 이 값을 쓰는 배열 크기·offset도 실제와 다릅니다.");
        }
        if (symbol.References.Count > 0)
        {
            text.AppendLine();
            text.AppendLine($"삭제 후에도 이 이름을 쓰는 곳 {symbol.References.Count}곳 — 컴파일 오류가 납니다:");
            foreach (var reference in symbol.References) text.AppendLine("  " + reference);
        }
        return text.ToString().TrimEnd();
    }
}

/// <summary>결과 트리의 한 줄 (평평한 목록으로 표시하고 접기/펼치기로 하위 줄을 넣고 뺀다)</summary>
public sealed partial class ImpactRowViewModel : ObservableObject
{
    private readonly ImpactViewModel _owner;
    private List<ImpactRowViewModel>? _children;
    private bool _isExpanded;

    private ImpactRowViewModel(ImpactViewModel owner, ImpactNode? node, StructImpact? structure, int depth)
    {
        _owner = owner;
        Node = node;
        Structure = structure;
        Depth = depth;
        _isExpanded = depth == 0;
    }

    // 하위 줄은 처음 펼치거나 확인할 때 만든다. (영향이 수십만 개여도 필요한 만큼만 생성)
    private List<ImpactRowViewModel> Children
        => _children ??= Node?.Children.Select(c => new ImpactRowViewModel(_owner, c, null, Depth + 1)).ToList() ?? new();

    public static ImpactRowViewModel CreateRoot(StructImpact structure, ImpactViewModel owner)
        => new(owner, structure.Root, structure, 0);

    public ImpactNode? Node { get; }
    public StructImpact? Structure { get; }
    public int Depth { get; }
    public bool IsRoot => Depth == 0;
    public Thickness Indent => new(Depth * 16, 0, 0, 0);
    public IEnumerable<ImpactRowViewModel> VisibleChildren => Children.Where(c => c.Node != null && _owner.IsVisible(c.Node));
    public bool HasChildren => Node != null && Node.Children.Any(_owner.IsVisible);

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            _owner.OnRowExpansionChanged(this);
        }
    }

    internal void SetExpandedRecursive(bool expanded, bool keepRoot)
    {
        SetExpandedSilently(expanded || keepRoot && IsRoot);
        // 접을 때는 이미 만든 줄만 바꾸면 된다. 아직 만들지 않은 줄은 접힌 상태로 생긴다.
        var children = expanded ? Children : _children;
        if (children == null) return;
        foreach (var child in children) child.SetExpandedRecursive(expanded, keepRoot);
    }

    /// <summary>목록을 직접 고치지 않고 펼침 상태만 바꾼다. (호출한 쪽에서 목록을 다시 만든다)</summary>
    internal void SetExpandedSilently(bool expanded) => SetProperty(ref _isExpanded, expanded, nameof(IsExpanded));

    internal void RefreshFilter()
    {
        OnPropertyChanged(nameof(HasChildren));
        if (_children == null) return;
        foreach (var child in _children) child.RefreshFilter();
    }

    public string Name => Node?.Name ?? Structure?.StructName ?? string.Empty;
    public string Category => Node == null ? "Note" : Node.Kinds.HasFlag(ImpactKind.Added) ? "Added"
        : Node.Kinds.HasFlag(ImpactKind.Removed) ? "Removed"
        : Node.Kinds == ImpactKind.None ? "None" : Node.Category.ToString();

    public string TypeText => Node == null ? string.Empty : Pair(Node.TypeBefore, Node.TypeAfter);

    /// <summary>계산된 배열 크기. TYPE은 헤더에 적힌 이름(MAX_UNIT 등)으로 보여주므로 실제 숫자는 여기서 본다.</summary>
    public string ArrayText
    {
        get
        {
            if (Node == null || IsRoot) return string.Empty;
            var before = Node.ArrayBefore;
            var after = Node.ArrayUncertain ? "계산 불가" : Node.ArrayAfter;
            if (Node.Kinds.HasFlag(ImpactKind.Added)) return after ?? string.Empty;
            if (Node.Kinds.HasFlag(ImpactKind.Removed)) return before ?? string.Empty;
            if (before == after) return before ?? string.Empty;
            var text = $"{before ?? "(배열 아님)"} → {after ?? "(배열 아님)"}";
            return SingleDimension(before) is { } b && SingleDimension(after) is { } a ? $"{text} ({(a - b >= 0 ? "+" : string.Empty)}{a - b})" : text;
        }
    }

    private static int? SingleDimension(string? dims)
        => dims != null && dims.Count(c => c == '[') == 1 && int.TryParse(dims.Trim('[', ']'), out var value) ? value : null;

    public string OffsetText => Node == null ? string.Empty : Numbers(Node.OffsetBefore, Node.OffsetAfter);
    public string SizeText => Node == null ? string.Empty : Numbers(Node.SizeBefore, Node.SizeAfter);
    public string Reason
    {
        get
        {
            if (Node == null) return Structure?.Note ?? string.Empty;
            if (IsRoot && Structure?.Note != null) return Structure.Note;
            if (IsRoot)
            {
                var parts = new List<string>(Node.Reasons);
                parts.Add($"직접 영향 {Structure!.DirectCount}개 · offset 이동 {Structure.ShiftCount}개");
                return string.Join(" · ", parts);
            }
            return string.Join(" · ", Node.Reasons);
        }
    }

    public string Detail
    {
        get
        {
            if (Node == null) return $"{Name}: {Structure?.Note}";
            var text = new StringBuilder();
            text.AppendLine(Node.Path);
            text.AppendLine($"타입   : {TypeText}");
            if (ArrayText.Length > 0) text.AppendLine($"배열   : {ArrayText}");
            text.AppendLine($"OFFSET : {OffsetText}{(Node.Path.Contains("[]") ? "   (배열 안의 멤버는 [0] 기준)" : string.Empty)}");
            text.AppendLine($"SIZE   : {SizeText}");
            if (Node.Reasons.Count > 0)
            {
                text.AppendLine();
                foreach (var reason in Node.Reasons) text.AppendLine("• " + reason);
            }
            return text.ToString().TrimEnd();
        }
    }

    private static string Pair(string? before, string? after)
        => before == after ? before ?? string.Empty : $"{before ?? "(없음)"} → {after ?? "(없음)"}";

    private static string Numbers(int? before, int? after)
    {
        if (before == after) return before?.ToString() ?? string.Empty;
        if (before == null) return $"(없음) → {after}";
        if (after == null) return $"{before} → (없음)";
        var delta = after.Value - before.Value;
        return $"{before} → {after} ({(delta >= 0 ? "+" : string.Empty)}{delta})";
    }
}
