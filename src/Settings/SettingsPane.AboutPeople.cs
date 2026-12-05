using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>
/// 关于页的「创作者 / 贡献者」板块：名单来自 GitHub contributors，头像与资料名取各账号资料。
/// 名单由 <see cref="LauncherContributors"/> 按天缓存，这里只负责画出来，且每次运行只拉一次。
/// </summary>
public sealed partial class SettingsPane
{
    private bool _aboutPeopleStarted;


    /// <summary>
    /// 一屏放几列：按「关于」页可用宽度算，窄屏 3 列、宽屏自动变多（最多 6 列）。
    /// 卡片的可读宽度大约 118，低于这个数名字就开始折行。
    /// </summary>
    private int AboutPeopleColumns(double fallbackWidth)
    {
        double width = AboutPeopleHost.ActualWidth > 0 ? AboutPeopleHost.ActualWidth : fallbackWidth;
        if (width <= 0)
            return 3;
        return Math.Clamp((int)(width / 118), 3, 6);
    }

    /// <summary>关于页第一次显示时调用；重复调用不会重复拉取。</summary>
    internal void RefreshAboutPeople()
    {
        if (_aboutPeopleStarted)
            return;

        _aboutPeopleStarted = true;
        _ = LoadAboutPeopleAsync();
    }

