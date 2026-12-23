using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Downloader.ViewModels;

namespace Downloader.Views;

public partial class LoginWindow : Window
{
    public LoginWindow() => InitializeComponent();

    // 关闭窗口就放弃等待浏览器授权：停止监听，之后的回调不再生效
    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        (DataContext as LoginViewModel)?.CancelLoginCommand.Execute(null);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
