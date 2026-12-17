using ShmViewer.Core.Impact;
using ShmViewer.Core.Parser;
using Xunit;

namespace ShmViewer.Tests;

public sealed class ChangeImpactAnalyzerTests
{
    internal const string EnumDef = """
        #ifndef _ENUMDEF_H
        #define _ENUMDEF_H
        #define MODULE_COUNT    10      // 모듈 수
        #define MAX_TMC         (MODULE_COUNT * 2)
        const int MAX_PATHS = 12;

        enum eTask_ID
        {
            eTI_IDLE = 0,
            eTI_LOAD,       /* 1 */
            eTI_UNLOAD,     // 2
            eTI_PICK,
            eTI_PLACE,
            eTI_EOT
        };
        #endif
        """;

    internal const string Run = """
        typedef struct tagLogInfo { int code; char text[12]; } tagLogInfo;
        typedef struct tagTMCInfo
        {
            int id;
            int stConf[MAX_PATHS];
        } tagTMCInfo;
        typedef struct tagTaskInfo { eTask_ID task; int state; } tagTaskInfo;
        typedef struct tagRun
        {
            int         sizetagRun;
            tagLogInfo  stLog[MODULE_COUNT];
            tagTMCInfo  stTMC[4];
            tagTaskInfo stTask[eTI_EOT];
            long        lTmc[MAX_TMC];
            eTask_ID    curTask;
            int         tail;
        } tagRun;
        typedef struct tagOther { int a; int b; } tagOther;
        """;

    internal static readonly HeaderSource[] Sources =
    {
        new(@"C:\sctc\_enumdef.h", EnumDef),
        new(@"C:\sctc\_Run.h", Run)
    };

    private static readonly string[] Targets = { "tagRun", "tagOther" };

    private static ImpactAnalysis Analyze(params HeaderChange[] changes)
    {
        var analysis = new ChangeImpactAnalyzer().Analyze(Sources, Targets, changes);
        Assert.True(analysis.Succeeded, string.Join(Environment.NewLine, analysis.Errors));
        return analysis;
    }

    private static ImpactNode Node(ImpactAnalysis analysis, string path)
    {
        var root = analysis.Structs.Single(s => s.StructName == path.Split('.')[0]).Root!;
        return Find(root, path) ?? throw new Xunit.Sdk.XunitException($"'{path}' 노드가 결과에 없습니다.");

        static ImpactNode? Find(ImpactNode node, string path)
            => node.Path == path ? node : node.Children.Select(c => Find(c, path)).FirstOrDefault(n => n != null);
    }

    private static SymbolImpact Symbol(ImpactAnalysis analysis, string name) => analysis.Symbols.Single(s => s.Name == name);

