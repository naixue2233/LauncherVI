# LauncherV 插件开发指南

插件让用户在不改动启动器源码的前提下，往主页画布添加自己的小组件、扩展启动器功能。
把插件文件夹丢进 `plugins/` 就生效，删掉文件夹就消失。

---

## 1. 两种插件

| 类型 | 需要编译 | 能做什​么 | 适合谁 |
| --- | --- | --- | --- |
| **声明式插件** | 不需要 | 用 JSON 描述小组件的外观，显示静态文字/图标/进度条 | 只想加一张卡片、写点提示、做主题化装饰 |
| **代码插件** | 需要 .NET 8 | 读启动器数据（存档、任务、项目进度）、响应点击、存自己的设置 | 想接数据、做交互 |

两种插件放在同一个目录结构下，启动器一视同仁。

---

## 2. 目录结构

```
plugins/
  com.yourname.myplugin/
    plugin.json          ← 必须有
    MyPlugin.dll         ← 代码插件才有
    settings.json        ← 插件自己存数据时自动生成
```

`plugins` 文件夹在启动器 exe 旁边。调试时就是：

```
bin/Debug/net8.0-windows10.0.22621.0/win-x64/plugins/
```

### 即拖即用

**运行中也能拖。** 把插件文件夹复制进 `plugins/` 之后，只要让启动器窗口重新获得焦点
（点一下任务栏图标或切回来），它就会重扫目录并把新插件挂到画布上——不用重启、不用改配置。
已加载的插件不会重复加载。

源码树里的 `plugins/` 会在编译时复制到输出目录，所以也可以直接放在源码树里。

---

## 3. 声明式插件：只用 JSON

最小可用插件 = 一个 `plugin.json`。把它放进 `plugins/<你的id>/` 即可，仓库里不再附带示例插件，下面就是完整格式。

```json
{
  "id": "com.yourname.hello",
  "name": "我的第一个插件",
  "version": "1.0.0",
  "author": "你的名字",
  "description": "往主页加一张提示卡",
  "contractVersion": 1,
  "widgets": [
    {
      "id": "hello",
      "title": "提示卡",
      "titles": { "en": "Hint card" },
      "glyph": "\uE8BD",
      "width": 280,
      "height": 104,
      "body": {
        "kind": "stack",
        "orientation": "vertical",
        "spacing": 4,
        "children": [
          { "kind": "text", "text": "标题", "fontSize": 12, "weight": "semibold", "tone": "accent" },
          { "kind": "text", "text": "正文内容", "fontSize": 11, "tone": "muted" },
          { "kind": "divider" },
          { "kind": "progress", "value": 60 }
        ]
      }
    }
  ]
}
```

### 清单字段

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `id` | ✅ | 全局唯一，建议反向域名。布局和设置都靠它做键 |
| `name` | ✅ | 显示名 |
| `version` | | 语义化版本 |
| `author` / `description` | | 显示用 |
| `contractVersion` | | 编译时对应的契约版本；高于启动器的会被拒绝加载 |
| `entryAssembly` | | 代码插件的 DLL 文件名；留空 = 声明式插件 |
| `entryType` | | 实现 `ILauncherPlugin` 的完整类型名；留空则自动找 |
| `widgets` | | 声明式小组件数组 |

### UI 节点类型

`body` 是一棵 `UiNode` 树。支持这些 `kind`：

| kind | 字段 | 说明 |
| --- | --- | --- |
| `stack` | `orientation`(`vertical`/`horizontal`)、`spacing`、`children` | 容器 |
| `text` | `text`、`fontSize`、`weight`(`normal`/`semibold`/`bold`)、`tone` | 文本 |
| `icon` | `glyph`、`fontSize`、`tone` | Segoe Fluent 图标 |
| `progress` | `value`(0–100) | 进度条 |
| `button` | `text`、`command` | 按钮，`command` 对应插件声明的命令 id |
| `divider` | — | 分隔线 |
| `spacer` | `value`(像素高度) | 空白 |

`tone` 取 `text` / `muted` / `accent` / `danger`，颜色跟随启动器主题，不用自己写死色值。

未知的 `kind` 会渲染成 `[kind]` 占位，不会崩。

---

## 4. 代码插件

### 4.1 建项目

```bash
dotnet new classlib -n MyPlugin -f net8.0
cd MyPlugin
dotnet add reference <启动器目录>/LauncherVI.PluginApi/LauncherVI.PluginApi.csproj
```

> 只引用 `LauncherVI.PluginApi`，**不要**引用 `LauncherVI` 主程序或 WinUI。
> 契约层故意不依赖 WinUI：WinUI 3 无法在一个进程里加载两次，插件若绑定
> 不同版本的 Windows App SDK，会在运行时把启动器带崩。

### 4.2 写插件

