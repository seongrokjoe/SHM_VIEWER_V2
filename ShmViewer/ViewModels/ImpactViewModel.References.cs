using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShmViewer.Core.Impact;
using ShmViewer.Core.Parser;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;

namespace ShmViewer.ViewModels;

/// <summary>
/// 삭제한 항목을 아직 쓰는 곳. 변경점이 바뀔 때마다 다시 찾아 왼쪽 아래에 보여주고,
/// 값 식이면 그 자리에서 고칠 수 있게 한다. 분석 전에 남아 있으면 그대로 분석할지 묻는다.
/// </summary>
public partial class ImpactViewModel
{
    private const int ConfirmListLimit = 8;
    private static readonly Regex IdentifierPattern = new(@"(?<!\w)[A-Za-z_]\w*", RegexOptions.Compiled);
    private int _referenceVersion;
    private ScanCache? _scanCache;

    private sealed record ScanCache(IReadOnlyList<HeaderSource> Sources, IReadOnlyList<List<HeaderDeclaration>> Scans);

    public ObservableCollection<ReferenceWarningViewModel> ReferenceWarnings { get; } = new();

    [ObservableProperty] private string _referenceMessage = string.Empty;
    /// <summary>변경점 입력 탭 (0 = 항목 선택, 1 = 선언문 직접 입력)</summary>
    [ObservableProperty] private int _selectedInputTab;

    public bool HasReferenceWarnings => ReferenceWarnings.Count > 0;
    public bool HasReferenceMessage => ReferenceMessage.Length > 0;

    partial void OnReferenceMessageChanged(string value) => OnPropertyChanged(nameof(HasReferenceMessage));
    public string ReferenceWarningHeader => $"⚠ 삭제한 항목을 아직 쓰는 곳 {ReferenceWarnings.Count}곳";

    /// <summary>마지막으로 시작한 확인 작업. 분석 전에 끝나기를 기다린다.</summary>
    internal Task ReferenceCheck { get; private set; } = Task.CompletedTask;

    private void ScheduleReferenceCheck()
    {
        var version = ++_referenceVersion;
        var sources = _baselineSources;
        var changes = Changes.ToList();
        // 값 변경과 멤버 추가만 있으면 없어지는 이름이 없다.
        if (sources.Count == 0 || !changes.Any(c => c is EnumMemberRemoval or ConstantRemoval or DeclarationReplacement))
        {
            SetReferenceWarnings(Array.Empty<RemovedReference>());
            ReferenceCheck = Task.CompletedTask;
            return;
        }
        ReferenceCheck = CheckReferencesAsync(version, sources, changes);
    }

    private async Task CheckReferencesAsync(int version, IReadOnlyList<HeaderSource> sources, List<HeaderChange> changes)
    {
        IReadOnlyList<RemovedReference> found;
        try
        {
            found = await Task.Run(() =>
            {
                var cache = _scanCache;
                if (cache == null || !ReferenceEquals(cache.Sources, sources))
                    _scanCache = cache = new ScanCache(sources, sources.Select(s => HeaderSourceScanner.Scan(s.Content)).ToList());
                return RemovedReferenceFinder.Find(sources, changes, cache.Scans);
            });
        }
        catch (Exception) { found = Array.Empty<RemovedReference>(); } // 확인은 보조 기능이다. 실패해도 분석은 그대로 할 수 있다.
        if (_disposed || version != _referenceVersion) return;
        SetReferenceWarnings(found);
    }

    private void SetReferenceWarnings(IReadOnlyList<RemovedReference> references)
    {
        if (references.Count == 0 && ReferenceWarnings.Count == 0) return;
        ReferenceWarnings.Clear();
        foreach (var reference in references) ReferenceWarnings.Add(new ReferenceWarningViewModel(this, reference, ReplacementFor(reference)));
        if (references.Count == 0) ReferenceMessage = string.Empty;
        OnPropertyChanged(nameof(HasReferenceWarnings));
        OnPropertyChanged(nameof(ReferenceWarningHeader));
        RefreshEnumeratorRows();
    }

