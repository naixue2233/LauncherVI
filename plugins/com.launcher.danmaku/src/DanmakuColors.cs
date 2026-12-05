using System.Globalization;

namespace LauncherV.Danmaku;

/// <summary>
/// 一条弹幕的气泡配色：站点叫「四件套」。
/// <list type="bullet">
/// <item><see cref="Accent"/>：主色（语义色的本体，站点拿它画引用条、配色选择器）；</item>
/// <item><see cref="Ink"/>：正文字色（站点 <c>--danmaku-appearance-ink</c>）；</item>
/// <item><see cref="Border"/>：边框色（站点 <c>--danmaku-appearance-border</c>）；</item>
/// <item><see cref="Surface"/>：底色（站点 <c>--danmaku-appearance-surface</c>，本身就是带 alpha 的深色）。</item>
/// </list>
/// 颜色都带站点自己的 alpha，画的时候按玩家设置再叠一层透明度（见 <see cref="DanmakuCanvas"/>）。
/// </summary>
internal readonly record struct DanmakuPalette(
    string Name,
    Windows.UI.Color Accent,
    Windows.UI.Color Ink,
    Windows.UI.Color Border,
    Windows.UI.Color Surface)
{
    /// <summary>主色的 <c>#RRGGBB</c>（日志里用，方便和站点 CSS 对账）。</summary>
    internal string AccentHex => Hex(Accent);

    internal string InkHex => Hex(Ink);

    internal string SurfaceHex => Hex(Surface);

    internal string BorderHex => Hex(Border);

    internal static string Hex(Windows.UI.Color color) => string.Format(CultureInfo.InvariantCulture,
        "#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
}

/// <summary>
/// 站点语义色表。三处权威来源，逐条抄过来，不自己调色：
/// <list type="bullet">
/// <item>语义名与主色：<c>api/_danmaku-appearance.js:10-14</c>（<c>accents</c> 表，15 个名字）；</item>
/// <item>每个名字的 ink / border / surface：<c>assets/danmaku.css:1543-1634</c>
///       （<c>:is(.danmaku-chip, .danmaku-history-item)[data-color="…"]</c> 那一段）；</item>
/// <item>没有 color 但 <c>admin</c> 为真 → 金色：<c>assets/danmaku.css:1586-1592</c>。</item>
/// </list>
/// 另外两个不在 15 个名字里的：
/// <list type="bullet">
/// <item><c>default</c>：站点没给 <c>data-color</c> 时的基础气泡（<c>assets/danmaku.css:277-297</c>）；</item>
/// <item><c>moderation</c>：管理公告。站点只在历史列表里给它红字
///       （<c>.danmaku-history-item[data-moderation] .danmaku-history-text { color: #ff7d91 }</c>），
///       气泡本身沿用默认底；这里照这个意思做：默认底 + 红字。</item>
/// </list>
///
/// <para><b>为什么色值要和站点一致</b>：站点是「底 + 边 + 字」三件套一起换的 chip，
/// 只换字色会得到一堆看不清的组合（例如 moderator-teal 的浅紫字配白底）。</para>
/// </summary>
internal static class DanmakuColors
{
    private static Windows.UI.Color Argb(byte alpha, byte red, byte green, byte blue) =>
        Windows.UI.Color.FromArgb(alpha, red, green, blue);

    // —— 站点 assets/danmaku.css:277-297（无 data-color 的基础气泡）——
    internal static readonly DanmakuPalette Default = new("default",
        Argb(255, 0xD8, 0xD0, 0xE7), Argb(255, 0xFF, 0xF1, 0xE3), Argb(64, 0xFF, 0xDE, 0xD7),
        Argb(219, 0x18, 0x13, 0x24));

    // —— api/_danmaku-appearance.js:10-14 的 15 个语义名 × danmaku.css:1543-1634 的四件套 ——
    internal static readonly DanmakuPalette Mint = new("mint",
        Argb(255, 0xA9, 0xE7, 0xC1), Argb(255, 0xC8, 0xF1, 0xD7), Argb(143, 0x84, 0xD5, 0xA2),
        Argb(240, 0x18, 0x33, 0x27));

    internal static readonly DanmakuPalette Sky = new("sky",
        Argb(255, 0xA8, 0xD5, 0xFF), Argb(255, 0xC9, 0xE4, 0xFF), Argb(148, 0x89, 0xB8, 0xE5),
        Argb(242, 0x19, 0x28, 0x39));

    internal static readonly DanmakuPalette Rose = new("rose",
        Argb(255, 0xDF, 0xB6, 0xE4), Argb(255, 0xEF, 0xCE, 0xF1), Argb(148, 0xC7, 0x94, 0xD3),
        Argb(242, 0x31, 0x22, 0x37));

    internal static readonly DanmakuPalette Lemon = new("lemon",
        Argb(255, 0xD7, 0xE6, 0x9B), Argb(255, 0xE6, 0xEF, 0xBB), Argb(148, 0xBE, 0xCF, 0x7F),
        Argb(242, 0x2B, 0x2F, 0x20));

    internal static readonly DanmakuPalette StarScout = new("star-scout",
        Argb(255, 0xD6, 0x5B, 0xFF), Argb(255, 0xD6, 0x5B, 0xFF), Argb(166, 0xD6, 0x5B, 0xFF),
        Argb(245, 0x2A, 0x11, 0x39));

    internal static readonly DanmakuPalette Gold = new("gold",
        Argb(255, 0xF4, 0xCB, 0x7D), Argb(255, 0xFF, 0xE1, 0x98), Argb(145, 0xFF, 0xD4, 0x7D),
        Argb(240, 0x30, 0x20, 0x17));

    internal static readonly DanmakuPalette OwnerRed = new("owner-red",
        Argb(255, 0xEC, 0xA2, 0xB2), Argb(255, 0xFF, 0xC5, 0xCD), Argb(173, 0xF0, 0x7E, 0x9B),
        Argb(242, 0x3A, 0x18, 0x28));

    internal static readonly DanmakuPalette KotoriRed = new("kotori-red",
        Argb(255, 0xC8, 0x3E, 0x5B), Argb(255, 0xFF, 0xAF, 0xBD), Argb(194, 0xE6, 0x70, 0x85),
        Argb(245, 0x45, 0x14, 0x24));

    internal static readonly DanmakuPalette Orange = new("orange",
        Argb(255, 0xED, 0x9E, 0x65), Argb(255, 0xFE, 0xD2, 0xAF), Argb(158, 0xF1, 0x9A, 0x5B),
        Argb(242, 0x3A, 0x23, 0x17));

    internal static readonly DanmakuPalette AdminTeal = new("admin-teal",
        Argb(255, 0x6F, 0x98, 0xBD), Argb(255, 0xD8, 0xEB, 0xF7), Argb(189, 0x86, 0xB1, 0xD8),
        Argb(245, 0x1B, 0x2E, 0x42));

    internal static readonly DanmakuPalette ModeratorTeal = new("moderator-teal",
        Argb(255, 0xA2, 0x8A, 0xB5), Argb(255, 0xEA, 0xDF, 0xF2), Argb(189, 0xB3, 0x9C, 0xC3),
        Argb(245, 0x30, 0x26, 0x3D));

    internal static readonly DanmakuPalette AiBlue = new("ai-blue",
        Argb(255, 0x2F, 0x80, 0xED), Argb(255, 0xD0, 0xE8, 0xFF), Argb(255, 0x66, 0xAA, 0xFF),
        Argb(247, 0x0D, 0x2B, 0x58));

    internal static readonly DanmakuPalette ViceCityPink = new("vice-city-pink",
        Argb(255, 0xF4, 0xA1, 0xC0), Argb(255, 0xFF, 0xD8, 0xE6), Argb(199, 0xF4, 0xA1, 0xC0),
        Argb(245, 0x4D, 0x1D, 0x34));

    internal static readonly DanmakuPalette HatsuneGreen = new("hatsune-green",
        Argb(255, 0x39, 0xC5, 0xBB), Argb(255, 0xB9, 0xF5, 0xED), Argb(199, 0x39, 0xC5, 0xBB),
        Argb(245, 0x0C, 0x39, 0x36));

    /// <summary>管理公告：默认底 + <c>#ff7d91</c> 红字（站点历史列表里的那条规则）。</summary>
    internal static readonly DanmakuPalette Moderation = new("moderation",
        Argb(255, 0xFF, 0x7D, 0x91), Argb(255, 0xFF, 0x7D, 0x91), Argb(64, 0xFF, 0xDE, 0xD7),
        Argb(219, 0x18, 0x13, 0x24));

    /// <summary>全部语义色（日志里逐条对账用；顺序按站点 accents 表）。</summary>
    internal static readonly IReadOnlyList<DanmakuPalette> All =
    [
        Default, Mint, Sky, Rose, Lemon, StarScout, OwnerRed, AdminTeal, ModeratorTeal, HatsuneGreen,
        Gold, Orange, KotoriRed, ViceCityPink, AiBlue, Moderation,
    ];

    /// <summary>站点 <c>assets/danmaku-renderer.js:14</c> 的 MEMBER_COLORS（含 default）。</summary>
    private static readonly HashSet<string> MemberColors = new(StringComparer.Ordinal)
    {
        "default", "mint", "sky", "rose", "lemon", "star-scout",
    };

    /// <summary>站点 <c>assets/danmaku-renderer.js:15-19</c> 的 STAFF_COLORS。</summary>
    private static readonly Dictionary<string, string[]> StaffColors = new(StringComparer.Ordinal)
    {
        ["owner"] = ["owner-red", "admin-teal", "moderator-teal", "hatsune-green", "gold", "orange", "kotori-red"],
        ["admin"] = ["admin-teal", "gold", "orange"],
        ["moderator"] = ["moderator-teal", "orange"],
    };

    /// <summary>站点 <c>assets/danmaku-renderer.js:20</c> 的 SPONSOR_COLORS。</summary>
    private static readonly HashSet<string> SponsorColors = new(StringComparer.Ordinal)
    {
        "gold", "hatsune-green", "kotori-red",
    };

    /// <summary>
    /// 三个 staff 角色能用到的颜色并集。只在「角色名丢了」的时候兜底用（见 <see cref="CanDisplay"/>）：
    /// <see cref="DanmakuMessage.Staff"/> 现在拿到的永远是占位串 <c>"staff"</c>，不是 <c>owner</c> /
    /// <c>admin</c> / <c>moderator</c>，具体原因和一行修法写在交付报告里。
    /// </summary>
    private static readonly HashSet<string> AnyStaffColor = BuildStaffUnion();

    private static HashSet<string> BuildStaffUnion()
    {
        var union = new HashSet<string>(StringComparer.Ordinal);
        foreach (string[] colors in StaffColors.Values)
        {
            foreach (string color in colors)
                union.Add(color);
        }
        return union;
    }

    private static readonly Dictionary<string, DanmakuPalette> Table = BuildTable();

    private static Dictionary<string, DanmakuPalette> BuildTable()
    {
        var table = new Dictionary<string, DanmakuPalette>(StringComparer.Ordinal);
        foreach (DanmakuPalette palette in All)
            table[palette.Name] = palette;
        return table;
    }

    /// <summary>按语义名取色；不认识的走 <see cref="Default"/>。</summary>
    internal static DanmakuPalette For(string name) =>
        Table.TryGetValue(name, out DanmakuPalette palette) ? palette : Default;

    /// <summary>
    /// 一条弹幕该用哪个语义色。逐条对照站点 <c>parseItem()</c> 与 CSS 的回落顺序：
    /// <list type="number">
    /// <item>哦鲸鲸（kind=ai + uid=0 + 昵称 + color=ai-blue）→ <c>ai-blue</c>；</item>
    /// <item>管理公告 → <c>moderation</c>（站点不给它上色，历史列表里是红字）；</item>
    /// <item>带了 color 且这个身份<b>允许</b>用 → 用它；</item>
    /// <item>否则有 staff 身份 → 该身份的<b>第一色</b>（owner → owner-red，admin → admin-teal，
    ///       moderator → moderator-teal）；</item>
    /// <item>否则 <c>admin</c> 为真 → 金色；</item>
    /// <item>都不是 → <c>default</c>。</item>
    /// </list>
    /// 站点是「第 3/4 步写在 JS 里，第 5 步写在 CSS 的 <c>[data-admin]:not([data-color])</c> 里」，
    /// 这里合成一条顺序 —— 结果一样。
    /// </summary>
    internal static DanmakuPalette Resolve(DanmakuMessage message)
    {
        if (message.IsAiReply)
            return AiBlue;
        if (message.IsModeration)
            return Moderation;

        string color = message.Color.Trim().ToLowerInvariant();
        if (color.Length > 0 && color != "default" && CanDisplay(color, message))
            return For(color);

        string staff = message.Staff.Trim().ToLowerInvariant();
        if (StaffColors.TryGetValue(staff, out string[]? allowed))
            return For(allowed[0]);

        return message.Admin ? Gold : Default;
    }
    /// <summary>
    /// 这个身份能不能用这个颜色。对照站点 <c>canUseColor()</c>（<c>api/_danmaku-appearance.js:30-37</c>）
    /// 与 <c>parseItem()</c> 的 <c>canDisplayColor</c>（<c>assets/danmaku-renderer.js:82-83</c>）。
    ///
    /// <para>两处放宽，都是有意的、都写在报告里：</para>
    /// <list type="bullet">
    /// <item><c>star-scout</c> / <c>vice-city-pink</c>：站点要「星探标记」和「拥有罪城粉」才放行，
    ///       我们的 <see cref="DanmakuMessage"/> 里没有这两个字段。站点只在服务端给够格的账号发这两个色，
    ///       所以直接放行 —— 不然这些弹幕会静悄悄掉成默认色。</item>
    /// <item>主理人（owner）能用自己那张表的<b>全部</b>七色，admin / moderator 只能用第一色：
    ///       这条和站点一模一样，没有放宽。</item>
    /// </list>
    /// </summary>
    internal static bool CanDisplay(string color, DanmakuMessage message)
    {
        if (MemberColors.Contains(color))
            return true;
        if (color is "star-scout" or "vice-city-pink")
            return true;

        string staff = message.Staff.Trim().ToLowerInvariant();
        if (StaffColors.TryGetValue(staff, out string[]? allowed))
        {
            // 站点：站长能用自己那张表的全部七色，管理员 / 纪委只能用第一色。
            if (staff == "owner"
                    ? Array.IndexOf(allowed, color) >= 0
                    : string.Equals(allowed[0], color, StringComparison.Ordinal))
                return true;
        }
        else if (staff.Length > 0)
        {
            // staff 有值但角色名不是三个已知值（当前解析器只会给占位串 "staff"）：
            // 只能按三个角色的并集放行 —— 站点服务端本来就是按角色发色的，这里不会再放宽到
            // 「谁都能用金色」那种程度。
            return AnyStaffColor.Contains(color);
        }

        return message.Sponsor && SponsorColors.Contains(color);
    }

    /// <summary>日志用的一行：语义名 + 三个实际落盘的颜色（底色的 alpha 是实际画出来的那个）。</summary>
    internal static string Describe(DanmakuPalette palette, byte surfaceAlpha, byte borderAlpha) =>
        string.Format(CultureInfo.InvariantCulture,
            "{0} 字={1} 底={2}@{3:0.##} 边={4}@{5:0.##} 主色={6}",
            palette.Name, palette.InkHex, palette.SurfaceHex, surfaceAlpha / 255.0,
            palette.BorderHex, borderAlpha / 255.0, palette.AccentHex);

    /// <summary>
    /// WCAG 对比度：字色 vs 底色，底色再叠到纯黑 / 纯白上各算一次。
    ///
    /// <para>为什么要算两次：站点的气泡底色是半透明的深色，在深色主题上合成出来更暗，
    /// 在浅色主题上会被提亮。只在一个背景上看一眼，就会漏掉「浅色主题下浅色字糊掉」这种情况。</para>
    /// </summary>
    internal static (double OnDark, double OnLight) ContrastReport(DanmakuPalette palette, byte surfaceAlpha)
    {
        (byte R, byte G, byte B) ink = (palette.Ink.R, palette.Ink.G, palette.Ink.B);
        double inkLuminance = Luminance(ink.R, ink.G, ink.B);

        (byte R, byte G, byte B) onDark = Blend(palette.Surface, surfaceAlpha, 0x00, 0x00, 0x00);
        (byte R, byte G, byte B) onLight = Blend(palette.Surface, surfaceAlpha, 0xFF, 0xFF, 0xFF);

        return (Ratio(inkLuminance, Luminance(onDark.R, onDark.G, onDark.B)),
            Ratio(inkLuminance, Luminance(onLight.R, onLight.G, onLight.B)));
    }

    private static (byte R, byte G, byte B) Blend(Windows.UI.Color surface, byte alpha, byte backR, byte backG, byte backB)
    {
        double a = alpha / 255.0;
        return ((byte)Math.Round(surface.R * a + backR * (1 - a)),
            (byte)Math.Round(surface.G * a + backG * (1 - a)),
            (byte)Math.Round(surface.B * a + backB * (1 - a)));
    }

    private static double Luminance(byte r, byte g, byte b)
    {
        static double Channel(byte value)
        {
            double channel = value / 255.0;
            return channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(r) + 0.7152 * Channel(g) + 0.0722 * Channel(b);
    }

    private static double Ratio(double first, double second)
    {
        double lighter = Math.Max(first, second);
        double darker = Math.Min(first, second);
        return (lighter + 0.05) / (darker + 0.05);
    }
}
