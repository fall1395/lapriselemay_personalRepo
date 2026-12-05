using System.ComponentModel;
using System.Windows;
using RatioSimulator.ViewModels;

namespace RatioSimulator;

public partial class MainWindow : Window
{
    private bool _allowClose;
    private bool _closingInProgress;

    public MainWindow()
    {
        InitializeComponent();

        // Auto-scroll log to bottom
        if (DataContext is MainViewModel vm)
        {
            vm.PropertyChanged += OnViewModelPropertyChanged;
        }

        DataContextChanged += (s, e) =>
        {
            if (e.OldValue is MainViewModel oldVm)
                oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            if (e.NewValue is MainViewModel newVm)
                newVm.PropertyChanged += OnViewModelPropertyChanged;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LogText))
        {
            Dispatcher.InvokeAsync(() =>
            {
                LogBox.ScrollToEnd();
            });
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_allowClose || e.Cancel) return;
        if (DataContext is not MainViewModel vm) return;

        // Keep the dispatcher alive until the engine has sent its final update.
        e.Cancel = true;
        if (_closingInProgress) return;
        _closingInProgress = true;
        IsEnabled = false;
        try
        {
            // An idle engine can dispose synchronously. Yield so the original
            // Close() call returns before attempting the second close.
            await System.Windows.Threading.Dispatcher.Yield();
            await vm.ShutdownAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error closing session: {ex}");
            vm.Dispose();
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.Dispose();
        }
        base.OnClosed(e);
    }
}
