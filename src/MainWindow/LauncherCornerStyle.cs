using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// 「窗口风格 = Win10 就全是直角」的唯一实现。
/// <para>
/// 为什么要有这个静态类：圆角散在三处 —— 主题资源、窗口外壳里写死的值、以及各面板里
/// 代码 new 出来的控件（列表行、卡片）。前两处外壳自己管；第三处只有创建它的那段代码
/// 知道什么时候该补，所以把它抽成可随时调用的一次性接口（<see cref="Sweep(DependencyObject?)"/>），
/// 面板在创建 / 刷新完一批控件后调一下即可，不必各自再写一套“记原值、切档位”。
/// </para>
/// <para>
/// 可逆的关键是原值只记一次：只登记「XAML 里写死的字面值」和「Style 里的 Setter」，
/// 这两类与当前档位无关；主题资源与 TemplateBinding 驱动的元素根本不进表，
/// 它们自己会跟着 ControlCornerRadius 走，写本地值反而会掐断这条链路。
/// </para>
/// </summary>
internal static class LauncherCornerStyle
{
    private sealed class Design
    {
        internal Design(CornerRadius value) => Value = value;

        internal CornerRadius Value { get; }
    }

    // 键弱引用：控件被回收时条目一起消失，列表反复重建也不会把表撑大。
    private static readonly ConditionalWeakTable<DependencyObject, Design> Designs = new();
    // 内部动态镜像圆角的辅助元素（例如 LauncherFocusFrost.FrostLayer）：Sweep 扫树时必须跳过，
    // 否则会在 Loaded / 补扫时把构造期尚未对齐的旧圆角写回，造成内外圆角错位。
    private static readonly ConditionalWeakTable<DependencyObject, object> Excluded = new();

    /// <summary>标记某个内部辅助元素由外部逻辑自行同步圆角，Sweep 扫树时不登记也不覆写。</summary>
    internal static void Exclude(DependencyObject element) => Excluded.GetValue(element, _ => new object());

    /// <summary>
    /// 当前是不是圆角档。判据与 <see cref="LauncherDialogTheme.RoundedFromResources"/> 一致：
    /// 外壳把 ControlCornerRadius 写成 0 就是直角档。
    /// </summary>
    internal static bool Rounded => LauncherDialogTheme.RoundedFromResources();

    /// <summary>单个控件，显式给设计值。代码 new 出来的控件设完 CornerRadius 后叫它最准。</summary>
    internal static void Apply(DependencyObject element, DependencyProperty property, CornerRadius design) =>
        Apply(element, property, design, Rounded);

    internal static void Apply(DependencyObject element, DependencyProperty property, CornerRadius design,
        bool rounded)
    {
        Designs.AddOrUpdate(element, new Design(design));
        SetRadius(element, property, rounded ? LauncherGlass.Radius(design) : default);
    }

    /// <summary>扫一棵子树（一整个面板、一整行卡片）。返回本次落值的元素个数。</summary>
    internal static int Sweep(DependencyObject? root) => Sweep(root, Rounded);

    internal static int Sweep(DependencyObject? root, bool rounded)
    {
        if (root is null)
            return 0;

        int applied = 0;
        // 三类带 CornerRadius 的元素：Border、靠 Control.CornerRadius 画底的控件
        //（Button/ComboBox/ListViewItem/TextBox…）、以及 Grid。ContentPresenter 故意不碰：
        // 它的圆角几乎都是 TemplateBinding，写本地值等于把模板链路拆掉。
        if (!Excluded.TryGetValue(root, out _))
        {
            switch (root)
            {
                case Border border:
                    applied += SweepElement(border, Border.CornerRadiusProperty, rounded);
                    break;
                case SelectorItem item:
                    applied += SweepElement(item, Control.CornerRadiusProperty, rounded);
                    applied += SweepItemPresenter(item, rounded);
                    break;
                case Control control:
                    applied += SweepElement(control, Control.CornerRadiusProperty, rounded);
                    break;
                case Grid grid:
                    applied += SweepElement(grid, Grid.CornerRadiusProperty, rounded);
                    break;
            }
        }

        int children = VisualTreeHelper.GetChildrenCount(root);
        if (children > 0)
        {
            for (int index = 0; index < children; index++)
                applied += Sweep(VisualTreeHelper.GetChild(root, index), rounded);
            return applied;
        }

        // 还没 Add 到父级的面板（代码 new 出来、当场就要落角的卡片/行）没有视觉子节点，
        // 这时顺着逻辑子元素走一遍，否则卡片内部的 Border 要等到下一次整树同步才轮得到。
        foreach (var child in LogicalChildren(root))
            applied += Sweep(child, rounded);
        return applied;
    }