```csharp
using LauncherVI.Plugins;

public sealed class MyPlugin : ILauncherPlugin, IWidgetProvider
{
    private IPluginHost? _host;

    public void Initialize(IPluginHost host)
    {
        _host = host;
        host.Log.Info("插件已就绪");
    }

    public void Shutdown() { }

    public IEnumerable<WidgetDescriptor> GetWidgets()
    {
        yield return new WidgetDescriptor
        {
            Id = "stats",
            Title = "我的统计",
            Glyph = "\uE9D2",
            PreferredWidth = 280,
            PreferredHeight = 110,
            Render = context =>
            {
                var info = context.Launcher;
                return new UiNode
                {
                    Kind = "stack",
                    Orientation = "vertical",
                    Spacing = 4,
                    Children =
                    {
                        new UiNode { Kind = "text", Text = $"仓库 {info.RepositoryCount} 个",
                                     FontSize = 15, Weight = "semibold" },
                        new UiNode { Kind = "text", Text = $"已部署 {info.DeployedCount} 个",
                                     FontSize = 11, Tone = "muted" },
                        new UiNode { Kind = "text", Text = $"存档 {info.SaveSlots.Count} 个",
                                     FontSize = 11, Tone = "muted" },
                    },
                };
            },
        };
    }
}
```

### 4.3 清单

```json
{
  "id": "com.yourname.stats",
  "name": "我的统计",
  "version": "1.0.0",
  "contractVersion": 1,
  "entryAssembly": "MyPlugin.dll",
  "entryType": "MyPlugin.MyPlugin"
}
```

`Render` 在 UI 线程上调用，必须快速返回，不要阻塞、不要做重活。
数据变化时调用 `host.RequestRefresh()` 让启动器重画。

### 4.4 构建与放置

把编译产物直接输出到插件目录：

```bash
cd plugins/com.yourname.myplugin/src
dotnet build MyPlugin.csproj -c Release -o ../     # 注意是 ../，输出到插件根
```

两个坑：

1. **不要把 `-o` 指向一个已经有旧 DLL 的目录再增量编译。** 如果第一次编译因为引用错误失败过，
   留下的空产物会被当成"最新"，后续编译直接跳过，得到一个 4 KB、没有任何类型的 DLL，
   启动器会报「找不到类型」。改完引用或怀疑产物不对时，先 `rm -rf obj bin` 再编译。
2. **插件目录里不要放 `LauncherVI.PluginApi.dll` 的副本。** 契约程序集由启动器共享，
   放副本会让插件加载到第二份接口类型，实例化时被判为"未实现契约"。
   项目文件里用：

   ```xml
   <ProjectReference Include="../../../LauncherVI.PluginApi/LauncherVI.PluginApi.csproj">
     <Private>false</Private>
     <ExcludeAssets>runtime</ExcludeAssets>
   </ProjectReference>
   ```

   编译完如果目录里还是出现了 `LauncherVI.PluginApi.*`，删掉它们。

验证加载结果：看日志 `%LOCALAPPDATA%\LauncherVI\logs\launcher.log`，应出现

```
[plugins] com.yourname.myplugin：已加载（1 个组件，0 个命令）
[plugins] 组件目录：9 个可用（2 个插件已启用）
```

---

## 5. 可用的宿主服务

`Initialize` 拿到的 `IPluginHost`：

| 成员 | 说明 |
| --- | --- |
| `Manifest` | 已校验的清单 |
| `Log` | `Info` / `Warn` / `Error`，写进启动器日志 |
| `Launcher` | 只读数据快照，见下表 |
| `RequestRefresh()` | 请求重画本插件的组件 |
| `ExecuteCommand(id)` | 触发自己声明的命令 |

`ILauncherInfo`：

| 成员 | 说明 |
| --- | --- |
| `Version` / `Language` | 启动器版本、当前语言 |
| `RepositoryCount` / `DeployedCount` | 仓库总数、已部署数 |
| `SelectedRepository` | 当前选中的仓库 id |
| `ProjectProgress` / `ProgressMilestone` | 云端档案的总体进度 |
| `SaveSlots` | 本机存档槽（`Id`/`Title`/`Modified`/`SizeBytes`/`IsActive`） |
| `ActiveJobs` | 正在跑的任务（`Id`/`Label`/`Percent`） |

`Render` 的 `IWidgetContext` 额外给：`Language`、`Text(key)`、`Settings`、`Placement`。

### 插件设置

每个插件有自己的 `IPluginSettings`，自动存到该插件目录的 `settings.json`：

```csharp
context.Settings.SetNumber("maxItems", 5);
context.Settings.Save();
double max = context.Settings.GetNumber("maxItems", 3);
```

---

## 6. 安全与隔离

- 每个插件在自己的 `AssemblyLoadContext` 里加载，依赖互不干扰。
- 契约程序集由启动器共享，所以接口类型能对得上。
- 插件构造、`Initialize`、`Render`、命令执行全部包了异常保护：**抛错只会禁用该插件并记日志，启动器继续运行**。
- 同一插件连续失败 3 次后不再重复记日志，避免刷屏。
- 启动器不联网安装插件，也不执行插件目录里的脚本 —— 插件就是它自己的 DLL/JSON。

排查问题时看启动器日志：

```
%LOCALAPPDATA%\LauncherVI\logs\launcher.log
```

