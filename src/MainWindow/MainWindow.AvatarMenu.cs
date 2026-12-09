using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void InitializeAvatarMenu()
    {
        string label = _text.Get("accountMenu");
        AutomationProperties.SetName(GreetingAvatarButton, label);
        ToolTipService.SetToolTip(GreetingAvatarButton, label);
        GreetingSignInItem.Text = _text.Get("accountMenuSignIn");
        GreetingAccountItem.Text = _text.Get("accountMenuOpen");
        GreetingPersonalCenterItem.Text = _text.Get("accountMenuPersonalCenter");
        GreetingSignOutItem.Text = _text.Get("accountMenuSignOut");
        GreetingAvatarMenu.Opened += (_, _) => ApplyAvatarMenuGlass();
    }

    /// <summary>
    /// 菜单玻璃做不到换样式的程度：MenuFlyoutPresenterStyle 一换就不再走 generic.xaml
    /// 的默认模板，整块弹出层会塌成一个空边框。所以只在弹出层已经上树之后，
    /// 直接改它自己的背景与圆角，模板和条目布局都保持系统那一套。
    /// </summary>
    private void ApplyAvatarMenuGlass()
    {
        if (!LauncherGlass.Active || Root.XamlRoot is not { } xamlRoot)
            return;

        foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (popup.Child is not FrameworkElement host)
                continue;
            if (FindMenuFlyoutPresenter(host) is not { } presenter)
                continue;

            presenter.Background = Root.Resources["MenuGlassBrush"] as Brush;
            presenter.BorderBrush = LauncherGlass.EdgeStroke(_palette.IsDark);
            presenter.BorderThickness = new Thickness(1);
            presenter.CornerRadius = new CornerRadius(14);
            presenter.Padding = new Thickness(6);
        }
    }

    private static MenuFlyoutPresenter? FindMenuFlyoutPresenter(DependencyObject node)
    {
        if (node is MenuFlyoutPresenter found)
            return found;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            if (FindMenuFlyoutPresenter(VisualTreeHelper.GetChild(node, i)) is { } hit)
                return hit;
        }

        return null;
    }


    private void GreetingAvatarMenu_Opening(object? sender, object args)
    {
        bool signedIn = _account is not null;
        GreetingSignInItem.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        GreetingAccountItem.Visibility = GreetingPersonalCenterItem.Visibility = GreetingSignOutItem.Visibility =
            signedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GreetingSignInItem_Click(object sender, RoutedEventArgs args)
    {
        OpenAccountAfterAvatarMenu(startSignIn: true);
    }

    private void GreetingAccountItem_Click(object sender, RoutedEventArgs args)
    {
        OpenAccountAfterAvatarMenu(startSignIn: false);
    }

    private void OpenAccountAfterAvatarMenu(bool startSignIn)
    {
        GreetingAvatarMenu.Hide();
        // Let the menu return focus before the settings pane takes keyboard ownership.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || PreferencesPane.IsOpen)
                return;
            OpenAccountSettings(GreetingAvatarButton);
            if (startSignIn && _account is null && _signIn is null)
                AccountActionRequested(this, EventArgs.Empty);
        });
    }

    private async void GreetingPersonalCenterItem_Click(object sender, RoutedEventArgs args)
    {
        GreetingAvatarMenu.Hide();
        await OpenPersonalCenterAsync();
    }

    private void GreetingSignOutItem_Click(object sender, RoutedEventArgs args)
    {
        GreetingAvatarMenu.Hide();
        if (_account is not null && _signIn is null)
            AccountActionRequested(sender, EventArgs.Empty);
    }
}
