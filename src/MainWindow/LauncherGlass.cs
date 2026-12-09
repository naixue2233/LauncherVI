using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Color = Windows.UI.Color;

namespace LauncherVI;

/// <summary>
/// 「窗口风格 = Apple 液态玻璃」的材料层。参照 Human Interface Guidelines 的 Liquid Glass：
/// 玻璃只出现在功能层（标题栏、侧栏、抽屉、浮层、弹窗），内容层（卡片正文、列表行）保持实色；
/// 常规档填充 60–80% 不透明，清透档 20–40%，边缘给一条 1px 高光描边，顶部给一道内高光。
/// <para>
/// 为什么单独抽一个静态类：材料参数散在五个面板里（设置抽屉三层、日志页、仓库选择器、画面参数
/// 浮层、主界面侧栏），每处各自写一套 TintOpacity 会立刻漂移；这里只提供「同一份玻璃配方」，
/// 各面板仍旧自己决定 TintColor（那是调色板的事），这里只覆写填充强度与描边。
/// </para>
/// <para>
/// 降级口径：高对比度、或「启动器动态效果 = 极速」时玻璃一律退成不透明填充（系统级无障碍要求，
/// 也是极速档存在的意义）。液态玻璃不是可选项之外的新开关，它和 Win10 / Win11 一样是窗口风格的一档。
/// </para>
/// </summary>
internal static class LauncherGlass
{
    /// <summary>
    /// 常规档：面板上有大量正文，玻璃不能太透（HIG: regular）。
    /// 清透档：整窗压暗遮罩这类没有正文的层，需要透出后面的内容（HIG: clear）。
    /// </summary>
    internal enum Variant
    {
        Regular,
        Clear,
    }

    // HIG 给的是区间，这里取区间中段：regular 60–80% → 0.66，clear 20–40% → 0.26。
    internal const double RegularFill = 0.66;
    internal const double ClearFill = 0.26;

    /// <summary>液态玻璃档本身的圆角放大系数：设计稿 6 / 10 在玻璃上要更圆才有"胶囊"感。</summary>
    private const double GlassRadiusScale = 1.8;

    /// <summary>
    /// 放大只针对"方块"级的小圆角。已经是大圆角的设计值（胶囊按钮 32、999 的全圆）本身
    /// 就是形状定义，再乘系数会超过控件高度的一半 —— Button 的内容裁剪会退化成椭圆，
    /// 里面的圆形头像就被切出直边。这类值原样保留。
    /// </summary>
    private const double GlassRadiusCeiling = 20;

    /// <summary>当前窗口风格是不是液态玻璃。切风格后由 <see cref="Configure"/> 更新。</summary>
    internal static bool Enabled { get; private set; }

    /// <summary>降级：高对比度或极速动效。此时玻璃退成不透明填充，圆角仍按玻璃档放大。</summary>
    internal static bool Opaque { get; private set; }

    /// <summary>玻璃档但已降级 —— 需要判断"真的能画玻璃"时用它，别直接用 Enabled。</summary>
    internal static bool Active => Enabled && !Opaque;

    internal static bool IsDark { get; private set; }

    internal static double RadiusScale => Enabled ? GlassRadiusScale : 1d;

    internal static void Configure(AppearanceWindowStyle style, bool highContrast,
        AppearanceMotionEffects effects, bool isDark)
    {
        Enabled = style == AppearanceWindowStyle.LiquidGlass;
        Opaque = highContrast || effects == AppearanceMotionEffects.Speed;
        IsDark = isDark;
    }

    internal static double Radius(double design) =>
        design >= GlassRadiusCeiling ? design : design * RadiusScale;

    internal static CornerRadius Radius(CornerRadius design) => RadiusScale == 1d
        ? design
        : new CornerRadius(Radius(design.TopLeft), Radius(design.TopRight), Radius(design.BottomRight),
            Radius(design.BottomLeft));

