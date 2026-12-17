using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShmViewer.Core.Impact;
using System.Collections.ObjectModel;

namespace ShmViewer.ViewModels;

public partial class ImpactViewModel
{
    public const string FirstPosition = "맨 앞";
    private const string AfterSuffix = " 뒤";
    public static IReadOnlyList<string> SymbolKindFilters { get; } = new[] { "전체", "enum", "#define", "const" };

    private List<CatalogSymbol> _catalog = new();
    private readonly List<EnumeratorRowViewModel> _allEnumeratorRows = new();

    public ObservableCollection<CatalogSymbol> Symbols { get; } = new();
    public ObservableCollection<HeaderChange> Changes { get; } = new();
    /// <summary>enum 편집 표에 보이는 줄 (멤버 검색에 맞는 줄만)</summary>
    public BulkObservableCollection<EnumeratorRowViewModel> EnumeratorRows { get; } = new();
    /// <summary>선택한 enum의 전체 멤버. 표의 열 너비는 검색과 관계없이 전체 멤버로 맞춘다.</summary>
    public IReadOnlyList<EnumeratorRowViewModel> AllEnumeratorRows => _allEnumeratorRows;
    public ObservableCollection<string> InsertPositions { get; } = new();

    /// <summary>enum 편집 표 검색어. 멤버가 수백 개인 enum에서 고칠 멤버를 찾는다.</summary>
    [ObservableProperty] private string _enumMemberSearch = string.Empty;
    public string EnumMemberCountText => EnumMemberSearch.Trim().Length == 0 ? $"{_allEnumeratorRows.Count}개"
        : $"{EnumeratorRows.Count} / {_allEnumeratorRows.Count}개";
    public bool HasNoEnumMemberMatch => _allEnumeratorRows.Count > 0 && EnumeratorRows.Count == 0;
    public bool HasEnumMemberSearch => EnumMemberSearch.Trim().Length > 0;

    [ObservableProperty] private string _symbolSearch = string.Empty;
    [ObservableProperty] private string _symbolKindFilter = "전체";
    [ObservableProperty] private CatalogSymbol? _selectedSymbol;
    [ObservableProperty] private string _newValue = string.Empty;
    [ObservableProperty] private string _newMemberName = string.Empty;
    [ObservableProperty] private string _newMemberValue = string.Empty;
    [ObservableProperty] private string _newMemberPosition = FirstPosition;
    [ObservableProperty] private string _editorMessage = string.Empty;
    [ObservableProperty] private string _declarationText = string.Empty;
    [ObservableProperty] private string _declarationLookupName = string.Empty;
    [ObservableProperty] private string _declarationMessage = string.Empty;

    public bool IsValueSymbolSelected => SelectedSymbol is { Kind: HeaderSymbolKind.Define or HeaderSymbolKind.Const };
    public bool IsEnumSelected => SelectedSymbol is { Kind: HeaderSymbolKind.Enum };
    public bool HasNoSymbolSelected => SelectedSymbol == null;
    public string SymbolCountText => _catalog.Count == 0 ? "헤더를 불러오면 #define, const, enum 목록이 표시됩니다."
        : $"{Symbols.Count} / {_catalog.Count}개";
    public string SelectedSymbolHeader => SelectedSymbol == null ? string.Empty
        : $"{SelectedSymbol.KindLabel} {SelectedSymbol.Name}   ·   {SelectedSymbol.Location}";
    public string SelectedSymbolCurrent => SelectedSymbol == null ? string.Empty
        : SelectedSymbol.Value != null && SelectedSymbol.Value != SelectedSymbol.Expression
            ? $"{SelectedSymbol.Expression}   (= {SelectedSymbol.Value})" : SelectedSymbol.Expression;
    public string ChangesHeader => $"변경점 목록 ({Changes.Count})";

    partial void OnSymbolSearchChanged(string value) => ApplySymbolFilter();
    partial void OnSymbolKindFilterChanged(string value) => ApplySymbolFilter();