    /// <summary>按列数建一张表：列等宽，行高自适应。</summary>
    private static Grid BuildPeopleGrid(int cols, int rows, double rowSpacing)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = rowSpacing };
        for (int c = 0; c < Math.Max(1, cols); c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < Math.Max(1, rows); r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return grid;
    }

    /// <summary>
    /// 把一张卡片放进它那一行。
    ///
    /// 满行就照常按列摆；**不满的行（例如 5 个人、每行 3 列，第二行只有 2 个）
    /// 用居中的横排顶着跨列放**，否则末尾两个人会贴着左边、右边空一大块，
    /// 看起来像少了东西。
    /// </summary>
    private static void PlaceInRow(Grid grid, FrameworkElement card, int index, int cols, int total)
    {
        int columns = Math.Max(1, cols);
        int row = index / columns;
        int inRow = Math.Min(columns, total - row * columns);
        int positionInRow = index % columns;

        if (inRow == columns)
        {
            Grid.SetRow(card, row);
            Grid.SetColumn(card, positionInRow);
            grid.Children.Add(card);
            return;
        }

        // 这一行不满：先建一个居中的容器，把这一行的卡片都塞进去。
        if (grid.Children.OfType<StackPanel>().FirstOrDefault(panel => Grid.GetRow(panel) == row) is null)
        {
            var centered = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetRow(centered, row);
            Grid.SetColumnSpan(centered, columns);
            grid.Children.Add(centered);
        }

        if (grid.Children.OfType<StackPanel>().First(panel => Grid.GetRow(panel) == row) is { } host)
            host.Children.Add(card);
    }

    private async Task LoadAboutPeopleAsync()
    {
        try
        {
            ShowAboutPeopleState(_text("aboutPeopleLoading"));
            var (people, _) = await LauncherContributors
                .LoadAsync(LauncherHttpAccess.Client, CancellationToken.None)
                .ConfigureAwait(true);

            AboutPeopleHost.Children.Clear();
            if (people.Count == 0)
            {
                ShowAboutPeopleState(_text("aboutPeopleEmpty"));
                return;
            }

            var creators = people.Where(person => person.IsCreator).ToList();
            var contributors = people.Where(person => !person.IsCreator).Take(30).ToList();

            if (creators.Count > 0)
            {
                AboutPeopleHost.Children.Add(SectionHeading(_text("aboutCreatorsHeading")));
                // 列数随宽度走：窄屏 3 列，宽屏更多。
                int cols = AboutPeopleColumns(360);
                var grid = BuildPeopleGrid(cols, (creators.Count + cols - 1) / cols, 10);
                for (int i = 0; i < creators.Count; i++)
                    PlaceInRow(grid, await CreatorCardAsync(creators[i]).ConfigureAwait(true), i, cols, creators.Count);
                AboutPeopleHost.Children.Add(grid);
            }

            AboutPeopleHost.Children.Add(SectionHeading(_text("aboutContributorsHeading")));
            if (contributors.Count == 0)
            {
                AboutPeopleHost.Children.Add(new TextBlock
                {
                    Text = _text("aboutContributorsEmpty"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = BrushOf("MutedBrush"),
                });
            }
            else
            {
                // 贡献者卡片更矮，行距小一点；列数同样跟着宽度走。
                int contributorCols = AboutPeopleColumns(360);
                var grid = BuildPeopleGrid(contributorCols,
                    (contributors.Count + contributorCols - 1) / contributorCols, 8);
                for (int i = 0; i < contributors.Count; i++)
                    PlaceInRow(grid, await ContributorCardAsync(contributors[i]).ConfigureAwait(true),
                        i, contributorCols, contributors.Count);
                AboutPeopleHost.Children.Add(grid);
            }

            LauncherCornerStyle.Sweep(AboutPeopleHost);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or OperationCanceledException or TaskCanceledException or KeyNotFoundException)
        {
            LauncherLog.Write("about", $"贡献者板块加载失败：{error.Message}");
            ShowAboutPeopleState(_text("aboutPeopleEmpty"));
        }
    }

    private void ShowAboutPeopleState(string text)
    {
        AboutPeopleHost.Children.Clear();
        AboutPeopleHost.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = BrushOf("MutedBrush"),
        });
    }

    /// <summary>设置页统一的卡片样式（本页资源优先，再退 App 级；都没有就不套样式）。</summary>
    private Style? CardStyle()
    {
        if (Resources.TryGetValue("AppearanceCardStyle", out object? value) && value is Style style)
            return style;
        if (Application.Current.Resources.TryGetValue("AppearanceCardStyle", out object? appValue) &&
            appValue is Style appStyle)
            return appStyle;
        return null;
    }

    /// <summary>
    /// 取调色板刷子。<c>TitleBrush</c>/<c>MutedBrush</c> 都定义在 <c>SettingsPane.xaml</c> 里，
    /// 所以必须先查本页 <see cref="FrameworkElement.Resources"/>；只查 App 级会取不到，
    /// 拿到透明兜底后文字就整块看不见了。
    /// </summary>
    private Brush BrushOf(string key)
    {
        if (Resources.TryGetValue(key, out object? value) && value is Brush brush)
            return brush;
        if (Application.Current.Resources.TryGetValue(key, out object? appValue) && appValue is Brush appBrush)
            return appBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
    private TextBlock SectionHeading(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = BrushOf("TitleBrush"),
        Margin = new Thickness(0, 6, 0, 0),
    };

    /// <summary>头像控件：拿到本地缓存就贴图，拿不到就留 GitHub 名首字母。</summary>
    private static async Task<PersonPicture> AvatarAsync(LauncherContributor person, double size)
    {
        var picture = new PersonPicture
        {
            Width = size,
            Height = size,
            DisplayName = person.DisplayName,
        };

        string avatar = await LauncherContributors
            .AvatarPathAsync(LauncherHttpAccess.Client, person, CancellationToken.None)
            .ConfigureAwait(true);
        if (avatar.Length > 0)
        {
            try
            {
                picture.ProfilePicture = new BitmapImage(new Uri(avatar));
            }
            catch (Exception error) when (error is UriFormatException or ArgumentException)
            {
                // 头像坏了就留首字母。
            }
        }

        return picture;
    }

    /// <summary>
    /// 创作者卡片：窄卡、竖排（头像在上、名字在下），三张并排一行。
    /// 描述取 GitHub 资料名，下面小字补 GitHub 登录名。
    /// </summary>
    private async Task<Border> CreatorCardAsync(LauncherContributor person)
    {
        var picture = await AvatarAsync(person, 44).ConfigureAwait(true);
        picture.HorizontalAlignment = HorizontalAlignment.Center;

        var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(picture);
        stack.Children.Add(new TextBlock
        {
            Text = person.DisplayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = BrushOf("TitleBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 136,
        });
        if (!string.Equals(person.DisplayName, person.Login, StringComparison.Ordinal))
        {
            stack.Children.Add(new TextBlock
            {
                Text = "@" + person.Login,
                FontSize = 11,
                Foreground = BrushOf("MutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 136,
            });
        }

        var card = new Border
        {
            Style = CardStyle(),
            Padding = new Thickness(14, 14, 14, 14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = stack,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(card, "Creator_" + person.Login);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, person.DisplayName);
        return card;
    }

    /// <summary>贡献者卡片：横排一行（头像 + 名字 + 登录名），列表用。</summary>
    private async Task<Border> ContributorCardAsync(LauncherContributor person)
    {
        var picture = await AvatarAsync(person, 28).ConfigureAwait(true);
        picture.VerticalAlignment = VerticalAlignment.Center;

        var names = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock
        {
            Text = person.DisplayName,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = BrushOf("TitleBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.Equals(person.DisplayName, person.Login, StringComparison.Ordinal))
        {
            names.Children.Add(new TextBlock
            {
                Text = "@" + person.Login,
                FontSize = 11,
                Foreground = BrushOf("MutedBrush"),
            });
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(picture);
        row.Children.Add(names);

        var card = new Border
        {
            Style = CardStyle(),
            Padding = new Thickness(10, 8, 10, 8),
            Child = row,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(card, "Contributor_" + person.Login);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, person.DisplayName);
        return card;
    }
}