    /// <summary>
    /// 列表行的底是铺在模板里的 <see cref="ListViewItemPresenter"/> 上的，它读主题资源
    /// <c>ListViewItemCornerRadius</c>（WinUI 写死 4），**不跟** <c>Control.CornerRadius</c> 走 ——
    /// 只扫行本身的话，直角档下行还是圆的（焦点态那圈边框也会跟着是圆的）。
    /// presenter 是模板里本来就有的元素，这里只是把它也按同一档位落一次值：设计值取第一次扫到的值。
    /// </summary>
    private static int SweepItemPresenter(SelectorItem item, bool rounded)
    {
        int applied = 0;
        int children = VisualTreeHelper.GetChildrenCount(item);
        for (int index = 0; index < children; index++)
        {
            if (VisualTreeHelper.GetChild(item, index) is not ListViewItemPresenter presenter)
                continue;
            Apply(presenter, ContentPresenter.CornerRadiusProperty, presenter.CornerRadius, rounded);
            applied++;
        }
        return applied;
    }

    private static IEnumerable<DependencyObject> LogicalChildren(DependencyObject root)
    {
        switch (root)
        {
            case Border border when border.Child is { } child:
                yield return child;
                break;
            case ContentControl content when content.Content is UIElement element:
                yield return element;
                break;
            case ContentPresenter presenter when presenter.Content is UIElement presented:
                yield return presented;
                break;
            case Panel panel:
                foreach (var item in panel.Children)
                    yield return item;
                break;
        }
    }

    private static int SweepElement(DependencyObject element, DependencyProperty property, bool rounded)
    {
        if (!Designs.TryGetValue(element, out var design))
        {
            if (!TryReadDesign(element, property, out var original))
                return 0; // 主题资源 / TemplateBinding 驱动的元素：它自己会跟着走
            design = new Design(original);
            Designs.Add(element, design);
        }

        SetRadius(element, property, rounded ? LauncherGlass.Radius(design.Value) : default);
        return 1;
    }

    /// <summary>
    /// 读「跟档位无关」的那份设计值：先看本地值（XAML 字面量；TemplateBinding 在
    /// ReadLocalValue 里是 BindingExpressionBase，天然被排除），再退到 Style 链里的 Setter。
    /// </summary>
    private static bool TryReadDesign(DependencyObject element, DependencyProperty property,
        out CornerRadius design)
    {
        object local = element.ReadLocalValue(property);
        CornerRadius captured;
        if (local is CornerRadius literal)
            captured = literal;
        else if (local == DependencyProperty.UnsetValue && HasStyleSetter(element, property))
            captured = element.GetValue(property) as CornerRadius? ?? default;
        else
        {
            design = default;
            return false;
        }

        // 原值本来就是 0 的元素不登记：直角档没什么可折的，圆角档也没什么可还原的。
        design = captured;
        return !IsSquare(captured);
    }

    private static bool HasStyleSetter(DependencyObject element, DependencyProperty property)
    {
        if (element is not FrameworkElement framework)
            return false;

        for (var style = framework.Style; style is not null; style = style.BasedOn)
            foreach (var setterBase in style.Setters)
                if (setterBase is Setter setter && ReferenceEquals(setter.Property, property))
                    return true;
        return false;
    }

    private static void SetRadius(DependencyObject element, DependencyProperty property, CornerRadius value)
    {
        if (element.GetValue(property) is CornerRadius current && IsSame(current, value))
            return;
        element.SetValue(property, value);
    }

    private static bool IsSame(CornerRadius left, CornerRadius right) =>
        left.TopLeft == right.TopLeft && left.TopRight == right.TopRight &&
        left.BottomRight == right.BottomRight && left.BottomLeft == right.BottomLeft;

    private static bool IsSquare(CornerRadius value) =>
        value.TopLeft <= 0 && value.TopRight <= 0 && value.BottomRight <= 0 && value.BottomLeft <= 0;
}