    [Fact]
    public void RemovingEnumMembers_ShiftsLaterValues_AndReportsEveryUse()
    {
        var analysis = Analyze(new EnumMemberRemoval("eTask_ID", "eTI_LOAD"), new EnumMemberRemoval("eTask_ID", "eTI_UNLOAD"));

        var eot = Symbol(analysis, "eTI_EOT");
        Assert.Equal(("5", "3", SymbolChangeKind.Changed, false), (eot.Before, eot.After, eot.Change, eot.IsDirect));
        Assert.Equal("eTask_ID", eot.Owner);
        Assert.Equal("_enumdef.h:14", eot.Location);
        var removed = Symbol(analysis, "eTI_LOAD");
        Assert.Equal((SymbolChangeKind.Removed, true), (removed.Change, removed.IsDirect));
        Assert.Empty(removed.References);

        var stTask = Node(analysis, "tagRun.stTask");
        Assert.Equal(ImpactCategory.Direct, stTask.Category);
        Assert.True(stTask.Kinds.HasFlag(ImpactKind.CountChanged));
        // TYPE은 헤더에 적힌 이름 그대로, 실제 숫자는 배열 크기로 따로 본다.
        Assert.Equal(("tagTaskInfo[eTI_EOT]", "tagTaskInfo[eTI_EOT]", 40, 24), (stTask.TypeBefore, stTask.TypeAfter, stTask.SizeBefore, stTask.SizeAfter));
        Assert.Equal(("[5]", "[3]", false), (stTask.ArrayBefore, stTask.ArrayAfter, stTask.ArrayUncertain));
        Assert.Contains(stTask.Reasons, r => r.Contains("[5] → [3]") && r.Contains("eTI_EOT: 5 → 3"));
        Assert.Contains(stTask.Reasons, r => r.Contains("배열 인덱스"));

        var task = Node(analysis, "tagRun.stTask[].task");
        Assert.True(task.Kinds.HasFlag(ImpactKind.EnumMeaningChanged));
        Assert.True(Node(analysis, "tagRun.curTask").Kinds.HasFlag(ImpactKind.EnumMeaningChanged));

        var tail = Node(analysis, "tagRun.tail");
        Assert.Equal(ImpactCategory.OffsetOnly, tail.Category);
        Assert.Equal(-16, tail.OffsetAfter - tail.OffsetBefore);

        var run = analysis.Structs.Single(s => s.StructName == "tagRun");
        Assert.Equal(ImpactCategory.Container, run.Root!.Category);
        Assert.Equal(16, run.Root.SizeBefore - run.Root.SizeAfter);
        Assert.Equal("영향 없음", analysis.Structs.Single(s => s.StructName == "tagOther").Note);
        Assert.Empty(analysis.Diagnostics);
    }

    [Fact]
    public void ChangingDefine_PropagatesThroughDependentDefines()
    {
        var analysis = Analyze(new ConstantValueChange(HeaderSymbolKind.Define, "MODULE_COUNT", "10", "20"));

        Assert.Equal(("10", "20", true), (Symbol(analysis, "MODULE_COUNT").Before, Symbol(analysis, "MODULE_COUNT").After, Symbol(analysis, "MODULE_COUNT").IsDirect));
        var maxTmc = Symbol(analysis, "MAX_TMC");
        Assert.Equal(("20", "40", false), (maxTmc.Before, maxTmc.After, maxTmc.IsDirect));

        Assert.Contains(Node(analysis, "tagRun.stLog").Reasons, r => r.Contains("[10] → [20]") && r.Contains("MODULE_COUNT: 10 → 20"));
        Assert.Contains(Node(analysis, "tagRun.lTmc").Reasons, r => r.Contains("[20] → [40]") && r.Contains("MAX_TMC: 20 → 40"));
        var stTmc = Node(analysis, "tagRun.stTMC");
        Assert.Equal(ImpactCategory.OffsetOnly, stTmc.Category);
        Assert.Equal(160, stTmc.OffsetAfter - stTmc.OffsetBefore);
        Assert.Empty(stTmc.Children);
    }

    [Fact]
    public void ChangingConst_InsideNestedStructArray_ShowsElementAndOuterArray()
    {
        var analysis = Analyze(new ConstantValueChange(HeaderSymbolKind.Const, "MAX_PATHS", "12", "24"));

        var constant = Symbol(analysis, "MAX_PATHS");
        Assert.Equal(("const", "12", "24"), (constant.Kind, constant.Before, constant.After));
        var size = Symbol(analysis, "tagTMCInfo");
        Assert.Equal(("52 bytes", "100 bytes"), (size.Before, size.After));

        var stTmc = Node(analysis, "tagRun.stTMC");
        Assert.Equal(ImpactCategory.Container, stTmc.Category);
        Assert.Equal((208, 400), (stTmc.SizeBefore, stTmc.SizeAfter));
        var conf = Node(analysis, "tagRun.stTMC[].stConf");
        Assert.Equal(ImpactCategory.Direct, conf.Category);
        Assert.Contains(conf.Reasons, r => r.Contains("[12] → [24]") && r.Contains("MAX_PATHS: 12 → 24"));
        Assert.Equal(ImpactCategory.OffsetOnly, Node(analysis, "tagRun.stTask").Category);
    }

