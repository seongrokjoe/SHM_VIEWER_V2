using System.IO;
using ShmViewer.Core;
using ShmViewer.Core.Impact;
using ShmViewer.ViewModels;
using Xunit;

namespace ShmViewer.Tests;

public sealed class ImpactViewModelTests : IDisposable
{
    private sealed class MemoryStore : IImpactSettingsStore
    {
        public ImpactSettings Saved = new(false, new(), new());
        public ImpactSettings Load() => Saved;
        public void Save(ImpactSettings settings) => Saved = settings;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ShmViewer.Tests", Guid.NewGuid().ToString("N"));
    private readonly MemoryStore _store = new();
    private readonly List<string> _confirmations = new();

    public ImpactViewModelTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(EnumPath, ChangeImpactAnalyzerTests.EnumDef);
        File.WriteAllText(RunPath, ChangeImpactAnalyzerTests.Run);
    }

    public void Dispose() => Directory.Delete(_directory, true);

    private string EnumPath => Path.Combine(_directory, "_enumdef.h");
    private string RunPath => Path.Combine(_directory, "_Run.h");

    private ImpactViewModel Create(bool confirm = true)
        => new(_store, message => { _confirmations.Add(message); return confirm; }) { ShowSctcNotice = () => { } };

    private async Task<ImpactViewModel> LoadedAsync()
    {
        var vm = Create();
        vm.AddHeaderFiles(new[] { EnumPath, RunPath });
        await vm.Initialization;
        Assert.StartsWith("헤더 분석 완료", vm.Status);
        vm.NewTargetName = "tagRun";
        vm.AddTargetCommand.Execute(null);
        return vm;
    }

    private static void Select(ImpactViewModel vm, string name) => vm.SelectedSymbol = vm.Symbols.Single(s => s.Name == name);

    [Fact]
    public void UseSctc_LoadsPresetHeadersAndDefaultStructs()
    {
        var vm = Create();

        Assert.True(vm.SetUseSctc(true));

        var preset = SctcPreset.Load();
        Assert.Equal(preset.HeaderGroups.SelectMany(g => g.Files.Select(f => Path.Combine(g.Directory, f))), vm.HeaderFiles.Select(f => f.Path));
        Assert.Equal(new[] { "tagRun", "tagStcCfg", "tagDynCfg", "tagUnitInitial", "stMaintItem" }, vm.TargetStructs);
        Assert.True(vm.UseSctc);
        Assert.Empty(_confirmations); // 비어 있을 때는 묻지 않는다

        Assert.True(vm.SetUseSctc(false));
        Assert.Single(_confirmations);
        Assert.Empty(vm.HeaderFiles);
        Assert.Empty(vm.TargetStructs);
    }

    [Fact]
    public async Task UseSctc_AsksBeforeReplacingManualWork()
    {
        var vm = await LoadedAsync();
        var declined = new ImpactViewModel(new MemoryStore(), _ => false) { ShowSctcNotice = () => { } };
        declined.AddHeaderFiles(new[] { EnumPath });
        await declined.Initialization;

        Assert.False(declined.SetUseSctc(true));
        Assert.False(declined.UseSctc);
        Assert.Single(declined.HeaderFiles);

        Assert.True(vm.SetUseSctc(true));
        Assert.Contains(_confirmations, m => m.Contains("SCTC 기본 설정으로 교체"));
        Assert.Equal(5, vm.TargetStructs.Count);
    }

