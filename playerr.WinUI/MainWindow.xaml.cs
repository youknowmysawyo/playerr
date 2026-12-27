using Microsoft.UI.Xaml;
using playerr.Library;

namespace playerr.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly LibraryItemData _viewModel = new(
        title: "playerr",
        subtitle: "WinUI 3 · Core подключён",
        isActive: false);

    public MainWindow()
    {
        InitializeComponent();

        // WinUI использует Core-модель напрямую.
        // WPF-адаптер LibraryItem в этом проекте не подключается.
        RootGrid.DataContext = _viewModel;
    }
}