    private void ApplySymbolFilter()
    {
        var keyword = SymbolSearch.Trim();
        var selected = SelectedSymbol;
        Symbols.Clear();
        foreach (var symbol in _catalog)
            if (symbol.Matches(keyword) && (SymbolKindFilter == "전체" || symbol.KindLabel == SymbolKindFilter))
                Symbols.Add(symbol);
        SelectedSymbol = selected != null && Symbols.Contains(selected) ? selected
            : _catalog.FirstOrDefault(s => s.Kind == selected?.Kind && s.Name == selected?.Name && Symbols.Contains(s));
        OnPropertyChanged(nameof(SymbolCountText));
    }

    partial void OnSelectedSymbolChanged(CatalogSymbol? oldValue, CatalogSymbol? newValue)
    {
        var value = newValue;
        EditorMessage = string.Empty;
        NewMemberName = NewMemberValue = string.Empty;
        NewValue = value == null ? string.Empty
            : Changes.OfType<ConstantValueChange>().FirstOrDefault(c => c.Kind == value.Kind && c.Name == value.Name)?.NewExpression ?? value.Expression;
        _allEnumeratorRows.Clear();
        InsertPositions.Clear();
        if (value is { Kind: HeaderSymbolKind.Enum })
        {
            InsertPositions.Add(FirstPosition);
            foreach (var e in value.Enumerators)
            {
                _allEnumeratorRows.Add(new EnumeratorRowViewModel(this, value.Name, e));
                InsertPositions.Add(e.Name + AfterSuffix);
            }
            NewMemberPosition = InsertPositions[^1];
        }
        // 다른 enum을 고르면 멤버 검색을 새로 시작한다. (헤더를 다시 읽어 같은 enum이 다시 선택될 때는 검색어 유지)
        if (oldValue?.Kind != value?.Kind || oldValue?.Name != value?.Name) EnumMemberSearch = InitialMemberSearch(value);
        ApplyEnumMemberFilter();
        foreach (var name in new[] { nameof(IsValueSymbolSelected), nameof(IsEnumSelected), nameof(HasNoSymbolSelected), nameof(SelectedSymbolHeader), nameof(SelectedSymbolCurrent) })
            OnPropertyChanged(name);
    }

