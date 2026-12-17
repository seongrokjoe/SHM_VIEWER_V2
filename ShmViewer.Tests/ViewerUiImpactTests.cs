using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ShmViewer.Core.Impact;
using ShmViewer.ViewModels;
using ShmViewer.Views;
using Xunit;

namespace ShmViewer.Tests;

public sealed partial class ViewerUiTests
{
    private sealed class ImpactStore : IImpactSettingsStore
    {
        public ImpactSettings Load() => new(false, new(), new());
        public void Save(ImpactSettings settings) { }
    }

    private static string ImpactUiHeader()
    {
        var members = Enumerable.Range(0, 40).Select(i => i == 20
            ? "BIG_LONG = (" + string.Join(" + ", Enumerable.Range(0, 17).Select(n => $"BIG_{n}")) + ")"
            : $"BIG_{i}");
        return $$"""
            #define LEAF_COUNT 4
            enum eBig { {{string.Join(", ", members)}}, BIG_END };
            struct tagLeaf { int a; int arr[LEAF_COUNT]; short b; };
            struct tagMid { int head; tagLeaf leaves[3]; int tail; };
            struct tagRoot { int ver; tagMid mids[2]; int end; };
            """;
    }

    private static async Task Idle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static T Cell<T>(DataGrid grid, object item, int displayIndex) where T : DependencyObject
    {
        grid.ScrollIntoView(item); grid.UpdateLayout();
        var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(item);
        var cell = AllVisuals<DataGridCell>(row).Single(c => c.Column.DisplayIndex == displayIndex);
        return cell as T ?? AllVisuals<T>(cell).First();
    }

