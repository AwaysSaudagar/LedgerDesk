using System.Windows;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Desktop.Views;

/// <summary>
/// Minimal WPF shell view. Contains zero business or persistence logic.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = Guard.NotNull(viewModel);
        InitializeComponent();
        DataContext = _viewModel;
        Loaded += OnLoadedAsync;
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshStatusCommand.ExecuteAsync(null).ConfigureAwait(true);
    }
}