    /// <summary>이 자리가 선언문 직접 입력으로 바꾼 선언 안이면 그 변경점 (값만 따로 고칠 수 없다)</summary>
    private DeclarationReplacement? ReplacementFor(RemovedReference reference)
    {
        if (reference.Site == ReferenceSiteKind.Other) return null;
        HeaderSymbolKind? kind = reference.Site switch
        {
            ReferenceSiteKind.EnumValue => HeaderSymbolKind.Enum,
            ReferenceSiteKind.DefineValue => HeaderSymbolKind.Define,
            ReferenceSiteKind.ConstValue => HeaderSymbolKind.Const,
            _ => null
        };
        var name = reference.Site == ReferenceSiteKind.EnumValue ? reference.EnumName ?? string.Empty : reference.Name;
        return Changes.OfType<DeclarationReplacement>()
            .FirstOrDefault(c => (kind == null || c.Kind == kind) && (c.Names.Contains(name) || c.DisplayName == name));
    }

    /// <summary>enum 편집 표에서 이 멤버 줄에 보여줄 경고</summary>
    internal string? EnumeratorWarning(string enumName, string member)
        => ReferenceWarnings.FirstOrDefault(w => w.Reference.Site == ReferenceSiteKind.EnumValue && w.Reference.EnumName == enumName && w.Reference.Name == member)
            is { } warning ? $"삭제된 {warning.Reference.RemovedText}을(를) 아직 씁니다. '새 값'에 고친 식을 입력하세요." : null;

    internal void ApplyReferenceFix(ReferenceWarningViewModel item)
    {
        var reference = item.Reference;
        var text = item.EditText.Trim();
        if (text.Length == 0) { ReferenceMessage = $"{reference.Name}의 새 식을 입력하세요."; return; }
        var stillUsed = IdentifierPattern.Matches(text).Select(m => m.Value).Intersect(reference.RemovedNames).ToList();
        if (stillUsed.Count > 0) { ReferenceMessage = $"새 식에 삭제된 {string.Join(", ", stillUsed)}이(가) 아직 들어 있습니다."; return; }

        switch (reference.Site)
        {
            case ReferenceSiteKind.EnumValue:
            {
                var enumName = reference.EnumName ?? string.Empty;
                // 변경점으로 추가한 멤버면 그 추가 항목의 값을 바꾼다.
                var addition = Changes.OfType<EnumMemberAddition>().FirstOrDefault(a => a.EnumName == enumName && a.MemberName == reference.Name);
                if (addition != null)
                {
                    ReplaceChange(c => ReferenceEquals(c, addition), addition with { ValueExpression = text });
                    break;
                }
                var member = _catalog.FirstOrDefault(s => s.Kind == HeaderSymbolKind.Enum && s.Name == enumName)?
                    .Enumerators.FirstOrDefault(e => e.Name == reference.Name);
                if (member == null) { ReferenceMessage = $"enum {enumName}에서 {reference.Name}을(를) 찾지 못했습니다. 헤더를 다시 읽어 보세요."; return; }
                SetEnumeratorNewValue(enumName, member, text);
                break;
            }
            case ReferenceSiteKind.DefineValue or ReferenceSiteKind.ConstValue:
            {
                var kind = reference.Site == ReferenceSiteKind.DefineValue ? HeaderSymbolKind.Define : HeaderSymbolKind.Const;
                var original = _catalog.FirstOrDefault(s => s.Kind == kind && s.Name == reference.Name)?.Expression ?? reference.Expression ?? string.Empty;
                bool Same(HeaderChange c) => c is ConstantValueChange v && v.Kind == kind && v.Name == reference.Name;
                if (text == original) RemoveChanges(Same);
                else ReplaceChange(Same, new ConstantValueChange(kind, reference.Name, original, text));
                break;
            }
            default:
                return;
        }
        ReferenceMessage = $"{reference.Name} 값을 {text}(으)로 바꾸는 변경점을 넣었습니다.";
    }