搜 `[plugins]` 开头的行。

---

## 7. 主页画布

组件被添加后会出现在主页画布上，玩家可以：

**进入方式**：在主界面空白处**按住鼠标约 3 秒**（长按），画布进入编辑模式。
不需要先点某个按钮，也不需要改配置——长按就是唯一的入口。

- **拖动**：按住卡片拖，自动吸附到 8px 网格
- **改大小**：选中后拖卡片右下角，或用工具条里的 `-` / `+` 按钮按步长调整
- **透明度**：选中后工具条上的滑块（20%–100%）
- **删除**：选中后工具条上的垃圾桶
- **添加**：底部按钮栏，列出所有插件和内置组件（内置：项目进度、最新事件、工程档案、硬件监控、时钟、便签）
- **移动主界面其余部分**：欢迎语/账号区、仓库选择与启动按钮区同样可以拖动，位置一并保存
- **恢复默认**：编辑模式右上角的「恢复默认布局」
- **退出**：编辑模式右上角的「完成布局编辑」

主页的一切都会存进 `canvas.json`（组件位置、尺寸、透明度、便签文字，以及主界面各块的偏移），
下次打开直接是上次的布局，不需要重新编辑。

进入编辑模式会自动选中第一个组件，工具条立刻可用。
编辑模式会隐藏底部启动栏，长按不会误触；拖动超过 12px 会取消长按。

布局存在 `%LOCALAPPDATA%\LauncherVI\canvas.json`，可以手工编辑或备份。
文件损坏或组件所属插件被删掉时，画布显示占位提示而不是报错。

---

## 8. 自由画布就是一个插件

画布本身（`plugins/com.launcher.canvas/`）是完整的插件示例，也是仓库里最复杂的那个：它实现了
`ISurfaceProvider`，自己造界面、自己存布局。

启动器核心**不含任何画布代码**。它只做三件事：发现插件、把 `ISurfaceContext` 交出去、把返回的
`FrameworkElement` 放进主页。删掉这个插件，主页就退回固定卡片布局。

画布插件用到的东西，你自己的插件也能用：

| 能力 | 从哪里拿 |
| --- | --- |
| 主题画刷 | `context.Brush(ThemeBrushKeys.Text)` |
| 界面文案 | `context.Text("dashboardCardProgress")` |
| 仓库/进度/事件/统计 | `context.Launcher` |
| CPU/GPU/内存占用 | `context.Launcher.ReadMachineLoad()` |
| 自己的配置 | `context.Settings` |
| 布局文件放哪 | `context.DataDirectory` |
| 舞台尺寸 | `context.StageWidth` / `StageHeight` |
| 其他插件贡献的组件 | `context.Widgets` |
| 可移动的宿主元素 | `context.Movables` |

### 写一个 surface 插件

```csharp
public sealed class MyPlugin : ILauncherPlugin, ISurfaceProvider
{
    public void Initialize(IPluginHost host) { }

    public void Shutdown() { }

    public FrameworkElement? CreateSurface(ISurfaceContext context)
    {
        return new TextBlock
        {
            Text = context.Text("settings"),
            Foreground = context.Brush(ThemeBrushKeys.Text),
        };
    }
}
```

`CreateSurface` 只在 UI 线程调用一次，返回的元素归你所有：自己更新，宿主不会重建它。

### 两个必须知道的约束

1. **绝对不要在插件目录里放 WinUI 的副本**（`Microsoft.WinUI.dll`、`WinRT.Runtime.dll`、
   `Microsoft.Windows.SDK.NET.dll`、`Microsoft.Web.WebView2.*`、`*.pri`）。WinUI 一个进程只能
   加载一次；放副本会让插件拿到第二套 `FrameworkElement`，跨 DLL 的每个 cast 都失败。
   项目文件里用 `<Private>false</Private>` + `<ExcludeAssets>runtime</ExcludeAssets>` 引用契约，
   编译后把多余的 dll 删掉。启动器和宿主加载器也会拒绝从插件目录加载这些程序集。
2. **插件的 TFM 必须与启动器一致**：`net8.0-windows10.0.22621.0` + `<UseWinUI>true</UseWinUI>`。

## 9. 内置组件

启动器自己注册了这些组件，它们和插件组件的地位完全一样：

| 组件 | 内容 |
| --- | --- |
| 项目进度 | 云端档案的总体进度百分比 |
| 最新事件 | 最近一条工程动态 |
| 工程档案 | 收录项目数与本周活跃数 |
| 硬件监控 | CPU / GPU / 内存占用，三个环形进度条，绿→黄→红随占用变色 |
| 时钟 | 当前时间与日期 |
| 便签 | 自由文本，随布局一起保存 |

硬件监控每 2 秒刷新一次，只重画它自己，不会打断便签的输入。

## 10. 契约版本

`PluginContract.Version` 当前为 `1`。清单里写的 `contractVersion` 若高于启动器实现的版本，
插件会被拒绝加载并在日志里说明原因 —— 避免半加载导致的怪异行为。