    [Fact]
    public async Task ManualHeaders_ListSymbolsAndAnalyzeEnumRemoval()
    {
        var vm = await LoadedAsync();

        Assert.Equal(new[] { "eTask_ID", "MAX_TMC", "MODULE_COUNT", "MAX_PATHS" }, vm.Symbols.Select(s => s.Name));
        Assert.Contains("분석 대상 구조체 1개 확인", vm.Status);

        vm.SymbolSearch = "eot";
        Assert.Equal("eTask_ID", Assert.Single(vm.Symbols).Name);
        vm.SymbolSearch = string.Empty;

        Select(vm, "eTask_ID");
        Assert.True(vm.IsEnumSelected);
        Assert.Equal(new[] { "맨 앞", "eTI_IDLE 뒤", "eTI_LOAD 뒤", "eTI_UNLOAD 뒤", "eTI_PICK 뒤", "eTI_PLACE 뒤", "eTI_EOT 뒤" }, vm.InsertPositions);
        Assert.Equal("eTI_EOT 뒤", vm.NewMemberPosition);
        vm.EnumeratorRows.Single(r => r.Name == "eTI_LOAD").IsRemoved = true;
        vm.EnumeratorRows.Single(r => r.Name == "eTI_UNLOAD").IsRemoved = true;
        Assert.Equal(new[] { "eTask_ID: eTI_LOAD 삭제", "eTask_ID: eTI_UNLOAD 삭제" }, vm.Changes.Select(c => c.Description));

        Assert.True(vm.AnalyzeCommand.CanExecute(null));
        await vm.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.ErrorText);
        Assert.StartsWith("영향받은 구조체 1/1개", vm.Summary);
        var stTask = vm.Rows.Single(r => r.Node?.Path == "tagRun.stTask");
        Assert.Equal("Direct", stTask.Category);
        Assert.Equal("tagTaskInfo[eTI_EOT]", stTask.TypeText);
        Assert.Equal("[5] → [3] (-2)", stTask.ArrayText);
        Assert.Equal("40 → 24 (-16)", stTask.SizeText);
        Assert.Contains(vm.SymbolResults, s => s.Name == "eTI_EOT" && s.After == "3");

        // offset만 이동한 줄 숨기기
        Assert.Contains(vm.Rows, r => r.Category == "OffsetOnly");
        vm.ShowOffsetOnly = false;
        Assert.DoesNotContain(vm.Rows, r => r.Category == "OffsetOnly");

        // 접으면 하위 줄이 빠지고, 펼치면 돌아온다
        var root = vm.Rows[0];
        var count = vm.Rows.Count;
        root.IsExpanded = false;
        Assert.Single(vm.Rows);
        root.IsExpanded = true;
        Assert.Equal(count, vm.Rows.Count);