    [Fact]
    public void RemovingSymbolThatIsStillUsed_ReportsReferencesAndCompileError()
    {
        var analysis = Analyze(new EnumMemberRemoval("eTask_ID", "eTI_EOT"));

        var eot = Symbol(analysis, "eTI_EOT");
        Assert.Equal(SymbolChangeKind.Removed, eot.Change);
        var reference = Assert.Single(eot.References);
        Assert.StartsWith("_Run.h:13", reference);
        Assert.Contains("stTask[eTI_EOT]", reference);

        Assert.True(Node(analysis, "tagRun.stTask").Kinds.HasFlag(ImpactKind.BrokenReference));
        Assert.Contains(analysis.Diagnostics, d => d.Contains("_Run.h:13") && d.Contains("eTI_EOT"));
    }

    internal const string MaxUnit = """
        enum eMAX_UNIT
        {
            MAX_A = 10,
            MAX_B = 2,
            MAX_C = 1,
            MAX_D = 20,
            MAX_UNIT = (MAX_A+MAX_B+MAX_C+MAX_D),
            MAX_NEXT
        };
        #define UNIT_SLOTS (MAX_UNIT * 2)
        typedef char UnitName[8];
        typedef struct tagUnit { int id; UnitName name; } tagUnit;
        typedef struct tagUnitRun
        {
            int      head;
            tagUnit  stUnit[MAX_UNIT];
            int      slots[UNIT_SLOTS];
            UnitName names[MAX_C];
            int      tail;
        } tagUnitRun;
        """;

    private static readonly HeaderSource[] MaxUnitSources = { new(@"C:\sctc\_unit.h", MaxUnit) };

    [Fact]
    public void RemovedMembersStillUsedInAnotherValue_AreReportedAndMarkedUncomputable()
    {
        var changes = new HeaderChange[] { new EnumMemberRemoval("eMAX_UNIT", "MAX_A"), new EnumMemberRemoval("eMAX_UNIT", "MAX_B") };

        // 분석 전에도 같은 결과를 얻을 수 있다 (화면에서 바로 알릴 때 사용)
        var live = Assert.Single(RemovedReferenceFinder.Find(MaxUnitSources, changes));
        Assert.Equal((ReferenceSiteKind.EnumValue, "eMAX_UNIT", "MAX_UNIT", "(MAX_A+MAX_B+MAX_C+MAX_D)", "_unit.h:7"),
            (live.Site, live.EnumName, live.Name, live.Expression, live.Location));
        Assert.Equal(new[] { "MAX_A", "MAX_B" }, live.RemovedNames);

        var analysis = new ChangeImpactAnalyzer().Analyze(MaxUnitSources, new[] { "tagUnitRun" }, changes);
        Assert.True(analysis.Succeeded);
        Assert.Single(analysis.RemovedReferences);

        // clang은 오류 난 MAX_UNIT을 앞 멤버+1(=21)로 채운다. 그 값을 결과로 믿으면 안 된다.
        var maxUnit = Symbol(analysis, "MAX_UNIT");
        Assert.Equal((SymbolChangeKind.Unreliable, "33", "계산 불가", "계산 불가"), (maxUnit.Change, maxUnit.Before, maxUnit.After, maxUnit.ChangeLabel));
        Assert.Equal("삭제된 MAX_A, MAX_B 참조", maxUnit.Warning);
        Assert.Equal("앞 멤버 MAX_UNIT의 값을 계산할 수 없음", Symbol(analysis, "MAX_NEXT").Warning);
        Assert.Equal("MAX_UNIT 값을 계산할 수 없음", Symbol(analysis, "UNIT_SLOTS").Warning);
        Assert.Equal(new[] { "MAX_UNIT", "MAX_NEXT", "UNIT_SLOTS" }.OrderBy(n => n), analysis.UnreliableSymbols.Keys.OrderBy(n => n));

        var stUnit = Node(analysis, "tagUnitRun.stUnit");
        Assert.True(stUnit.ArrayUncertain);
        Assert.True(stUnit.Kinds.HasFlag(ImpactKind.BrokenReference));
        Assert.Equal("tagUnit[MAX_UNIT]", stUnit.TypeAfter);
        Assert.Contains(stUnit.Reasons, r => r.StartsWith("배열 크기 계산 불가: MAX_UNIT") && r.Contains("삭제된 MAX_A, MAX_B 참조"));
        Assert.True(Node(analysis, "tagUnitRun.slots").ArrayUncertain);

        // 그 배열을 품은 구조체 크기와 뒤쪽 offset도 믿을 수 없다고 알린다.
        var run = Symbol(analysis, "tagUnitRun");
        Assert.Equal((SymbolChangeKind.Unreliable, "계산 불가"), (run.Change, run.After));
        Assert.StartsWith("계산할 수 없는 MAX_UNIT을(를) 배열 크기로 씀", run.Warning);
        Assert.Contains(Node(analysis, "tagUnitRun.tail").Reasons, r => r.StartsWith("offset 이동") && r.Contains("계산할 수 없는 MAX_UNIT"));
        Assert.Contains(analysis.Structs.Single().Root!.Reasons, r => r.StartsWith("전체 크기") && r.Contains("실제와 다름"));
    }

