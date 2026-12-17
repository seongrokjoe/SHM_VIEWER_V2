using System.IO;
using ShmViewer.Core;
using ShmViewer.ViewModels;
using Xunit;

namespace ShmViewer.Tests;

public sealed class PresetTests
{
    private sealed class MemoryStore : IRealTimeSettingsStore
    {
        public RealTimeSettings State { get; set; } = new(false, new(), new());
        public RealTimeSettings Load() => State;
        public void Save(RealTimeSettings settings) => State = settings;
    }
    private static string CommonHeaderDirectory => SctcPreset.Load().HeaderGroups.Single(g => g.Files.Contains("_Recipe.h")).Directory;
    [Fact]
    public async Task PresetCreatesAllStoppedTabsAtOneSecondAndRetainsMissingHeaders()
    {
        var store = new MemoryStore();
        using var vm = new MainViewModel(store, _ => true);
        var notices = 0; vm.ShowSctcNotice = () => notices++;
        Assert.True(vm.SetDefaultPreset(true)); await vm.Initialization;
        Assert.True(vm.SetDefaultPreset(true)); Assert.Equal(1, notices);
        Assert.Equal(8, vm.HeaderFiles.Count); Assert.Equal(3, vm.HeaderGroups.Count());
        Assert.Equal(5, vm.Tabs.Count);
        Assert.All(vm.Tabs, t => { Assert.Equal(RefreshMode.Ms1000, t.RefreshMode); Assert.False(t.IsRunning); });
        Assert.All(vm.HeaderFiles, f => Assert.Contains("SCTCApplication", f.Path));
        // tagDynCfg가 쓰는 struct·enum이 들어 있는 PMC 헤더. SCTC 헤더가 include하는 순서대로 맨 앞에 둔다.
        var pmc = vm.HeaderFiles[0];
        Assert.Equal("PMCRecipeStruct.h", pmc.Name);
        Assert.Equal(@"D:\K12_SCTC\SCTCApplication\lib\external\CleanLib\app\pmc\include\PMCRecipeStruct.h", pmc.Path);
        Assert.Contains(pmc.Path, store.State.Headers);
        var recipe = Assert.Single(vm.HeaderFiles, f => f.Name == "_Recipe.h");
        Assert.Equal(Path.Combine(CommonHeaderDirectory, "_Recipe.h"), recipe.Path);
        Assert.Contains(recipe.Path, store.State.Headers);
        var initial = Assert.Single(vm.HeaderFiles, f => f.Name == "k12initial.h");
        var enumHeader = Assert.Single(vm.HeaderFiles, f => f.Name == "_enumdef.h");
        Assert.Equal(Path.Combine(enumHeader.Directory, "k12initial.h"), initial.Path);
        Assert.Contains(initial.Path, store.State.Headers);
        Assert.Equal("tagRun", vm.Tabs[0].StructName);
        Assert.DoesNotContain(vm.Tabs, t => t.ShmName == "OBJECT_INFO_MEMORY");
        Assert.True(store.State.UseDefaultSctcClean);
    }
    [Fact]
    public void PresetHeaderOrder_ResolvesDynCfgTypesFromPmcHeader()
    {
        // SCTC 헤더는 PMCRecipeStruct.h를 include해서 그 typedef·struct·enum을 쓴다. 합친 헤더에서는 include를 찾지 못하므로
        // 프리셋 순서대로 PMC 헤더가 먼저 나와야 typedef 별칭(RecipeName)까지 제대로 풀린다.
        var directory = Path.Combine(Path.GetTempPath(), "ShmViewer.Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var contents = new Dictionary<string, string>
            {
                ["PMCRecipeStruct.h"] = """
                    #pragma once
                    #include "PMCDefine.h"
                    #define PMC_RECIPE_MAX 4
                    typedef char PMC_NAME[32];
                    typedef enum _ePmcMode { PM_A, PM_B } ePmcMode;
                    typedef struct _PMCStep { int id; double t; } PMCStep;
                    typedef struct _PMCRecipe { PMC_NAME name; PMCStep steps[8]; ePmcMode mode; } PMCRecipe;
                    """,
                ["_StcCfg.h"] = """
                    #include "../../external/CleanLib/app/pmc/include/PMCRecipeStruct.h"
                    typedef PMC_NAME RecipeName;
                    struct tagDynCfg { int ver; PMCRecipe recipes[PMC_RECIPE_MAX]; ePmcMode mode; RecipeName last; int after; };
                    """
            };
            var order = SctcPreset.Load().HeaderGroups.SelectMany(g => g.Files).Where(contents.ContainsKey).ToList();
            Assert.Equal(new[] { "PMCRecipeStruct.h", "_StcCfg.h" }, order);
            foreach (var (name, text) in contents) File.WriteAllText(Path.Combine(directory, name), text);

            var result = new ShmViewer.Core.Parser.HeaderParserService().Parse(order.Select(name => Path.Combine(directory, name)));
            Assert.Empty(result.UnresolvedTypes);
            var dynCfg = result.Database.ResolveType("tagDynCfg")!;
            Assert.Equal(new[] { 0, 8, 680, 684, 716 }, dynCfg.Members.Select(m => m.Offset));
            Assert.Equal(720, dynCfg.TotalSize);
        }
        finally { Directory.Delete(directory, true); }
    }
    [Fact]
    public async Task CancelPreservesEverything_ConfirmOnlyResetsRealTime()
    {
        var approve = true;
        var store = new MemoryStore(); using var vm = new MainViewModel(store, _ => approve);
        vm.ShowSctcNotice = () => { };
        vm.SetDefaultPreset(true); await vm.Initialization;
        var dat = vm.DatDiff; dat.Left.StructName = "MyStruct";
        var tab = vm.Tabs[0]; approve = false;
        Assert.False(vm.SetDefaultPreset(false)); Assert.Same(tab, vm.Tabs[0]); Assert.True(vm.UseDefaultSctcClean);
        approve = true; Assert.True(vm.SetDefaultPreset(false));
        Assert.Empty(vm.Tabs); Assert.Empty(vm.HeaderFiles); Assert.False(store.State.UseDefaultSctcClean);
        Assert.Same(dat, vm.DatDiff); Assert.Equal("MyStruct", dat.Left.StructName);
        Assert.Empty(store.State.Tabs); Assert.Empty(store.State.Headers);
    }
    [Fact]
    public async Task RestorationRetainsUnresolvedTabsAndSavesChangedRefresh()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.h");
        var store = new MemoryStore { State = new(false, new() { missing }, new() { new("MEMORY", "MissingStruct", "Ms1000") }) };
        using var vm = new MainViewModel(store, _ => true); await vm.Initialization;
        Assert.False(Assert.Single(vm.HeaderFiles).IsAvailable);
        var tab = Assert.Single(vm.Tabs); Assert.False(tab.CanRun); Assert.False(tab.IsRunning);
        tab.RefreshMode = RefreshMode.Ms5000;
        Assert.Equal("Ms5000", store.State.Tabs.Single().RefreshMode);
        Assert.Equal(missing, store.State.Headers.Single());
    }
    [Fact]
    public async Task RestartAfterSctcStartsUncheckedAndEmptyAndClearsSavedState()
    {
        var obsolete = Path.Combine(CommonHeaderDirectory, "jobinfo.h");
        var custom = Path.Combine(Path.GetTempPath(), "custom", "jobinfo.h");
        var store = new MemoryStore { State = new(true, new() { obsolete, custom }, new()
        {
            new("OBJECT_INFO_MEMORY", "STJOBINFO", "Ms1000"), new("CUSTOM", "STJOBINFO", "Ms1000")
        }) };
        using var vm = new MainViewModel(store, _ => true); await vm.Initialization;
        Assert.False(vm.UseDefaultSctcClean); Assert.Empty(vm.HeaderFiles); Assert.Empty(vm.Tabs);
        Assert.False(store.State.UseDefaultSctcClean); Assert.Empty(store.State.Headers); Assert.Empty(store.State.Tabs);
    }
    [Fact]
    public void DatPresetsAreIndependentAndManualChangesClearOnlyThatSide()
    {
        using var vm = new DatDiffViewModel(_ => true);
        var notices = 0;
        vm.Left.ShowSctcNotice = vm.Right.ShowSctcNotice = () => notices++;
        Assert.True(vm.IsRunData); Assert.False(vm.Left.UseSctcPath); Assert.False(vm.Right.UseSctcPath);
        vm.Left.Pack = "2"; vm.Right.StructName = "Custom";
        vm.Left.UseSctcPath = true;
        Assert.Equal("tagRun", vm.Left.StructName); Assert.Equal("2", vm.Left.Pack);
        Assert.Equal(new[] { "_enumdef.h", "_Run.h" }, vm.Left.Headers.Select(h => h.Name));
        Assert.EndsWith("MEM_RUNDATA.DAT", vm.Left.DatPath);
        vm.IsInitData = true;
        Assert.Equal("tagUnitInitial", vm.Left.StructName); Assert.Equal("Custom", vm.Right.StructName);
        Assert.Equal(new[] { "_enumdef.h", "k12initial.h" }, vm.Left.Headers.Select(h => h.Name));
        Assert.Equal(Path.Combine(vm.Left.Headers[0].Directory, "k12initial.h"), vm.Left.Headers[1].Path);
        Assert.EndsWith("INIT_UNIT.DAT", vm.Left.DatPath);
        vm.Right.UseSctcPath = true;
        Assert.Equal(vm.Left.Headers.Select(h => h.Path), vm.Right.Headers.Select(h => h.Path));
        vm.Left.DatPath = "custom.dat";
        Assert.False(vm.Left.UseSctcPath); Assert.True(vm.Right.UseSctcPath);
        vm.IsRunData = true;
        Assert.Equal("custom.dat", vm.Left.DatPath); Assert.Equal("tagRun", vm.Right.StructName);
        vm.Right.UseSctcPath = false; Assert.Equal("tagRun", vm.Right.StructName);
        Assert.Equal(2, notices);
        vm.Right.UseSctcPath = true; vm.Right.UseSctcPath = true;
        Assert.Equal(3, notices);
    }
    [Fact]
    public void PresetConfirmationCanCancelWithoutChangingInputsAndMissingPathIsReported()
    {
        var calls = 0;
        var input = new DatInputViewModel("버전1", () => { calls++; return false; }, () => SctcDataKind.Run);
        var notices = 0; input.ShowSctcNotice = () => notices++;
        input.UseSctcPath = true;
        Assert.False(input.UseSctcPath); Assert.Empty(input.Headers); Assert.Equal(1, calls);
        Assert.Equal(0, notices);
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.h");
        var custom = new DatInputViewModel("버전1", () => true, () => SctcDataKind.Run);
        custom.AddFiles(new[] { missing }); custom.StructName = "Root"; custom.DatPath = "missing.dat";
        Assert.Contains(missing, Assert.Throws<InvalidDataException>(() => custom.Capture()).Message);
    }
    [Fact]
    public void LegacySettingsMigrateWithoutDroppingMissingEntries()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ShmViewer.Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "header_paths.json"), "[\"missing.h\"]");
            File.WriteAllText(Path.Combine(directory, "shm_tabs.json"), "[{\"ShmName\":\"A\",\"StructName\":\"B\",\"RefreshMode\":\"Ms1000\"}]");
            var store = new RealTimeSettingsStorage(directory);
            var state = store.Load(); Assert.Equal("missing.h", Assert.Single(state.Headers)); Assert.Single(state.Tabs);
            store.Save(new(true, new(), new()));
            var restored = store.Load(); Assert.True(restored.UseDefaultSctcClean); Assert.Empty(restored.Headers); Assert.Empty(restored.Tabs);
        }
        finally { Directory.Delete(directory, true); }
    }
}