        vm.SelectedRow = stTask;
        Assert.Contains("tagRun.stTask", vm.DetailText);
        Assert.Contains("[5] → [3]", vm.DetailText);
    }

    [Fact]
    public async Task EnumEditor_StaysInSyncWithChangeList()
    {
        var vm = await LoadedAsync();
        Select(vm, "eTask_ID");
        var pick = vm.EnumeratorRows.Single(r => r.Name == "eTI_PICK");

        pick.NewValue = "10";
        Assert.Equal("eTask_ID: eTI_PICK (자동) → = 10", Assert.Single(vm.Changes).Description);
        pick.NewValue = "20";
        Assert.Equal("eTask_ID: eTI_PICK (자동) → = 20", Assert.Single(vm.Changes).Description);
        pick.NewValue = "자동"; // 원래 명시 값이 없으므로 변경 없음
        Assert.Empty(vm.Changes);

        var idle = vm.EnumeratorRows.Single(r => r.Name == "eTI_IDLE");
        idle.NewValue = "자동";
        Assert.Equal("eTask_ID: eTI_IDLE = 0 → (자동)", Assert.Single(vm.Changes).Description);
        Assert.Equal("자동", idle.NewValue);

        idle.IsRemoved = true; // 삭제하면 값 변경은 빠진다
        Assert.Equal("eTask_ID: eTI_IDLE 삭제", Assert.Single(vm.Changes).Description);
        vm.RemoveChangeCommand.Execute(vm.Changes[0]);
        Assert.False(idle.IsRemoved);

        vm.NewMemberName = "eTI_NEW";
        vm.NewMemberPosition = "eTI_PICK 뒤";
        vm.AddEnumMemberCommand.Execute(null);
        Assert.Equal("eTask_ID: eTI_NEW 추가 (eTI_PICK 뒤)", Assert.Single(vm.Changes).Description);
        vm.NewMemberName = "eTI_FIRST";
        vm.NewMemberValue = "-1";
        vm.NewMemberPosition = "맨 앞";
        vm.AddEnumMemberCommand.Execute(null);
        Assert.Equal("eTask_ID: eTI_FIRST = -1 추가 (맨 앞)", vm.Changes[1].Description);
        vm.NewMemberName = "eTI_EOT";
        vm.AddEnumMemberCommand.Execute(null);
        Assert.Contains("이미 있는 이름", vm.EditorMessage);
    }

    [Fact]
    public async Task ValueChanges_ReplacePreviousEntryForSameSymbol()
    {
        var vm = await LoadedAsync();
        Select(vm, "MODULE_COUNT");
        Assert.True(vm.IsValueSymbolSelected);
        Assert.Equal("10", vm.NewValue);

        vm.NewValue = "20";
        vm.AddValueChangeCommand.Execute(null);
        vm.NewValue = "30";
        vm.AddValueChangeCommand.Execute(null);
        Assert.Equal("MODULE_COUNT: 10 → 30", Assert.Single(vm.Changes).Description);

        vm.AddRemovalCommand.Execute(null);
        Assert.Equal("MODULE_COUNT 삭제 (기존 값 10)", Assert.Single(vm.Changes).Description);

        Select(vm, "MAX_PATHS");
        vm.NewValue = "24";
        vm.AddValueChangeCommand.Execute(null);
        Assert.Equal(2, vm.Changes.Count);

        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains(vm.Diagnostics, d => d.Contains("MODULE_COUNT"));
        Assert.Contains(vm.SymbolResults, s => s.Name == "MODULE_COUNT" && s.Change == SymbolChangeKind.Removed && s.References.Count == 2);
    }

    [Fact]
    public async Task RemovedMembersStillUsed_AreShownFixableAndConfirmedBeforeAnalysis()
    {
        var unitPath = Path.Combine(_directory, "_unit.h");
        File.WriteAllText(unitPath, ChangeImpactAnalyzerTests.MaxUnit);
        var answer = false;
        var vm = new ImpactViewModel(new MemoryStore(), m => { _confirmations.Add(m); return answer; }) { ShowSctcNotice = () => { } };
        vm.AddHeaderFiles(new[] { unitPath });
        await vm.Initialization;
        vm.NewTargetName = "tagUnitRun";
        vm.AddTargetCommand.Execute(null);

        Select(vm, "eMAX_UNIT");
        vm.EnumeratorRows.Single(r => r.Name == "MAX_A").IsRemoved = true;
        vm.EnumeratorRows.Single(r => r.Name == "MAX_B").IsRemoved = true;
        await vm.ReferenceCheck;

        // 삭제한 멤버를 아직 쓰는 MAX_UNIT을 바로 알려준다.
        var warning = Assert.Single(vm.ReferenceWarnings);
        Assert.True(vm.HasReferenceWarnings);
        Assert.Equal(("enum eMAX_UNIT · MAX_UNIT", "삭제된 MAX_A, MAX_B 사용", true), (warning.Title, warning.RemovedLabel, warning.CanEditValue));
        Assert.Equal("(MAX_A+MAX_B+MAX_C+MAX_D)", warning.EditText);
        Assert.True(vm.EnumeratorRows.Single(r => r.Name == "MAX_UNIT").HasWarning);
        Assert.False(vm.EnumeratorRows.Single(r => r.Name == "MAX_C").HasWarning);

        // 분석 전에 묻고, 아니요면 분석하지 않는다.
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains("삭제한 항목을 아직 쓰는 곳이 1곳", _confirmations.Last());
        Assert.Contains("enum eMAX_UNIT · MAX_UNIT (_unit.h:7)", _confirmations.Last());
        Assert.Empty(vm.Rows);

        // 그대로 분석하면 결과에 '계산 불가'로 표시한다.
        answer = true;
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains("계산 불가 3개", vm.Summary);
        Assert.True(vm.HasResultWarning);
        Assert.Contains(vm.SymbolResults, s => s.Name == "MAX_UNIT" && s.ChangeLabel == "계산 불가");
        var uncertain = vm.Rows.Single(r => r.Node?.Path == "tagUnitRun.stUnit");
        Assert.Equal(("tagUnit[MAX_UNIT]", "[33] → 계산 불가"), (uncertain.TypeText, uncertain.ArrayText));

        // 그 자리에서 식을 고치면 변경점이 들어가고 경고가 사라진다.
        warning.EditText = "(MAX_A+MAX_C+MAX_D)";
        warning.ApplyCommand.Execute(null);
        Assert.Contains("MAX_A", vm.ReferenceMessage);
        warning.EditText = "(MAX_C+MAX_D)";
        warning.ApplyCommand.Execute(null);
        Assert.Contains(vm.Changes, c => c.Description == "eMAX_UNIT: MAX_UNIT = (MAX_A+MAX_B+MAX_C+MAX_D) → = (MAX_C+MAX_D)");
        await vm.ReferenceCheck;
        Assert.Empty(vm.ReferenceWarnings);
        Assert.Equal("(MAX_C+MAX_D)", vm.EnumeratorRows.Single(r => r.Name == "MAX_UNIT").NewValue);

        var asked = _confirmations.Count;
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(asked, _confirmations.Count);
        Assert.False(vm.HasResultWarning);
        Assert.Contains(vm.SymbolResults, s => s.Name == "MAX_UNIT" && s.Before == "33" && s.After == "21");
        var stUnit = vm.Rows.Single(r => r.Node?.Path == "tagUnitRun.stUnit");
        Assert.Equal(("tagUnit[MAX_UNIT]", "[33] → [21] (-12)"), (stUnit.TypeText, stUnit.ArrayText));
        vm.SelectedRow = stUnit;
        Assert.Contains("배열   : [33] → [21] (-12)", vm.DetailText);
    }

    [Fact]
    public async Task RemovedNameUsedInStruct_OpensDeclarationForEditing()
    {
        var vm = await LoadedAsync();
        Select(vm, "eTask_ID");
        vm.EnumeratorRows.Single(r => r.Name == "eTI_EOT").IsRemoved = true;
        await vm.ReferenceCheck;

        var warning = Assert.Single(vm.ReferenceWarnings);
        Assert.Equal(("struct tagRun", false, true), (warning.Title, warning.CanEditValue, warning.CanOpenDeclaration));
        Assert.Contains("stTask[eTI_EOT]", warning.Code);

        warning.OpenDeclarationCommand.Execute(null);
        Assert.Equal(1, vm.SelectedInputTab);
        Assert.StartsWith("typedef struct tagRun", vm.DeclarationText);

        vm.DeclarationText = vm.DeclarationText.Replace("stTask[eTI_EOT]", "stTask[eTI_PLACE]");
        vm.AddDeclarationsCommand.Execute(null);
        await vm.ReferenceCheck;
        Assert.Empty(vm.ReferenceWarnings);

        // 선언문으로 바꾼 선언 안에서 다시 쓰면 그 선언문을 열어 고치게 한다.
        vm.DeclarationText = vm.Changes.OfType<DeclarationReplacement>().Single().Text.Replace("eTI_PLACE", "eTI_EOT");
        vm.AddDeclarationsCommand.Execute(null);
        await vm.ReferenceCheck;
        warning = Assert.Single(vm.ReferenceWarnings);
        Assert.True(warning.CanOpenDeclaration);
        vm.DeclarationText = string.Empty;
        warning.OpenDeclarationCommand.Execute(null);
        Assert.Contains("stTask[eTI_EOT]", vm.DeclarationText);
    }

    [Fact]
    public async Task EnumMemberSearch_FiltersRowsAndKeepsEdits()
    {
        var vm = await LoadedAsync();
        Select(vm, "eTask_ID");
        Assert.Equal(6, vm.EnumeratorRows.Count);
        Assert.Equal(("", "6개", false), (vm.EnumMemberSearch, vm.EnumMemberCountText, vm.HasEnumMemberSearch));

        // 이름 일부 (대소문자 무시)
        vm.EnumMemberSearch = "load";
        Assert.Equal(new[] { "eTI_LOAD", "eTI_UNLOAD" }, vm.EnumeratorRows.Select(r => r.Name));
        Assert.Equal(("2 / 6개", true), (vm.EnumMemberCountText, vm.HasEnumMemberSearch));
        vm.EnumeratorRows[0].IsRemoved = true;

        // 현재 값
        vm.EnumMemberSearch = "3";
        Assert.Equal("eTI_PICK", Assert.Single(vm.EnumeratorRows).Name);
        vm.EnumeratorRows[0].NewValue = "10";

        vm.EnumMemberSearch = "zzz";
        Assert.Empty(vm.EnumeratorRows);
        Assert.True(vm.HasNoEnumMemberMatch);

        // 검색어를 지워도 체크와 새 값은 남는다. 열 너비는 전체 멤버로 맞춘다.
        vm.ClearEnumMemberSearchCommand.Execute(null);
        Assert.Equal(6, vm.EnumeratorRows.Count);
        Assert.Equal(6, vm.AllEnumeratorRows.Count);
        Assert.False(vm.HasNoEnumMemberMatch);
        Assert.True(vm.EnumeratorRows.Single(r => r.Name == "eTI_LOAD").IsRemoved);
        Assert.Equal("10", vm.EnumeratorRows.Single(r => r.Name == "eTI_PICK").NewValue);
        Assert.Equal(new[] { "eTask_ID: eTI_LOAD 삭제", "eTask_ID: eTI_PICK (자동) → = 10" }, vm.Changes.Select(c => c.Description));

        // 명시 값(식)으로도 찾는다: MAX_A를 쓰는 MAX_UNIT도 함께 나온다.
        var unitPath = Path.Combine(_directory, "_unit.h");
        File.WriteAllText(unitPath, ChangeImpactAnalyzerTests.MaxUnit);
        vm.AddHeaderFiles(new[] { unitPath });
        await vm.Initialization;
        Select(vm, "eMAX_UNIT");
        vm.EnumMemberSearch = "max_a";
        Assert.Equal(new[] { "MAX_A", "MAX_UNIT" }, vm.EnumeratorRows.Select(r => r.Name));

        // 다른 항목을 골랐다가 돌아오면 검색어는 새로 시작한다.
        Select(vm, "eTask_ID");
        Assert.Equal(("", 6), (vm.EnumMemberSearch, vm.EnumeratorRows.Count));
        vm.EnumMemberSearch = "pick";
        Select(vm, "MODULE_COUNT");
        Assert.Empty(vm.EnumeratorRows);
        Select(vm, "eTask_ID");
        Assert.Equal(("", 6), (vm.EnumMemberSearch, vm.EnumeratorRows.Count));

        // 위쪽 검색어가 멤버 이름에 맞아 찾은 enum이면 그 멤버로 좁혀서 시작한다.
        vm.SelectedSymbol = null;
        vm.SymbolSearch = "eot";
        Select(vm, "eTask_ID");
        Assert.Equal("eot", vm.EnumMemberSearch);
        Assert.Equal("eTI_EOT", Assert.Single(vm.EnumeratorRows).Name);

        // 위쪽 검색어가 enum 이름에 맞으면 전체 멤버를 보여준다.
        vm.SelectedSymbol = null;
        vm.SymbolSearch = "task";
        Select(vm, "eTask_ID");
        Assert.Equal(("", 6), (vm.EnumMemberSearch, vm.EnumeratorRows.Count));
    }

    [Fact]
    public async Task Declarations_CanBeLoadedEditedAndAdded()
    {
        var vm = await LoadedAsync();

        vm.DeclarationLookupName = "tagTaskInfo";
        vm.LoadDeclarationCommand.Execute(null);
        Assert.StartsWith("typedef struct tagTaskInfo", vm.DeclarationText);

        vm.DeclarationText = vm.DeclarationText.Replace("int state;", "int state; int extra;");
        vm.AddDeclarationsCommand.Execute(null);
        Assert.Equal("struct tagTaskInfo 선언 교체", Assert.Single(vm.Changes).Description);
        Assert.Equal(string.Empty, vm.DeclarationText);

        vm.DeclarationText = "garbage here";
        vm.AddDeclarationsCommand.Execute(null);
        Assert.Contains("인식하지 못한", vm.DeclarationMessage);
        Assert.Single(vm.Changes);

        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Contains(vm.Rows, r => r.Node?.Path == "tagRun.stTask[].extra" && r.Category == "Added");
    }

    [Fact]
    public async Task Analyze_RereadsHeadersEditedOnDisk()
    {
        var vm = await LoadedAsync();
        Select(vm, "MODULE_COUNT");
        vm.NewValue = "11";
        vm.AddValueChangeCommand.Execute(null);

        // 사용자가 파일을 직접 고친 뒤 분석하면 고친 내용이 원본이 된다.
        File.WriteAllText(EnumPath, ChangeImpactAnalyzerTests.EnumDef.Replace("#define MODULE_COUNT    10", "#define MODULE_COUNT    12"));
        await vm.AnalyzeCommand.ExecuteAsync(null);

        Assert.Contains(vm.SymbolResults, s => s.Name == "MODULE_COUNT" && s.Before == "12" && s.After == "11");
        Assert.Equal("12", vm.Symbols.Single(s => s.Name == "MODULE_COUNT").Expression);
    }

    [Fact]
    public async Task AnalyzeErrors_AreShownWithoutResults()
    {
        var vm = await LoadedAsync();
        vm.DeclarationText = "enum eTask_ID { eTI_IDLE, eTI_EOT };";
        vm.AddDeclarationsCommand.Execute(null);
        Select(vm, "eTask_ID");
        vm.EnumeratorRows[1].IsRemoved = true;

        await vm.AnalyzeCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("겹칩니다", vm.ErrorText);
        Assert.Empty(vm.Rows);
    }

    [Fact]
    public void LargeResults_ExpandOnlyUpToLimitAndToggleInBulk()
    {
        // 구조체 멤버 300개, 각 멤버 아래 20개 → 6,301개 노드
        var root = new ImpactNode { Name = "tagBig", Path = "tagBig", Kinds = ImpactKind.ChildrenChanged };
        for (var i = 0; i < 300; i++)
        {
            var member = new ImpactNode { Name = $"m{i}", Path = $"tagBig.m{i}", Kinds = ImpactKind.ChildrenChanged | ImpactKind.SizeChanged };
            for (var j = 0; j < 20; j++)
                member.Children.Add(new ImpactNode { Name = $"c{j}", Path = $"tagBig.m{i}.c{j}", Kinds = j % 2 == 0 ? ImpactKind.CountChanged : ImpactKind.OffsetShifted });
            root.Children.Add(member);
        }
        var analysis = new ImpactAnalysis();
        analysis.Structs.Add(new StructImpact { StructName = "tagBig", Root = root });
        var vm = Create();

        vm.ShowResult(analysis);
        Assert.Equal(301 + 84 * 20, vm.Rows.Count); // 얕은 쪽부터 2,000줄을 넘지 않을 때까지만 펼친다
        Assert.True(vm.Rows.Last().HasChildren);
        Assert.False(vm.Rows.Last().IsExpanded);

        vm.ExpandAllCommand.Execute(null);
        Assert.Equal(1 + 300 + 300 * 20, vm.Rows.Count);
        vm.ShowOffsetOnly = false;
        Assert.Equal(1 + 300 + 300 * 10, vm.Rows.Count);
        vm.Rows[0].IsExpanded = false; // 3,300줄을 한 번에 빼기
        Assert.Single(vm.Rows);
        vm.Rows[0].IsExpanded = true;
        Assert.Equal(1 + 300 + 300 * 10, vm.Rows.Count);
        vm.CollapseAllCommand.Execute(null);
        Assert.Equal(301, vm.Rows.Count);
    }

    [Fact]
    public async Task Settings_KeepManualInputsButNotSctc()
    {
        var vm = await LoadedAsync();
        Assert.Equal(new[] { EnumPath, RunPath }, _store.Saved.Headers);
        Assert.Equal(new[] { "tagRun" }, _store.Saved.Targets);

        var restored = Create();
        await restored.Initialization;
        Assert.Equal(2, restored.HeaderFiles.Count);
        Assert.Equal(new[] { "tagRun" }, restored.TargetStructs);
        Assert.NotEmpty(restored.Symbols);

        restored.SetUseSctc(true);
        Assert.True(_store.Saved.UseSctc);
        var afterSctc = Create();
        Assert.False(afterSctc.UseSctc);
        Assert.Empty(afterSctc.HeaderFiles);
        Assert.Empty(afterSctc.TargetStructs);
    }
}