    [Fact]
    public void FixingTheExpressionTogether_GivesTheExpectedValues()
    {
        var analysis = new ChangeImpactAnalyzer().Analyze(MaxUnitSources, new[] { "tagUnitRun" }, new HeaderChange[]
        {
            new EnumMemberRemoval("eMAX_UNIT", "MAX_A"),
            new EnumMemberRemoval("eMAX_UNIT", "MAX_B"),
            new EnumMemberValueChange("eMAX_UNIT", "MAX_UNIT", "(MAX_A+MAX_B+MAX_C+MAX_D)", "(MAX_C+MAX_D)")
        });

        Assert.True(analysis.Succeeded);
        Assert.Empty(analysis.RemovedReferences);
        Assert.Empty(analysis.UnreliableSymbols);
        Assert.Empty(analysis.Diagnostics);
        Assert.Equal(("33", "21", SymbolChangeKind.Changed), (Symbol(analysis, "MAX_UNIT").Before, Symbol(analysis, "MAX_UNIT").After, Symbol(analysis, "MAX_UNIT").Change));
        Assert.Equal(("66", "42"), (Symbol(analysis, "UNIT_SLOTS").Before, Symbol(analysis, "UNIT_SLOTS").After));

        var stUnit = Node(analysis, "tagUnitRun.stUnit");
        Assert.Equal(("tagUnit[MAX_UNIT]", "tagUnit[MAX_UNIT]", "[33]", "[21]"), (stUnit.TypeBefore, stUnit.TypeAfter, stUnit.ArrayBefore, stUnit.ArrayAfter));
        Assert.Contains(stUnit.Reasons, r => r.Contains("[33] → [21]") && r.Contains("MAX_UNIT: 33 → 21"));
        var slots = Node(analysis, "tagUnitRun.slots");
        Assert.Equal(("int[UNIT_SLOTS]", "[66]", "[42]"), (slots.TypeAfter, slots.ArrayBefore, slots.ArrayAfter));
        // typedef 배열은 원문에 없는 차원을 숫자로 붙인다.
        var names = Node(analysis, "tagUnitRun.names");
        Assert.Equal(("char[MAX_C][8]", "[1][8]"), (names.TypeAfter, names.ArrayAfter));
    }