    /// <summary>
    /// 把一层已经配好 <c>TintColor</c> / <c>FallbackColor</c> 的 AcrylicBrush 调成玻璃档填充强度。
    /// 调用方负责颜色（那是调色板的职责），这里只改不透明度，所以调色板切换时不会把颜色改丢。
    /// </summary>
    internal static void Tune(AcrylicBrush acrylic, Variant variant)
    {
        if (!Enabled)
            return;

        if (Opaque)
        {
            acrylic.TintOpacity = 1;
            acrylic.TintLuminosityOpacity = 1;
            return;
        }

        double fill = variant == Variant.Clear ? ClearFill : RegularFill;
        acrylic.TintOpacity = fill;
        // Luminosity 略高于填充：暗色主题下玻璃才不至于糊成一堵灰墙。
        acrylic.TintLuminosityOpacity = Math.Min(1d, fill + 0.12);
    }

    /// <summary>按玻璃配方造一层新的亚克力（弹窗、临时浮层用；常驻面板复用 XAML 里的实例）。</summary>
    internal static AcrylicBrush Surface(Color tint, Variant variant)
    {
        var acrylic = new AcrylicBrush
        {
            TintColor = tint,
            FallbackColor = LauncherPalette.WithAlpha(tint, 240),
        };
        Tune(acrylic, variant);
        return acrylic;
    }

