using ShmViewer.ViewModels;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ShmViewer.Views;

public partial class ImpactView : UserControl
{
    private const double MaxNameColumnWidth = 170;
    private bool _fitPending;

    public ImpactView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ImpactViewModel old) old.EnumeratorRows.CollectionChanged -= OnEnumeratorRowsChanged;
            if (e.NewValue is ImpactViewModel now) now.EnumeratorRows.CollectionChanged += OnEnumeratorRowsChanged;
        };
    }

    private ImpactViewModel? ViewModel => DataContext as ImpactViewModel;

    // ─── enum 편집 표 열 너비 ───
    // 가상화된 표는 화면에 그린 줄만 재서 열 너비를 정하므로, 아래쪽의 긴 식이 잘리고 가로 스크롤도 생기지 않는다.
    // enum을 고를 때 전체 멤버의 이름·식 길이를 재서 너비를 맞춘다. (표보다 넓으면 가로 스크롤)
    // 멤버 검색으로 줄이 줄어도 전체 멤버 기준이라 열 너비가 바뀌지 않는다.

    private void OnEnumeratorRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_fitPending) return;
        _fitPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { _fitPending = false; FitEnumColumns(); }));
    }

    private void FitEnumColumns()
    {
        if (ViewModel is not { } vm || vm.AllEnumeratorRows.Count == 0) return;
        var typeface = new Typeface(EnumGrid.FontFamily, EnumGrid.FontStyle, EnumGrid.FontWeight, EnumGrid.FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double Widest(IEnumerable<string> texts) => texts.Where(t => t.Length > 0)
            .Select(t => new FormattedText(t, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, EnumGrid.FontSize, Brushes.White, pixelsPerDip).WidthIncludingTrailingWhitespace)
            .DefaultIfEmpty(0).Max();

        EnumNameColumn.Width = new DataGridLength(Math.Clamp(Widest(vm.AllEnumeratorRows.Select(r => r.Name)) + 16, 110, MaxNameColumnWidth));
        EnumExpressionColumn.Width = new DataGridLength(Math.Max(80, Widest(vm.AllEnumeratorRows.Select(r => r.Expression)) + 20));
        FitNewValueColumn();
    }

    // ─── enum 편집 표 가로 스크롤 위치 ───
    // 셀을 누르면(포커스) DataGrid가 그 셀 전체가 보이도록 가로 스크롤을 옮기는데, 고정 열(삭제·이름)을 계산에 넣지 않는다.
    // 그래서 긴 '명시 값' 셀을 누르면 식 앞부분이 고정 열 밑으로 숨고, 다른 줄을 눌러도 보던 가로 위치가 바뀐다.
    // 셀이 조금이라도 보이면 가로 위치는 그대로 두고 세로로만 맞춘다.
    // 전혀 보이지 않는 셀(키보드로 옮긴 경우)만 고정 열 오른쪽에 보이도록 옮긴다.

    private ScrollViewer? _enumScrollViewer;

    private void EnumCell_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (sender is not DataGridCell { Column: { } column } cell) return;
        _enumScrollViewer ??= FindDescendant<ScrollViewer>(EnumGrid);
        if (_enumScrollViewer is not { } viewer) return;
        e.Handled = true;

        var frozenCount = EnumGrid.FrozenColumnCount;
        if (column.DisplayIndex >= frozenCount)
        {
            var ordered = EnumGrid.Columns.OrderBy(c => c.DisplayIndex).ToList();
            var frozen = ordered.Take(frozenCount).Sum(c => c.ActualWidth);
            var left = ordered.TakeWhile(c => c != column).Sum(c => c.ActualWidth);
            var right = left + column.ActualWidth;
            var visibleLeft = viewer.HorizontalOffset + frozen;
            var visibleRight = viewer.HorizontalOffset + viewer.ViewportWidth;
            if (right <= visibleLeft) viewer.ScrollToHorizontalOffset(left - frozen);
            else if (left >= visibleRight)
                viewer.ScrollToHorizontalOffset(right - left <= viewer.ViewportWidth - frozen ? right - viewer.ViewportWidth : left - frozen);
        }
        // 줄은 가로 스크롤 폭 전체를 차지하므로 줄을 보이게 하면 세로로만 움직인다.
        DataGridRow.GetRowContainingElement(cell)?.BringIntoView();
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void EnumSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ViewModel is not { HasEnumMemberSearch: true } vm) return;
        vm.ClearEnumMemberSearchCommand.Execute(null);
        e.Handled = true;
    }

    // '새 값' 열은 남는 폭을 채운다. 앞 열이 표보다 넓으면 최소 폭으로 두고 가로 스크롤한다.
    // (* 너비 열을 쓰면 DataGrid가 다른 열을 줄여 화면에 맞추므로 가로 스크롤이 생기지 않는다)
    private const double MinNewValueWidth = 140;
    private const double GridChrome = 22; // 세로 스크롤바 + 테두리

    private void FitNewValueColumn()
    {
        if (EnumGrid.ActualWidth <= 0) return;
        var others = EnumGrid.Columns.Where(c => c != EnumNewValueColumn).Sum(c => c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth);
        EnumNewValueColumn.Width = new DataGridLength(Math.Max(MinNewValueWidth, EnumGrid.ActualWidth - others - GridChrome));
    }

    private void EnumGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) FitNewValueColumn();
    }

    private void UseSctc_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not CheckBox checkbox) return;
        vm.SetUseSctc(checkbox.IsChecked == true);
        checkbox.SetCurrentValue(ToggleButton.IsCheckedProperty, vm.UseSctc);
    }

    private void RemoveSelectedHeaders_Click(object sender, RoutedEventArgs e)
        => ViewModel?.RemoveHeaderFiles(HeaderList.SelectedItems.OfType<HeaderFileEntry>().ToArray());

    private void Headers_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || ViewModel is not { CanEditInputs: true } vm) return;
        vm.RemoveHeaderFiles(HeaderList.SelectedItems.OfType<HeaderFileEntry>().ToArray());
        e.Handled = true;
    }

    private void TargetBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ViewModel?.AddTargetCommand.Execute(null);
        e.Handled = true;
    }

    private void NewValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ViewModel?.AddValueChangeCommand.Execute(null);
        e.Handled = true;
    }

    private void LookupBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ViewModel?.LoadDeclarationCommand.Execute(null);
        e.Handled = true;
    }

    // enum 표의 '새 값'은 Enter로 바로 반영한다.
    private void EnumValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    // '삭제한 항목을 아직 쓰는 곳'의 식 입력칸은 Enter로 바로 적용한다.
    private void ReferenceEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not FrameworkElement { DataContext: ReferenceWarningViewModel item }) return;
        item.ApplyCommand.Execute(null);
        e.Handled = true;
    }

    // 결과 표: → 펼치기, ← 접기 (접힌 줄이면 부모로 이동)
    private void ImpactGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ImpactGrid.SelectedItem is not ImpactRowViewModel row || ViewModel is not { } vm) return;
        if (e.Key == Key.Right && row.HasChildren && !row.IsExpanded) { row.IsExpanded = true; e.Handled = true; }
        else if (e.Key == Key.Left)
        {
            if (row.HasChildren && row.IsExpanded) row.IsExpanded = false;
            else
            {
                var index = vm.Rows.IndexOf(row);
                for (var i = index - 1; i >= 0; i--)
                    if (vm.Rows[i].Depth < row.Depth) { ImpactGrid.SelectedItem = vm.Rows[i]; ImpactGrid.ScrollIntoView(vm.Rows[i]); break; }
            }
            e.Handled = true;
        }
    }

    public void AddDroppedHeaders(IEnumerable<string> paths) => ViewModel?.AddHeaderFiles(paths);
}
