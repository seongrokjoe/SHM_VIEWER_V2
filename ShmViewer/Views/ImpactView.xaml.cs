using ShmViewer.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ShmViewer.Views;

public partial class ImpactView : UserControl
{
    public ImpactView() => InitializeComponent();

    private ImpactViewModel? ViewModel => DataContext as ImpactViewModel;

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