    /// <summary>위쪽 검색어가 enum 이름이 아니라 멤버 이름에 맞아서 찾은 enum이면, 표도 그 멤버로 좁혀서 보여준다.</summary>
    private string InitialMemberSearch(CatalogSymbol? symbol)
    {
        var keyword = SymbolSearch.Trim();
        return symbol is { Kind: HeaderSymbolKind.Enum } && keyword.Length > 0
            && !symbol.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            && symbol.Enumerators.Any(e => e.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ? keyword : string.Empty;
    }

    partial void OnEnumMemberSearchChanged(string value) => ApplyEnumMemberFilter();

    [RelayCommand]
    private void ClearEnumMemberSearch() => EnumMemberSearch = string.Empty;

    private void ApplyEnumMemberFilter()
    {
        var keyword = EnumMemberSearch.Trim();
        EnumeratorRows.ReplaceAll(_allEnumeratorRows.Where(r => r.Matches(keyword)));
        foreach (var name in new[] { nameof(EnumMemberCountText), nameof(HasNoEnumMemberMatch), nameof(HasEnumMemberSearch) })
            OnPropertyChanged(name);
    }

    // ─── #define / const ───

    [RelayCommand]
    private void AddValueChange()
    {
        if (SelectedSymbol is not { Kind: HeaderSymbolKind.Define or HeaderSymbolKind.Const } symbol) return;
        var value = NewValue.Trim();
        if (value.Length == 0) { EditorMessage = "새 값을 입력하세요."; return; }
        if (value == symbol.Expression) { EditorMessage = "현재 값과 같습니다."; return; }
        ReplaceChange(c => IsSameConstant(c, symbol), new ConstantValueChange(symbol.Kind, symbol.Name, symbol.Expression, value));
        EditorMessage = $"{symbol.Name} 값 변경을 목록에 넣었습니다.";
    }

    [RelayCommand]
    private void AddRemoval()
    {
        if (SelectedSymbol is not { Kind: HeaderSymbolKind.Define or HeaderSymbolKind.Const } symbol) return;
        ReplaceChange(c => IsSameConstant(c, symbol), new ConstantRemoval(symbol.Kind, symbol.Name, symbol.Expression));
        EditorMessage = $"{symbol.Name} 삭제를 목록에 넣었습니다.";
    }

    private static bool IsSameConstant(HeaderChange change, CatalogSymbol symbol) => change switch
    {
        ConstantValueChange v => v.Kind == symbol.Kind && v.Name == symbol.Name,
        ConstantRemoval r => r.Kind == symbol.Kind && r.Name == symbol.Name,
        _ => false
    };

    // ─── enum ───

    internal bool IsEnumeratorRemoved(string enumName, string member)
        => Changes.OfType<EnumMemberRemoval>().Any(r => r.EnumName == enumName && r.MemberName == member);

    internal void SetEnumeratorRemoved(string enumName, string member, bool removed)
    {
        var existing = Changes.OfType<EnumMemberRemoval>().FirstOrDefault(r => r.EnumName == enumName && r.MemberName == member);
        if (removed && existing == null)
        {
            // 삭제하는 멤버의 값 변경은 의미가 없으므로 함께 뺀다.
            RemoveChanges(c => c is EnumMemberValueChange v && v.EnumName == enumName && v.MemberName == member);
            Changes.Add(new EnumMemberRemoval(enumName, member));
        }
        else if (!removed && existing != null) Changes.Remove(existing);
    }

    internal string GetEnumeratorNewValue(string enumName, string member)
        => Changes.OfType<EnumMemberValueChange>().FirstOrDefault(c => c.EnumName == enumName && c.MemberName == member) is { } change
            ? string.IsNullOrWhiteSpace(change.NewExpression) ? "자동" : change.NewExpression
            : string.Empty;

    /// <summary>빈 값은 변경 취소, "자동"/"auto"는 명시 값을 지워 이전 멤버+1로 만든다.</summary>
    internal void SetEnumeratorNewValue(string enumName, CatalogEnumerator member, string? text)
    {
        var value = text?.Trim() ?? string.Empty;
        var auto = value is "자동" or "auto" or "AUTO";
        if (value.Length == 0 || !auto && value == member.Expression || auto && member.Expression == null)
        {
            RemoveChanges(c => c is EnumMemberValueChange v && v.EnumName == enumName && v.MemberName == member.Name);
            return;
        }
        if (IsEnumeratorRemoved(enumName, member.Name)) { EditorMessage = $"{member.Name}은(는) 삭제 표시되어 있어 값을 바꿀 수 없습니다."; RefreshEnumeratorRows(); return; }
        ReplaceChange(c => c is EnumMemberValueChange v && v.EnumName == enumName && v.MemberName == member.Name,
            new EnumMemberValueChange(enumName, member.Name, member.Expression, auto ? null : value));
    }

    [RelayCommand]
    private void AddEnumMember()
    {
        if (SelectedSymbol is not { Kind: HeaderSymbolKind.Enum } symbol) return;
        var name = NewMemberName.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) { EditorMessage = "추가할 멤버 이름을 C++ 식별자로 입력하세요."; return; }
        if (symbol.Enumerators.Any(e => e.Name == name) || Changes.OfType<EnumMemberAddition>().Any(a => a.MemberName == name))
        { EditorMessage = $"{name}은(는) 이미 있는 이름입니다."; return; }
        var after = NewMemberPosition == FirstPosition || !NewMemberPosition.EndsWith(AfterSuffix, StringComparison.Ordinal)
            ? null : NewMemberPosition[..^AfterSuffix.Length];
        Changes.Add(new EnumMemberAddition(symbol.Name, name, string.IsNullOrWhiteSpace(NewMemberValue) ? null : NewMemberValue.Trim(), after));
        EditorMessage = $"{name} 추가를 목록에 넣었습니다.";
        NewMemberName = NewMemberValue = string.Empty;
    }

    private void RefreshEnumeratorRows()
    {
        foreach (var row in _allEnumeratorRows) row.Refresh();
    }

    // ─── 선언문 직접 입력 ───

    [RelayCommand]
    private void LoadDeclaration()
    {
        var name = DeclarationLookupName.Trim();
        if (name.Length == 0) { DeclarationMessage = "불러올 선언의 이름을 입력하세요. (struct, enum, #define, const, typedef)"; return; }
        if (_baselineSources.Count == 0) { DeclarationMessage = "먼저 헤더를 불러오세요."; return; }
        var text = HeaderSymbolCatalog.FindDeclarationText(_baselineSources, name);
        if (text == null) { DeclarationMessage = $"'{name}' 선언을 찾지 못했습니다."; return; }
        DeclarationText = DeclarationText.Trim().Length == 0 ? text : DeclarationText.TrimEnd() + Environment.NewLine + Environment.NewLine + text;
        DeclarationMessage = $"'{name}' 원문을 불러왔습니다. 바뀐 뒤의 모습으로 고친 다음 '변경점으로 추가'를 누르세요.";
    }