    [Fact]
    public void ReferenceFinder_TellsWhereEachRemovedNameIsStillUsed()
    {
        var source = new HeaderSource(@"C:\h\limits.h", """
            #define LIMIT_A 4
            #define LIMIT_SUM (LIMIT_A + 1)
            const int C_LIMIT = LIMIT_A * 2, C_OTHER = 3;
            #ifdef LIMIT_A
            #endif
            enum E { E_A = LIMIT_A, E_B };   // LIMIT_A in comment
            typedef struct tagS { int v[LIMIT_A]; int w[LIMIT_A]; } tagS;
            """);

        var found = RemovedReferenceFinder.Find(new[] { source }, new HeaderChange[] { new ConstantRemoval(HeaderSymbolKind.Define, "LIMIT_A", "4") });

        Assert.Equal(new[]
        {
            (ReferenceSiteKind.DefineValue, "LIMIT_SUM", 2, 1),
            (ReferenceSiteKind.ConstValue, "C_LIMIT", 3, 1),
            (ReferenceSiteKind.Other, string.Empty, 4, 1),
            (ReferenceSiteKind.EnumValue, "E_A", 6, 1),
            (ReferenceSiteKind.Declaration, "tagS", 7, 2),
        }, found.Select(r => (r.Site, r.Name, r.Line, r.Count)));
        Assert.Equal("struct tagS", found[^1].Title);
        Assert.Equal("enum E · E_A", found[3].Title);
        Assert.Empty(RemovedReferenceFinder.Find(new[] { source }, new HeaderChange[] { new ConstantValueChange(HeaderSymbolKind.Define, "LIMIT_A", "4", "5") }));
    }

    [Fact]
    public void AddingAndRenumberingEnumMembers_UpdatesFollowingValues()
    {
        var analysis = Analyze(
            new EnumMemberAddition("eTask_ID", "eTI_NEW", null, "eTI_PLACE"),
            new EnumMemberValueChange("eTask_ID", "eTI_PICK", null, "10"));

        Assert.Equal(("3", "10"), (Symbol(analysis, "eTI_PICK").Before, Symbol(analysis, "eTI_PICK").After));
        Assert.Equal(("12", true), (Symbol(analysis, "eTI_NEW").After, Symbol(analysis, "eTI_NEW").IsDirect));
        Assert.Equal(("5", "13"), (Symbol(analysis, "eTI_EOT").Before, Symbol(analysis, "eTI_EOT").After));
        Assert.Contains(Node(analysis, "tagRun.stTask").Reasons, r => r.Contains("[5] → [13]"));
    }

    [Fact]
    public void PastedDeclarations_ReplaceOriginalsByName()
    {
        var replacements = DeclarationReplacement.Parse("""
            #define MODULE_COUNT 12
            typedef struct tagTaskInfo
            {
                eTask_ID task;
                int      state;
                double   extra;   // 새 멤버
            } tagTaskInfo;
            """, Sources, out var errors);

        Assert.Empty(errors);
        Assert.Equal(new[] { "#define MODULE_COUNT 선언 교체", "struct tagTaskInfo 선언 교체" }, replacements.Select(r => r.Description));
        var analysis = Analyze(replacements.ToArray<HeaderChange>());

        Assert.True(Node(analysis, "tagRun.stTask[].extra").Kinds.HasFlag(ImpactKind.Added));
        Assert.Equal(ImpactCategory.Container, Node(analysis, "tagRun.stTask").Category);
        Assert.Contains(Node(analysis, "tagRun.stLog").Reasons, r => r.Contains("MODULE_COUNT: 10 → 12"));
    }

    [Fact]
    public void UnknownPastedText_IsReported()
    {
        var replacements = DeclarationReplacement.Parse("#define NEW_LIMIT 3\nthis is not c++", Sources, out var errors);

        var added = Assert.Single(replacements);
        Assert.Equal("#define NEW_LIMIT 새 선언 추가", added.Description);
        Assert.Contains(errors, e => e.Contains("this is not c++"));
    }

