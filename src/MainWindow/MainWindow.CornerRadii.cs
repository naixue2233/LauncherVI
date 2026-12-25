using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>Win11 设计稿里的控制圆角（WinUI 主题资源 ControlCornerRadius）。</summary>
    private const double ControlDesignCornerRadius = 6;

    /// <summary>Win11 设计稿里的浮层圆角（WinUI 主题资源 OverlayCornerRadius）。</summary>
    private const double OverlayDesignCornerRadius = 10;

    // 下面几处圆角由代码显式设置，XAML 属性值又和它对不上，所以设计原值只能写在这里。
    private const double SettingsButtonDesignCornerRadius = 7;
    private const double PrimaryActionDesignCornerRadius = 14;
    private const double ParamsButtonDesignCornerRadius = 11;
    private const double RepositoryPickerDesignCornerRadius = 12;
    private const double VersionBadgeDesignCornerRadius = 4;

    private int _cornerRadiiSynced;
    private readonly HashSet<FrameworkElement> _pendingCornerSync = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 窗口风格的总出口：资源级 + 代码级 + 元素级一次改完。
    /// <para>
    /// 三层不能合并：主题资源管得住走资源的原生控件（Button/TextBox/ComboBox/ContentDialog
    /// 和原生弹出层的描边），管不住 XAML 里写死的 CornerRadius 和代码 new 出来的卡片，
    /// 所以还要按可视树补一遍。原值登记与还原的规则在 <see cref="LauncherCornerStyle"/>，
    /// 各面板自己创建控件时也调那里，免得两套逻辑各记各的。
    /// </para>
    /// </summary>
    private void ApplyCornerRadii(bool rounded)
    {
        // ① 资源级：写进 Application.Resources 才不会随 RequestedTheme 重解析而丢。
        var resources = Application.Current.Resources;
        resources["ControlCornerRadius"] = new CornerRadius(rounded ? ControlDesignCornerRadius : 0);
        resources["OverlayCornerRadius"] = new CornerRadius(rounded ? OverlayDesignCornerRadius : 0);

        // ② 代码里显式设过的圆角：原值用常量登记，不去读控件当时的值（那一刻可能已经被折成 0）。
        ApplyDesignCornerRadius(SettingsButton, Control.CornerRadiusProperty,
            SettingsButtonDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(LaunchButton, Control.CornerRadiusProperty,
            PrimaryActionDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(ForceStopButton, Control.CornerRadiusProperty,
            PrimaryActionDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(ParamsButton, Control.CornerRadiusProperty,
            ParamsButtonDesignCornerRadius, rounded);
        // 仓库选择器自身没有可见外形，7 是它原来跟着 _spatialControls 拿到的值。
        ApplyDesignCornerRadius(RepositoryPicker, Control.CornerRadiusProperty,
            SettingsButtonDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(RepositoryPicker.FocusTargetButton, Control.CornerRadiusProperty,
            RepositoryPickerDesignCornerRadius, rounded);
        ApplyDesignCornerRadius(VersionBadge, Border.CornerRadiusProperty,
            VersionBadgeDesignCornerRadius, rounded);
        // 面板自己管内部元素（行、搜索框、下拉），原来写死 true，现在跟着窗口风格走。
        RepositoryPickerPanel.ApplyCornerStyle(rounded);

        // ③ 元素级：把 XAML 里写死的角也拉平。头像按钮由 SizeChanged 登记当前尺寸对应的圆角。
        _cornerRadiiSynced = 0;
        SyncCornerRadii(Root, rounded);
        SyncOpenPopupCornerRadii(rounded);

        // ④ 焦点霜化层是按钮圆角的镜像，放在最后按按钮的最终值再对一遍。
        _mainFocusFrost.SyncAllCornerRadii();

        // ⑤ 直角档还要把右下角那组按钮的盒子对齐：圆角会把 48×48 的设置按钮「缩」进去，
        //    直角之后它和 74 高的启动 / 画面参数按钮上下错开、左右间距也不等了。
        ApplySquareDockAlignment(rounded);

        LauncherLog.Write("appearance", rounded
            ? $"窗口风格：Win11（圆角）· 同步 {_cornerRadiiSynced} 个圆角元素{CornerRadiusProbe()}"
            : $"窗口风格：Win10（全部直角）· 同步 {_cornerRadiiSynced} 个圆角元素{CornerRadiusProbe()}");
    }

    /// <summary>记下设计原值再按当前档位落值（实现见 <see cref="LauncherCornerStyle"/>）。</summary>
    private void ApplyDesignCornerRadius(DependencyObject element, DependencyProperty property, double design,
        bool rounded) =>
        LauncherCornerStyle.Apply(element, property, new CornerRadius(design), rounded);

    /// <summary>
    /// 右下角「设置 / 启动 / 画面参数」那一行在直角档的对齐。
    /// <para>
    /// 圆角档的视觉是对的，不能动：设置按钮是 48×48 居中悬在 74 高的行里，
    /// 圆角让它的四个角缩进去，和旁边的启动按钮看起来是一组。改成直角后这层「错觉」没了，
    /// 露出它上下各差 13、左侧 14 而右侧 8 的真实盒子 —— 所以直角档把它撑满自己的单元格
    /// （宽 60 / 高 74），四个按钮于是共用同一条顶边、底边，列与列之间统一成 8px 间距。
    /// </para>
    /// </summary>
    private void ApplySquareDockAlignment(bool rounded)
    {
        if (rounded)
        {
            SettingsButton.Width = 48;
            SettingsButton.Height = 48;
            SettingsButton.HorizontalAlignment = HorizontalAlignment.Center;
            SettingsButton.VerticalAlignment = VerticalAlignment.Center;
            return;
        }

        // 交给单元格决定尺寸：XAML 里的 Width/Height 是本地值，必须清掉才拉伸得开。
        SettingsButton.ClearValue(FrameworkElement.WidthProperty);
        SettingsButton.ClearValue(FrameworkElement.HeightProperty);
        SettingsButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        SettingsButton.VerticalAlignment = VerticalAlignment.Stretch;
    }

    /// <summary>
    /// 落在日志里的实测值：没有截图能力时，这三个数就是「圆角真的改了」的唯一凭据。
    /// 设置按钮 / 仓库选择器主按钮 / 标题栏版本角标分别代表代码设的、面板设的和 Border 上的三种来源。
    /// </summary>
    private string CornerRadiusProbe() =>
        $"（设置按钮 {SettingsButton.CornerRadius.TopLeft:0} · 仓库按钮 " +
        $"{RepositoryPicker.FocusTargetButton.CornerRadius.TopLeft:0} · " +
        $"版本角标 {VersionBadge.CornerRadius.TopLeft:0}）";

    /// <summary>按档位扫一棵可视子树；返回值累加进本次同步计数（写日志用）。</summary>
    private void SyncCornerRadii(DependencyObject? root, bool rounded) =>
        _cornerRadiiSynced += LauncherCornerStyle.Sweep(root, rounded);

    /// <summary>
    /// 弹出层（MenuFlyout / ComboBox 下拉）挂在独立的可视树上，主树遍历够不着，
    /// 这里按 XamlRoot 把当前打开的那些补一遍。还没打开的只能等它打开时再补。
    /// </summary>
    private void SyncOpenPopupCornerRadii(bool rounded)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return;

        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            if (popup.Child is { } child)
            {
                SmoothVisualEdges(child);
                SyncCornerRadii(child, rounded);
            }
    }

    // Popups have separate visual roots. Set the inherited edge mode once per root,
    // without promoting every card and list row to an independent visual.
    private static void SmoothVisualEdges(UIElement root)
    {
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).BorderMode =
            Microsoft.UI.Composition.CompositionBorderMode.Soft;
    }

    /// <summary>
    /// 给外壳之外的时机用（Root.Loaded、设置页打开、浮层弹出、下拉展开）：按当前档位再补一遍。
    /// 模板要到这些时机才实例化，构造期那一遍看不到它们。
    /// </summary>
    internal void SyncCornerRadii(DependencyObject? subtree) => SyncCornerRadii(subtree, LauncherCornerStyle.Rounded);

    /// <summary>
    /// 面板刚展开时它的视觉子树还没建起来（UserControl 的模板要等第一次布局），
    /// 所以先补一遍，再挂一次性 LayoutUpdated 等布局落地后延后一帧补第二遍（避免在 LayoutUpdated 内同步改 DP 触发 LayoutCycle）。
    /// </summary>
    internal void SyncCornerRadiiAfterLayout(FrameworkElement? pane)
    {
        if (pane is null)
            return;
        int swept = LauncherCornerStyle.Sweep(pane);
        _cornerRadiiSynced += swept;
        // 直角档才记：面板每次展开都补一遍，圆角档补不补看不出来，别刷日志。
        if (!LauncherCornerStyle.Rounded)
            LauncherLog.Write("appearance", $"{pane.GetType().Name} 直角补扫：{swept} 个元素");

        if (!_pendingCornerSync.Add(pane))
            return;

        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            pane.LayoutUpdated -= handler;
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _pendingCornerSync.Remove(pane);
                    if (_closed || !pane.IsLoaded)
                        return;
                    int afterLayout = LauncherCornerStyle.Sweep(pane);
                    _cornerRadiiSynced += afterLayout;
                    if (afterLayout > 0 && !LauncherCornerStyle.Rounded)
                        LauncherLog.Write("appearance", $"{pane.GetType().Name} 直角补扫（布局后）：{afterLayout} 个元素");
                }))
            {
                _pendingCornerSync.Remove(pane);
            }
        };
        pane.LayoutUpdated += handler;
    }

    /// <summary>下拉展开：原生弹出层是新建的可视树，补一次。</summary>
    private void SyncCornerRadiiForDropDown() => SyncOpenPopupCornerRadii(LauncherCornerStyle.Rounded);
}