    [RelayCommand]
    private void AddDeclarations()
    {
        if (DeclarationText.Trim().Length == 0) { DeclarationMessage = "바뀐 뒤의 선언문을 입력하세요."; return; }
        var replacements = DeclarationReplacement.Parse(DeclarationText, _baselineSources, out var errors);
        if (errors.Count > 0) { DeclarationMessage = string.Join(Environment.NewLine, errors); return; }
        if (replacements.Count == 0) { DeclarationMessage = "인식한 선언이 없습니다."; return; }
        foreach (var replacement in replacements)
            ReplaceChange(c => c is DeclarationReplacement r && r.Kind == replacement.Kind && r.Names.Intersect(replacement.Names).Any(), replacement);
        DeclarationMessage = $"선언 {replacements.Count}개를 변경점으로 넣었습니다: " + string.Join(", ", replacements.Select(r => r.DisplayName));
        DeclarationText = string.Empty;
    }

    // ─── 변경점 목록 ───

    [RelayCommand]
    private void RemoveChange(HeaderChange change) => Changes.Remove(change);

    [RelayCommand]
    private void ClearChanges() => Changes.Clear();

    private void ReplaceChange(Func<HeaderChange, bool> sameTarget, HeaderChange change)
    {
        var index = Changes.ToList().FindIndex(c => sameTarget(c));
        if (index >= 0)
        {
            Changes[index] = change;
            RemoveChanges(c => !ReferenceEquals(c, change) && sameTarget(c));
        }
        else Changes.Add(change);
    }

    private void RemoveChanges(Func<HeaderChange, bool> predicate)
    {
        foreach (var change in Changes.Where(predicate).ToList()) Changes.Remove(change);
    }

    private void OnChangesChanged()
    {
        ScheduleReferenceCheck();
        RefreshEnumeratorRows();
        OnPropertyChanged(nameof(ChangesHeader));
        AnalyzeCommand.NotifyCanExecuteChanged();
        ClearChangesCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>enum 편집 표의 한 줄. 삭제 체크와 새 값은 변경점 목록과 바로 연결된다.</summary>
public sealed class EnumeratorRowViewModel : ObservableObject
{
    private readonly ImpactViewModel _owner;
    private readonly string _enumName;
    private readonly CatalogEnumerator _member;

    public EnumeratorRowViewModel(ImpactViewModel owner, string enumName, CatalogEnumerator member)
    {
        _owner = owner;
        _enumName = enumName;
        _member = member;
    }

    public string Name => _member.Name;
    public string Expression => _member.Expression ?? string.Empty;
    public string Value => _member.Value?.ToString() ?? "?";

    /// <summary>멤버 검색: 이름·명시 값(식)에 검색어가 들어 있거나 현재 값이 검색어와 같으면 보인다.</summary>
    internal bool Matches(string keyword)
        => keyword.Length == 0
        || Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
        || Expression.Contains(keyword, StringComparison.OrdinalIgnoreCase)
        || Value == keyword;

    /// <summary>삭제한 멤버를 이 멤버의 값 식에서 아직 쓰면 안내 문구</summary>
    public string? Warning => _owner.EnumeratorWarning(_enumName, Name);
    public bool HasWarning => Warning != null;
    public string ExpressionTooltip => Warning == null ? Expression : $"{Expression}{Environment.NewLine}⚠ {Warning}";

    public bool IsRemoved
    {
        get => _owner.IsEnumeratorRemoved(_enumName, Name);
        set => _owner.SetEnumeratorRemoved(_enumName, Name, value);
    }

    public string NewValue
    {
        get => _owner.GetEnumeratorNewValue(_enumName, Name);
        set => _owner.SetEnumeratorNewValue(_enumName, _member, value);
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsRemoved));
        OnPropertyChanged(nameof(NewValue));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(HasWarning));
        OnPropertyChanged(nameof(ExpressionTooltip));
    }
}