    [Fact]
    public void ConflictingChanges_AreRejectedBeforeParsing()
    {
        var replacement = DeclarationReplacement.Parse("enum eTask_ID { eTI_IDLE, eTI_EOT };", Sources, out _).Single();
        var analysis = new ChangeImpactAnalyzer(_ => throw new InvalidOperationException("parse must not run"))
            .Analyze(Sources, Targets, new HeaderChange[] { replacement, new EnumMemberRemoval("eTask_ID", "eTI_LOAD") });

        Assert.Contains(analysis.Errors, e => e.Contains("겹칩니다"));
    }

    [Fact]
    public void HugeResults_AreCappedAndMarked()
    {
        var analysis = new ChangeImpactAnalyzer { MaxResultNodes = 3 }
            .Analyze(Sources, Targets, new HeaderChange[] { new ConstantValueChange(HeaderSymbolKind.Define, "MODULE_COUNT", "10", "20") });

        Assert.True(analysis.Truncated);
        var root = analysis.Structs.Single(s => s.StructName == "tagRun").Root!;
        Assert.Equal(3, root.Children.Count);
        Assert.Contains(root.Reasons, r => r.Contains("생략"));
    }

    [Fact]
    public void MissingSymbols_AreRejected()
    {
        var analysis = new ChangeImpactAnalyzer(_ => throw new InvalidOperationException("parse must not run"))
            .Analyze(Sources, Targets, new HeaderChange[] { new ConstantValueChange(HeaderSymbolKind.Define, "NO_SUCH", "1", "2") });

        Assert.Equal("#define NO_SUCH 정의를 찾을 수 없습니다.", Assert.Single(analysis.Errors));
    }
}

public sealed class HeaderChangeApplierTests
{
    [Fact]
    public void EnumEdits_KeepCommentsAndCommas()
    {
        var source = new HeaderSource("e.h", """
            enum E {
                A = 1,   // first
                B,       /* second */
                C        // last
            };
            """);
        var applied = HeaderChangeApplier.Apply(new[] { source }, new HeaderChange[]
        {
            new EnumMemberRemoval("E", "B"),
            new EnumMemberAddition("E", "X", "7", "B"),
            new EnumMemberAddition("E", "Z", null, null),
            new EnumMemberValueChange("E", "A", "1", null),
            new EnumMemberValueChange("E", "C", null, "A + 10"),
        });

        Assert.Empty(applied.Errors);
        var text = applied.Sources[0].Content;
        Assert.Equal(new[] { "Z", "A", "X", "C" }, HeaderSourceScanner.Scan(text).Single().Enumerators.Select(e => e.Name));
        Assert.Equal(new string?[] { null, null, "7", "A + 10" }, HeaderSourceScanner.Scan(text).Single().Enumerators.Select(e => e.ValueExpression));
        Assert.Contains("// first", text);
    }

    [Fact]
    public void DefineValues_AreReplacedEverywhereIncludingContinuationLines()
    {
        var source = new HeaderSource("d.h", "#define A  (1 + \\\n   2)   // note\n#ifdef X\n#define A 5\n#endif\n#define F(x) (x)\n#define EMPTY\n");
        var applied = HeaderChangeApplier.Apply(new[] { source }, new HeaderChange[]
        {
            new ConstantValueChange(HeaderSymbolKind.Define, "A", "(1 + 2)", "9"),
            new ConstantValueChange(HeaderSymbolKind.Define, "EMPTY", string.Empty, "1"),
        });

        Assert.Empty(applied.Errors);
        Assert.Equal("#define A  9   // note\n#ifdef X\n#define A 9\n#endif\n#define F(x) (x)\n#define EMPTY 1\n", applied.Sources[0].Content);
    }

