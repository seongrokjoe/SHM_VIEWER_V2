namespace ShmViewer.Core.Impact;

[Flags]
public enum ImpactKind
{
    None = 0,
    Added = 1 << 0,
    Removed = 1 << 1,
    TypeChanged = 1 << 2,
    CountChanged = 1 << 3,
    SizeChanged = 1 << 4,
    OffsetShifted = 1 << 5,
    EnumMeaningChanged = 1 << 6,
    BrokenReference = 1 << 7,
    BitFieldChanged = 1 << 8,
    ChildrenChanged = 1 << 9,
}

public enum ImpactCategory
{
    /// <summary>멤버 자체가 바뀜 (배열 크기, 타입, enum 값 의미, 추가/삭제, 삭제된 심볼 참조)</summary>
    Direct,
    /// <summary>하위 멤버가 바뀌어 크기 등이 달라진 구조체 멤버</summary>
    Container,
    /// <summary>앞쪽 변경 때문에 위치만 이동</summary>
    OffsetOnly
}

public sealed class ImpactNode
{
    private const ImpactKind DirectKinds = ImpactKind.Added | ImpactKind.Removed | ImpactKind.TypeChanged | ImpactKind.CountChanged
        | ImpactKind.EnumMeaningChanged | ImpactKind.BrokenReference | ImpactKind.BitFieldChanged;

    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string? TypeBefore { get; init; }
    public string? TypeAfter { get; init; }
    /// <summary>계산된 배열 크기 (예: "[33]"). 배열이 아니면 null</summary>
    public string? ArrayBefore { get; init; }
    public string? ArrayAfter { get; init; }
    /// <summary>배열 크기에 쓴 상수를 계산할 수 없어 수정본 배열 크기를 믿을 수 없음</summary>
    public bool ArrayUncertain { get; set; }
    public int? OffsetBefore { get; init; }
    public int? OffsetAfter { get; init; }
    public int? SizeBefore { get; init; }
    public int? SizeAfter { get; init; }
    public ImpactKind Kinds { get; set; }
    public List<string> Reasons { get; } = new();
    public List<ImpactNode> Children { get; } = new();

    public ImpactCategory Category =>
        (Kinds & DirectKinds) != 0 || (Kinds & ImpactKind.SizeChanged) != 0 && (Kinds & ImpactKind.ChildrenChanged) == 0
            ? ImpactCategory.Direct
            : (Kinds & (ImpactKind.ChildrenChanged | ImpactKind.SizeChanged)) != 0 ? ImpactCategory.Container
            : ImpactCategory.OffsetOnly;

    public int CountDescendants(ImpactCategory category)
        => Children.Sum(c => (c.Category == category ? 1 : 0) + c.CountDescendants(category));
}

public sealed class StructImpact
{
    public string StructName { get; init; } = string.Empty;
    public ImpactNode? Root { get; init; }
    /// <summary>구조체를 찾지 못했거나 영향이 없을 때의 안내</summary>
    public string? Note { get; init; }
    public bool HasImpact => Root != null && Root.Kinds != ImpactKind.None;

    private int? _directCount, _containerCount, _shiftCount;
    public int DirectCount => _directCount ??= Root == null ? 0 : (Root.Category == ImpactCategory.Direct ? 1 : 0) + Root.CountDescendants(ImpactCategory.Direct);
    public int ContainerCount => _containerCount ??= Root?.CountDescendants(ImpactCategory.Container) ?? 0;
    public int ShiftCount => _shiftCount ??= Root?.CountDescendants(ImpactCategory.OffsetOnly) ?? 0;
}

public enum SymbolChangeKind { Changed, Removed, Added, Unreliable }

public sealed record SymbolImpact(
    string Kind,
    string Name,
    string? Owner,
    string? Before,
    string? After,
    SymbolChangeKind Change,
    bool IsDirect,
    string Location,
    IReadOnlyList<string> References,
    string? Warning = null)
{
    public string ChangeLabel => Change switch
    {
        SymbolChangeKind.Removed => "삭제",
        SymbolChangeKind.Added => Warning != null ? "추가 (계산 불가)" : "추가",
        SymbolChangeKind.Unreliable => "계산 불가",
        _ => "변경"
    };
    public string OriginLabel => IsDirect ? "직접 입력" : "연쇄 변경";
}

public sealed class ImpactAnalysis
{
    public List<string> Errors { get; } = new();
    public List<StructImpact> Structs { get; } = new();
    public List<SymbolImpact> Symbols { get; } = new();
    /// <summary>수정본에서 새로 생긴 컴파일 오류·미발견 타입</summary>
    public List<string> Diagnostics { get; } = new();
    /// <summary>삭제된 이름을 수정본에서 아직 쓰는 곳</summary>
    public List<RemovedReference> RemovedReferences { get; } = new();
    /// <summary>값을 계산할 수 없는 상수 이름 → 이유</summary>
    public Dictionary<string, string> UnreliableSymbols { get; } = new(StringComparer.Ordinal);
    public TimeSpan Elapsed { get; set; }
    /// <summary>결과 노드가 너무 많아 일부 하위 항목을 생략했는지</summary>
    public bool Truncated { get; set; }
    public bool Succeeded => Errors.Count == 0;
}