    /// <summary>
    /// 玻璃边缘：顶部一条亮线，往下淡出。真实的折射边缘在高光侧更亮，
    /// 这里用垂直渐变近似，比一条均匀的实线更像玻璃，也不会在深色主题上显得脏。
    /// </summary>
    internal static Brush EdgeStroke(bool isDark)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        // 深色主题描白线，浅色主题描墨线：白线画在白底玻璃上等于没有边缘。
        byte inkR = isDark ? (byte)255 : (byte)22;
        byte inkG = isDark ? (byte)255 : (byte)24;
        byte inkB = isDark ? (byte)255 : (byte)32;
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Color.FromArgb(isDark ? (byte)74 : (byte)46, inkR, inkG, inkB),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0.45,
            Color = Color.FromArgb(isDark ? (byte)26 : (byte)22, inkR, inkG, inkB),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = Color.FromArgb(isDark ? (byte)6 : (byte)8, inkR, inkG, inkB),
        });
        return brush;
    }

    /// <summary>
    /// 顶部内高光（inset sheen）：玻璃表面接收到的环境光。只贴一个不可命中、限高的 Border，
    /// 不改面板内容，也不参与布局。
    /// </summary>
    internal static Brush Sheen(bool isDark)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Color.FromArgb(isDark ? (byte)38 : (byte)78, 255, 255, 255),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 0.62,
            Color = Color.FromArgb(0, 255, 255, 255),
        });
        brush.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = Color.FromArgb(0, 255, 255, 255),
        });
        return brush;
    }

    /// <summary>玻璃表面的描边：玻璃档走高光渐变，其余档回到调色板的 LineBrush。</summary>
    internal static Brush StrokeOrDefault(Brush line, bool isDark) => Active ? EdgeStroke(isDark) : line;

    // 已经挂过投影 / 悬停事件记在这里：ApplyAppearance 会被反复调用，事件每来一次挂一遍就会叠成十几次。
    private static readonly ConditionalWeakTable<UIElement, object> Elevated = new();
    private static readonly ConditionalWeakTable<UIElement, object> Lifted = new();
    private static readonly object Marker = new();

    /// <summary>
    /// 悬浮：给元素挂 ThemeShadow 并沿 Z 轴抬起，让它看起来浮在下面的内容之上。
    /// <para>
    /// WinUI 3 的 <c>Microsoft.UI.Composition.Visual</c> 没有 Shadow 属性（那是 UWP 的
    /// <c>Windows.UI.Composition</c> 才有的），所以走 XAML 层的 ThemeShadow：
    /// 必须给 receiver，否则桌面窗口里什么都不画。receiver 传被投影的那一层（通常是 Root 或详情容器）。
    /// 环境不支持时静默跳过，玻璃退成无投影，不抛异常。
    /// </para>
    /// </summary>
    internal static void Elevate(UIElement? element, float depth, UIElement? receiver = null)
    {
        if (!Enabled || element is null || Elevated.TryGetValue(element, out _))
            return;

        try
        {
            ThemeShadow shadow = element.Shadow as ThemeShadow ?? new ThemeShadow();
            if (receiver is not null && !shadow.Receivers.Contains(receiver))
                shadow.Receivers.Add(receiver);
            element.Shadow = shadow;
            element.Translation = new Vector3(0f, 0f, depth);
            Elevated.Add(element, Marker);
        }
        catch (Exception)
        {
            // 没有投影环境（远程桌面软件渲染、宿主不支持 ThemeShadow）时不做悬浮。
        }
    }

    /// <summary>
    /// 悬停抬升：鼠标进入时把元素轻微放大（Composition 的 Scale，不动 RenderTransform），
    /// 离开时回 1.0。中心点取元素实际尺寸的一半，否则会从左上角缩放，看起来像在"滑"。
    /// </summary>
    internal static void EnableHoverLift(UIElement? element, float scale = 1.02f)
    {
        if (!Active || element is null || Lifted.TryGetValue(element, out _))
            return;

        try
        {
            ElementCompositionPreview.GetElementVisual(element);
            Lifted.Add(element, Marker);
            element.PointerEntered += (_, _) => AnimateScale(element, scale);
            element.PointerExited += (_, _) => AnimateScale(element, 1f);
            element.PointerCanceled += (_, _) => AnimateScale(element, 1f);
        }
        catch (Exception)
        {
            // 同上：没有合成层就不做悬停动画。
        }
    }

    private static void AnimateScale(UIElement element, float target)
    {
        try
        {
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            var size = element is FrameworkElement fe ? new Vector2((float)fe.ActualWidth, (float)fe.ActualHeight) : default;
            visual.CenterPoint = new Vector3(size.X / 2f, size.Y / 2f, 0f);
            Vector3KeyFrameAnimation animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertKeyFrame(1f, new Vector3(target, target, 1f));
            animation.Duration = TimeSpan.FromMilliseconds(150);
            visual.StartAnimation("Scale", animation);
        }
        catch (Exception)
        {
        }
    }

    // 下拉菜单玻璃：所有组合框共用同一支画刷（同时只会开一个菜单），重建一次菜单底色即可。
    private static AcrylicBrush? _dropGlass;

    /// <summary>
    /// 下拉菜单玻璃：WinUI 的 ComboBox 弹出层把底色 / 描边 / 圆角全部读主题资源，
    /// 所以把 "ComboBoxDropDownBackground"、"ComboBoxDropDownBorderBrush"、"OverlayCornerRadius"
    /// 写在组合框自己的 Resources 里 —— 弹出内容是该控件的模板子级，资源查找一定能命中。
    /// <c>restore</c> 时把这三个键删掉，回落到系统默认（不是写成实色，免得换档后残留脏值）。
    /// </summary>
    internal static void StyleDropDowns(DependencyObject root, Color tint, bool restore = false)
    {
        if (root is null)
            return;

        if (root is ComboBox combo)
        {
            if (restore || !Active)
            {
                combo.Resources.Remove("ComboBoxDropDownBackground");
                combo.Resources.Remove("ComboBoxDropDownBorderBrush");
                combo.Resources.Remove("OverlayCornerRadius");
            }
            else
            {
                _dropGlass ??= new AcrylicBrush();
                _dropGlass.TintColor = tint;
                _dropGlass.FallbackColor = LauncherPalette.WithAlpha(tint, 244);
                Tune(_dropGlass, Variant.Clear);
                combo.Resources["ComboBoxDropDownBackground"] = _dropGlass;
                combo.Resources["ComboBoxDropDownBorderBrush"] = EdgeStroke(IsDark);
                combo.Resources["OverlayCornerRadius"] = new CornerRadius(Radius(8));
            }
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            StyleDropDowns(VisualTreeHelper.GetChild(root, i), tint, restore);
    }
}