    [Fact]
    public void ConstRemoval_RemovesWholeStatement()
    {
        var source = new HeaderSource("c.h", "static const int MAX_A = 4;\nconst int B = 1, C = 2;\n");
        var applied = HeaderChangeApplier.Apply(new[] { source }, new HeaderChange[] { new ConstantRemoval(HeaderSymbolKind.Const, "MAX_A", "4") });
        Assert.Equal("\nconst int B = 1, C = 2;\n", applied.Sources[0].Content);

        var multi = HeaderChangeApplier.Apply(new[] { source }, new HeaderChange[] { new ConstantRemoval(HeaderSymbolKind.Const, "B", "1") });
        Assert.Contains(multi.Errors, e => e.Contains("한 문장"));
    }
}

public sealed class HeaderSourceScannerTests
{
    [Fact]
    public void Scan_FindsDeclarationsWithNamesAndValues()
    {
        var declarations = HeaderSourceScanner.Scan("""
            #define FUNC(x) ((x) * 2)
            #define VALUE (FUNC(2) + 1)   /* comment */
            const int A = 1, B = (A + 1);
            int const C = 3;
            typedef struct tagX { int a; struct tagInner { int b; } inner; } X, *PX;
            typedef char NameStr[MAX];
            typedef void (*Handler)(int);
            inline int f() { const int local = 5; return local; }
            namespace ns { constexpr long D = 4; }
            enum { ANON_A, ANON_B = 3 };
            """);

        Assert.Equal(new[] { "VALUE" }, declarations.Where(d => d.Kind == HeaderSymbolKind.Define).Select(d => d.PrimaryName));
        Assert.Equal("(FUNC(2) + 1)", declarations.Single(d => d.Kind == HeaderSymbolKind.Define).ValueExpression);
        Assert.Equal(new[] { "A", "B", "C", "D" }, declarations.Where(d => d.Kind == HeaderSymbolKind.Const).Select(d => d.PrimaryName));
        Assert.Equal("(A + 1)", declarations.Single(d => d.PrimaryName == "B").ValueExpression);
        var record = declarations.First(d => d.Kind == HeaderSymbolKind.Record);
        Assert.Equal("X", record.PrimaryName);
        Assert.Equal(new[] { "tagX", "X", "PX" }, record.Names);
        Assert.Contains(declarations, d => d.Kind == HeaderSymbolKind.Record && d.PrimaryName == "tagInner");
        Assert.Equal(new[] { "NameStr", "Handler" }, declarations.Where(d => d.Kind == HeaderSymbolKind.Typedef).Select(d => d.PrimaryName));
        var anonymous = declarations.Single(d => d.Kind == HeaderSymbolKind.Enum);
        Assert.Equal("(이름 없는 enum: ANON_A)", anonymous.Key);
        Assert.Equal(10, anonymous.Line);
    }

    [Fact]
    public void Catalog_ListsSymbolsWithEvaluatedValues()
    {
        var parse = new HeaderParserService().ParseSources(ChangeImpactAnalyzerTests.Sources);
        var catalog = HeaderSymbolCatalog.Build(ChangeImpactAnalyzerTests.Sources, parse.Database);

        Assert.Equal(new[] { "eTask_ID", "MAX_TMC", "MODULE_COUNT", "MAX_PATHS" }, catalog.Select(s => s.Name));
        Assert.Equal("(MODULE_COUNT * 2)  (= 20)", catalog.Single(s => s.Name == "MAX_TMC").Summary);
        Assert.Equal("12", catalog.Single(s => s.Name == "MAX_PATHS").Value);
        var task = catalog.Single(s => s.Name == "eTask_ID");
        Assert.Equal(new long?[] { 0, 1, 2, 3, 4, 5 }, task.Enumerators.Select(e => e.Value));
        Assert.True(task.Matches("eot"));
        Assert.Equal("_enumdef.h:7", task.Location);
        Assert.StartsWith("typedef struct tagTMCInfo", HeaderSymbolCatalog.FindDeclarationText(ChangeImpactAnalyzerTests.Sources, "tagTMCInfo"));
    }
}