    internal void OpenReferenceDeclaration(ReferenceWarningViewModel item)
    {
        var reference = item.Reference;
        var name = reference.Site == ReferenceSiteKind.EnumValue ? reference.EnumName ?? string.Empty : reference.Name;
        var text = item.Replacement?.Text ?? HeaderSymbolCatalog.FindDeclarationText(_baselineSources, name);
        if (text == null) { ReferenceMessage = $"'{name}' 선언을 찾지 못했습니다. 헤더 파일에서 직접 확인하세요."; return; }

        text = text.Trim();
        if (!DeclarationText.Contains(text, StringComparison.Ordinal))
            DeclarationText = DeclarationText.Trim().Length == 0 ? text : DeclarationText.TrimEnd() + Environment.NewLine + Environment.NewLine + text;
        SelectedInputTab = 1;
        DeclarationMessage = $"'{name}' 선언을 불러왔습니다. 삭제된 {reference.RemovedText}을(를) 쓰지 않도록 고친 뒤 '선언문을 변경점으로 추가'를 누르세요.";
    }

    private string ReferenceConfirmMessage()
    {
        var text = new StringBuilder();
        text.AppendLine($"삭제한 항목을 아직 쓰는 곳이 {ReferenceWarnings.Count}곳 있습니다.");
        text.AppendLine();
        foreach (var warning in ReferenceWarnings.Take(ConfirmListLimit)) text.AppendLine("  • " + warning.Reference.Summary);
        if (ReferenceWarnings.Count > ConfirmListLimit) text.AppendLine($"  … 외 {ReferenceWarnings.Count - ConfirmListLimit}곳");
        text.AppendLine();
        text.AppendLine("함께 고치지 않으면 컴파일 오류가 나고, 그 값과 그 값을 쓰는 배열 크기·offset은 실제와 다르게 계산됩니다.");
        text.AppendLine("(결과에는 '계산 불가'로 표시됩니다. 결과 영역 위쪽 '삭제한 항목을 아직 쓰는 곳'에서 바로 고칠 수 있습니다.)");
        text.AppendLine();
        text.Append("고치지 않고 그대로 분석할까요?");
        return text.ToString();
    }
}

/// <summary>삭제한 항목을 아직 쓰는 곳 한 줄</summary>
public sealed partial class ReferenceWarningViewModel : ObservableObject
{
    private readonly ImpactViewModel _owner;

    public ReferenceWarningViewModel(ImpactViewModel owner, RemovedReference reference, DeclarationReplacement? replacement)
    {
        _owner = owner;
        Reference = reference;
        Replacement = replacement;
        _editText = reference.Expression ?? string.Empty;
    }

    public RemovedReference Reference { get; }
    internal DeclarationReplacement? Replacement { get; }

    [ObservableProperty] private string _editText;

    public string Title => Reference.Title;
    public string Location => Reference.Location;
    public string RemovedLabel => $"삭제된 {Reference.RemovedText} 사용" + (Reference.Count > Reference.RemovedNames.Count ? $" ({Reference.Count}번)" : string.Empty);
    public string Code => Reference.LineText;
    /// <summary>값 식은 여기서 바로 고친다. 선언문으로 바꾼 선언 안이면 그 선언문을 고쳐야 한다.</summary>
    public bool CanEditValue => Reference.IsValue && Replacement == null;
    public bool CanOpenDeclaration => !CanEditValue && Reference.Site != ReferenceSiteKind.Other;
    public bool IsOutsideDeclaration => Reference.Site == ReferenceSiteKind.Other;
    public string EditLabel => Reference.Site switch
    {
        ReferenceSiteKind.DefineValue => $"#define {Reference.Name}",
        _ => $"{Reference.Name} ="
    };
    public string Tooltip => $"{Reference.Summary}{Environment.NewLine}{Reference.LineText}";

    [RelayCommand]
    private void Apply() => _owner.ApplyReferenceFix(this);

    [RelayCommand]
    private void OpenDeclaration() => _owner.OpenReferenceDeclaration(this);
}