    [Fact]
    public Task ImpactTreeArrowsExpandAndEnumGridKeepsScrollAndSearches() => RunSta(async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "ShmViewer.Tests", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var header = Path.Combine(directory, "tree.h"); File.WriteAllText(header, ImpactUiHeader());
        var impact = new ImpactViewModel(new ImpactStore(), _ => true) { ShowSctcNotice = () => { } };
        using var vm = new MainViewModel(new MemoryStore(), _ => true, impact: impact);
        var window = new MainWindow(vm) { Width = 1440, Height = 900, Left = -12000, Top = -12000, ShowActivated = false };
        try
        {
            window.Show(); ((TabControl)window.FindName("WorkspaceTabs")).SelectedIndex = 2;
            impact.AddHeaderFiles(new[] { header }); await impact.Initialization; await impact.ReferenceCheck;
            impact.NewTargetName = "tagRoot"; impact.AddTargetCommand.Execute(null);
            var view = Find<ImpactView>(window)!;

            // ── enum 표: 셀을 눌러도 가로 스크롤 위치를 바꾸지 않는다 ──
            impact.SelectedSymbol = impact.Symbols.Single(s => s.Name == "eBig");
            await Idle();
            var enumGrid = (DataGrid)view.FindName("EnumGrid");
            var viewer = Find<ScrollViewer>(enumGrid)!;
            Assert.True(viewer.ExtentWidth > viewer.ViewportWidth + 100, $"extent {viewer.ExtentWidth} viewport {viewer.ViewportWidth}");
            var frozen = enumGrid.Columns.Take(enumGrid.FrozenColumnCount).Sum(c => c.ActualWidth);
            var shortRow = impact.EnumeratorRows.Single(r => r.Name == "BIG_3");
            var longRow = impact.EnumeratorRows.Single(r => r.Name == "BIG_LONG");

            // 처음 위치에서 긴 식 칸을 눌러도 식 앞부분이 고정 열 밑으로 숨지 않는다. (전에는 고정 열 폭만큼 밀렸다)
            foreach (var item in new[] { shortRow, longRow })
            {
                Cell<DataGridCell>(enumGrid, item, 2).BringIntoView(); await Idle();
                Assert.Equal(0, viewer.HorizontalOffset);
            }
            // 식을 보려고 옮긴 위치도 다른 줄을 눌러 바뀌지 않는다. (고정 열과 일부만 보이는 칸 모두)
            viewer.ScrollToHorizontalOffset(150); await Idle();
            foreach (var column in new[] { 1, 2 })
            {
                Cell<DataGridCell>(enumGrid, shortRow, column).BringIntoView(); await Idle();
                Assert.Equal(150, viewer.HorizontalOffset);
            }
            // 전혀 보이지 않는 칸(키보드로 옮긴 경우)은 보이게 하되 고정 열 밑으로 들어가지 않게 한다.
            viewer.ScrollToHorizontalOffset(0); await Idle();
            Cell<TextBox>(enumGrid, shortRow, 4).BringIntoView(); await Idle();
            var newValueLeft = enumGrid.Columns.Take(4).Sum(c => c.ActualWidth);
            Assert.True(viewer.HorizontalOffset > 0);
            Assert.True(newValueLeft >= viewer.HorizontalOffset + frozen - 0.5);
            Assert.True(newValueLeft + enumGrid.Columns[4].ActualWidth <= viewer.HorizontalOffset + viewer.ViewportWidth + 0.5);

            // ── enum 표 검색 ──
            var widths = enumGrid.Columns.Select(c => c.ActualWidth).ToList();
            var search = (TextBox)view.FindName("EnumSearchBox");
            search.Text = "big_1";
            await Idle();
            Assert.Equal("big_1", impact.EnumMemberSearch);
            Assert.Equal(new[] { "BIG_1", "BIG_10", "BIG_11", "BIG_12", "BIG_13", "BIG_14", "BIG_15", "BIG_16", "BIG_17", "BIG_18", "BIG_19", "BIG_LONG" },
                enumGrid.Items.Cast<EnumeratorRowViewModel>().Select(r => r.Name));
            Assert.Equal(widths, enumGrid.Columns.Select(c => c.ActualWidth)); // 열 너비는 전체 멤버 기준 그대로
            search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(search), 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
            await Idle();
            Assert.Equal(string.Empty, search.Text);
            Assert.Equal(41, enumGrid.Items.Count);
            Render(window, "impact-enum-search.png");

            // ── 구조체 영향: 화살표를 누르면 바로 접히고 펼쳐진다 ──
            impact.SelectedSymbol = impact.Symbols.Single(s => s.Name == "LEAF_COUNT");
            impact.NewValue = "6"; impact.AddValueChangeCommand.Execute(null);
            await impact.ReferenceCheck;
            await impact.AnalyzeCommand.ExecuteAsync(null);
            await Idle();
            var impactGrid = (DataGrid)view.FindName("ImpactGrid");
            var mids = impact.Rows.Single(r => r.Node?.Path == "tagRoot.mids");
            Assert.True(mids.IsExpanded);
            var expandedCount = impact.Rows.Count;

            ToggleButton Arrow(ImpactRowViewModel row)
            {
                impactGrid.ScrollIntoView(row); impactGrid.UpdateLayout();
                return AllVisuals<ToggleButton>((DataGridRow)impactGrid.ItemContainerGenerator.ContainerFromItem(row)).Single();
            }
            ((IToggleProvider)new ToggleButtonAutomationPeer(Arrow(mids))).Toggle(); await Idle();
            Assert.False(mids.IsExpanded);
            Assert.DoesNotContain(impact.Rows, r => r.Node?.Path.StartsWith("tagRoot.mids[].") == true);
            Assert.True(impact.Rows.Count < expandedCount);
            Assert.Equal(impact.Rows.Count, impactGrid.Items.Count);

            ((IToggleProvider)new ToggleButtonAutomationPeer(Arrow(mids))).Toggle(); await Idle();
            Assert.True(mids.IsExpanded);
            Assert.Equal(expandedCount, impact.Rows.Count);
            Assert.Equal(true, Arrow(mids).IsChecked);

            // 모두 접기 뒤에도 화살표 상태가 줄 상태와 같고, 화살표로 다시 펼칠 수 있다.
            impact.CollapseAllCommand.Execute(null); await Idle();
            Assert.Equal(false, Arrow(mids).IsChecked);
            ((IToggleProvider)new ToggleButtonAutomationPeer(Arrow(mids))).Toggle(); await Idle();
            Assert.True(mids.IsExpanded);
            Assert.Contains(impact.Rows, r => r.Node?.Path == "tagRoot.mids[].leaves");
            Render(window, "impact-tree-toggle.png");
        }
        finally { window.Close(); Directory.Delete(directory, true); }
    });
}
