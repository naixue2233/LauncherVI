# agent.md · 界面控件开发约定

给以后动前端的人（和 AI）看的。这里只写**必须遵守的硬约定**和它们对应的真实 API，
不写设计理念。违反其中任何一条，界面上都会出现肉眼可见的不一致：

- 圆角不跟窗口风格（Win10 还留着圆角）
- 图标在 Win11 上变成实心/方框
- 换了主题色但某个面板还是旧色
- 键盘走位跳格、按 Enter 打不开
- 面板开了没声音、或连按 ESC 叠音

---

## 1. 创建按钮与容器

**用现成样式，别自己拼**：

| 用途 | 用什么 |
|---|---|
| 主界面实心按钮 | `Template="{StaticResource SolidSurfaceButtonTemplate}"` |
| 设置页卡片 | `Style="{StaticResource AppearanceCardStyle}"` |
| 设置左栏分类按钮 | `Style="{StaticResource CategoryButtonStyle}"` |
| 设置页标签文字 | `Style="{StaticResource AppearanceLabelStyle}"` |
| 设置页下拉 | `Style="{StaticResource AppearanceComboBoxStyle}"` |
| 日志页按钮 | `Style="{StaticResource SavesActionButtonStyle}"`（仓库页同名风格） |

**颜色一律从调色板取**，不要写死色值：

```csharp
SetBrush(Root.Resources, "LineBrush", _palette.Line);      // MainWindow.Appearance.cs
var line = (Brush)Root.Resources["LineBrush"];
```

调色板来源是 `LauncherPalette`，主题色由 `LauncherAppearanceSettings` 决定。
写死颜色在切换主题色（罪城粉 / 蓝调 / 用户自选）时会被漏掉。

**AutomationId 必须给**，且要稳定：

```xml
AutomationProperties.AutomationId="SettingsGeneralButton"
```

不要依赖自动生成的 `btn-xxx-1a2b`（每次运行都会变，UI 自动化会失效）。

---

## 2. 圆角：一律不写死

窗口风格切 Win10 时全局要变直角，切 Win11 恢复设计圆角。硬编码 `CornerRadius` 是
漏网的主要原因。

**XAML 里**：能不加就不加。需要卡片/按钮造型时用样式，不要逐个元素写 `CornerRadius`。
确实必须写死的（例如图标底、标记条），保持字面量即可 —— 圆角引擎会把它当"设计值"登记。

**代码里动态创建的控件**，建完立刻过一遍：

```csharp
LauncherCornerStyle.Sweep(row.Card);                 // 整棵子树
LauncherCornerStyle.Apply(badge, Border.CornerRadiusProperty, 6);  // 单个属性
```

`LauncherCornerStyle`（`src/MainWindow/LauncherCornerStyle.cs`）只登记**设计值**，
Win11 切回来靠这张表还原；主题资源与 `TemplateBinding` 驱动的元素不进表，跟着
`ControlCornerRadius` / `OverlayCornerRadius` 走。

**弹出层**（Popup / Flyout / 覆盖层）不在主可视树上，要在打开时补一次：
参考 `MainWindow.Tasks.cs` 里 `SyncCornerRadiiAfterLayout(ParamsFlyout)`、
`MainWindow.Themes.cs` 的 `DropDownOpened` 补扫。

---

## 3. 图标字体

```xml
<FontIcon Glyph="&#xE713;" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" FontSize="21" />
```

- **必须**写这个带回退的字体栈，不要写死 `Segoe MDL2 Assets`
- 运行时会按窗口风格覆盖：Win11 → Fluent Icons，Win10 → 纯 MDL2
- **要"两种风格看起来一致"的图标**（例如存档图标，同一码位在 Fluent 里是实心），
  加 `Tag="KeepLegacyIconFont"`，表示不要跟随窗口风格：

```xml
<FontIcon x:Name="SavesIcon" Glyph="&#xE8B7" FontFamily="Segoe MDL2 Assets"
          Tag="KeepLegacyIconFont" />
```

---

## 4. 音效接入

面板不自己播声音，只发事件，由主窗口统一播：

```csharp
// 面板侧
public event EventHandler<string>? SoundRequested;
SoundRequested?.Invoke(this, "selected");

// 主窗口侧（已接好，新增面板照抄一行）
ParamsFlyout.SoundRequested += (_, id) => PlayThemeSound(id);
```

**action id 语义**（`src/Theme/LauncherThemeSoundPlayer.cs` 的 `FindSound`）：

| id | 用在哪 |
|---|---|
| `selected` | 按下/点击，**含一级进二级** |
| `select` | 同层内移动选中项 |
| `progress` | 拖动进度 |
| `back` | 返回 / 关闭 / ESC |
| `toggle` | 开关 |

规则：

- 换层：一级 → 二级用 `selected`，二级 → 一级用 `back`
- 不要在同一次交互里叠发两声音效
- 面板已在关闭中时不要再发（连按 ESC 不许叠音）
- 确认/提交类操作不套 `back`

---

## 5. 键盘与焦点

**主界面**的走位是登记制的：

```csharp
_spatialControls.AddRange(new Control[] { GreetingAvatarButton, RepositoryPicker,
    SettingsButton, LaunchButton, ForceStopButton, ParamsButton });
_mainFocusFrost.Attach(control);        // 焦点霜化，否则键盘焦点没视觉
```

新增可聚焦控件要同时做三件事，少一件就会跳格或没焦点框：

1. 加进 `_spatialControls`
2. `_mainFocusFrost.Attach(...)`
3. 需要特例走向时在 `FindSpatialNeighbor` 里显式返回（例如快捷栏关闭时
   「一键部署 ← 设置 ← 账号」这条链）

**面板**打开后要把焦点交给第一个可操作项，且必须延后到布局之后
（刚撕掉 `Collapsed` 的元素立刻 `Focus` 会被丢掉）：

```csharp
DeferFocus(SearchToggle, FocusState.Programmatic);   // LauncherRepositoryPickerPanel
```

**Enter 打开**：自定义 `ControlTemplate` 的按钮要自己处理 `KeyDown`，不要指望
默认行为；处理完把 `args.Handled = true`，否则同一个键会被下层再消费一次。

**返回键**：二级页面先回一级，再退出（见 `SettingsPane.ShowCategoryList()`）。
不要一步退到底。

---

## 6. 文案本地化

四条语言表都要加：`launcher-strings.json` 的 `zh-CN` / `en` / `ja` / `zh-Hant`，
键名风格跟随现有前缀（`settingsXxx` / `appearanceXxx` / `repositoryXxx` / `consoleXxx`）。

改完**必须重压内嵌资源**，否则界面显示的是原始键名：

```powershell
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
```

`Resources/compiled/*.gz` 是内嵌资源，是要提交的（不是构建产物）。

---

## 7. 提交前自检

```
dotnet build LauncherVI.csproj -c Debug            # 0 error 0 warning
dotnet run --project tests/repository-builds/RepositoryBuildChecks.csproj -c Debug
dotnet run --project tests/adapter-contract/AdapterContractChecks.csproj -c Debug
pwsh -NoProfile -File tools/Compress-Resources.ps1 -Root "."
```

然后真机看一眼：**Win11 与 Win10 各切一次**，确认这张表里没有一项是坏的：

| 检查项 | 期望 |
|---|---|
| 圆角 | Win10 全直角，切回 Win11 恢复设计圆角 |
| 图标 | 两个风格都不出现方框/实心错位 |
| 主题色 | 换成罪城粉/其它预设，面板颜色跟着变 |
| 键盘 | Tab/方向键不跳格，Enter 能打开，ESC 能退一层 |
| 音效 | 按下有声、返回有声，连按 ESC 不叠音 |

---

## 8. 版本号规则

三处数字必须对得上，别凭感觉填：

| 位置 | 取值 | 例子 |
|---|---|---|
| `<Version>` / `<InformationalVersion>` | 发布标签 | `0.2.0-alpha.1` |
| `<AssemblyVersion>` / `<FileVersion>` | 四段内部版本 | `0.2.0.1` |
| 清单 `version` / 包文件名 | 与 `FileVersion` 一致 | `0.2.0.1` |

**映射规则（`Updates/UpdateVersion.MapReleaseLabel`）**：

```
X.Y.Z-alpha.N  →  X.Y.Z.N
X.Y.Z-rc.N     →  X.Y.Z.N
X.Y.Z-alpha    →  X.Y.Z.1     （不写序号按 1）
```

第四段就是预发布序号本身，**不区分 alpha / rc**。所以：

- 出包时标签 `0.2.0-alpha.1` 对应的四段版本一律是 `0.2.0.1`，不用心算
- 下一个预发布 → `0.2.0-alpha.2` / `0.2.0.2`，依次递增
- 更新客户端靠这个比较：清单标签先归一成四段，再和本机 `FileVersion` 比

出包命令（`-Version` 必须给**四段**版本，因为更新包的包名要匹配
`LauncherVI-[四段].zip`，更新助手会按这个正则校验）：

```powershell
pwsh -File tools\build-installer.ps1 -Version 0.2.0.1
pwsh -File tools\publish-update.ps1 -Version 0.2.0.1 -Channel alpha -Proxy http://127.0.0.1:7890
pwsh -File tools\sync-gtahub.ps1 -Action release -Version 0.2.0.1 -Prerelease -ChangelogFile <说明.md>
```

GitHub / gtahub 的 release 标签用**发布标签**：`v0.2.0-alpha.1`。
---

## 9. 运行时依赖：能不变就不变（铁律）

启动器是**框架依赖**发布的：.NET 与 Windows App Runtime 装在用户机器上，不随包分发。
所以这两样一旦变动，老用户升级后可能直接起不来，得先去补装运行时。

因此：

- **不要为了尝鲜升级 .NET**：现在是 `net8.0-windows10.0.22621.0`，保持 8。测试工程也不许写 `net9.0`
  （`Updates/test/UpdateChecks.csproj` 原来写的就是 net9.0，本机 SDK 跑不了，已对齐回 8.0）
- **Windows App SDK 版本按需不动**：`Microsoft.WindowsAppSDK` 现在钉在 `1.8.260710003`，
  它要求的运行库下限是 `8000.921.1539.0` —— 这是官方 `aka.ms/.../latest` 真正能装到的版本。
  往上跳会让「安装器补齐运行时」补不上，出现装完还弹「缺运行时」
- 真要动，必须先确认：**官方安装包能装到对应版本**、`bootstrap/Prereq` 的下限跟着改、
  老用户不需要手动装任何东西
- 只在两种情况下允许动手：安全修复，或者当前运行时确实装不上（后者要把新版本一起验证）

同理，`bootstrap/Prereq` 里的运行时下载地址也别随便换：优先直链，
`aka.ms/.../latest` 只作兜底（它曾经长期指向旧包，装出来的 DDLM 版本不够）。
---

## 10. 发版流程（推包）

三个地方要同时更新：**R2（更新源）、GitHub、gtahub**。少一处就会出现“有的用户收得到更新、有的收不到”。

### 10.1 改版本号

按第 8 节：标签 `0.2.0-alpha.2` ⇔ 四段 `0.2.0.2`。三个文件一起改：

```
LauncherVI.csproj                      Version / AssemblyVersion / FileVersion / InformationalVersion
bootstrap/Prereq/LauncherVI.Prereq.csproj   Version
```

### 10.2 出包

```powershell
# 必须先杀进程，否则 bin 被锁（MSB3027）
Get-Process LauncherVI -ErrorAction SilentlyContinue | Stop-Process -Force

# build-installer 里调用的是 `dotnet`，不设 DOTNET_ROOT/PATH 会找不到 SDK
$env:DOTNET_ROOT="G:\DeepSeek DSH\.tools\dotnet"
$env:NUGET_PACKAGES="G:\DeepSeek DSH\.nuget-packages"
$env:PATH="$env:DOTNET_ROOT;$env:PATH"

pwsh -File tools\build-installer.ps1 -Version 0.2.0.2
```

产物（`.preview\publish\` 下）：

```
setup\LauncherVI-Setup-0.2.0.2.exe
feed\LauncherVI-0.2.0.2.zip          更新包，根目录必须是 LauncherVI.exe
feed\manifest.json                   已签名清单
```

### 10.3 发到 R2（更新源）

```powershell
pwsh -File tools\publish-update.ps1 -Version 0.2.0.2 -Channel alpha -Proxy http://127.0.0.1:7890
```

它会：

1. 传 `launcher/packages/LauncherVI-0.2.0.2.zip` + 两个清单
2. 传 `launcher/setup/LauncherVI-Setup-0.2.0.2.exe`，**并且**写一份固定链接 `LauncherVI-Setup-latest.exe`
3. **清掉旧版本**：`packages/` 只留当前 zip，`setup/` 只留当前 exe 与 latest
4. 校验公网可读 + 包长度

发完确认 `manifest.json` 里的 `sha256` 与本地 zip 一致（脚本会打印，别跳过）。

### 10.4 GitHub release

**标签用发布标签，附件名用四段版本** —— 更新助手的包名正则是四段，附件名不能带 `-alpha`：

```powershell
gh release create "v0.2.0-alpha.2" `
  --title "Launcher VI 0.2.0-alpha.2" `
  --notes-file .preview\release-notes-0.2.0.2.md `
  --prerelease --target main `
  .preview\publish\setup\LauncherVI-Setup-0.2.0.2.exe `
  .preview\publish\feed\LauncherVI-0.2.0.2.zip `
  .preview\publish\feed\manifest.json
```

### 10.5 gtahub

先 mirror（把 main 与 tag 推过去），再建 release：

```powershell
pwsh -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890
pwsh -File tools\sync-gtahub.ps1 -Action release -Version 0.2.0.2 -Label 0.2.0-alpha.2 `
     -Prerelease -ChangelogFile .preview\release-notes-0.2.0.2.md -Proxy http://127.0.0.1:7890
```

`-Version` 管包名，`-Label` 管 tag 与标题。**tag 是 gh 那边创建的，本地没有** —— mirror 前先 `git fetch --tags`，否则推不过去。

### 10.6 踩过的坑

| 现象 | 原因 / 处理 |
|---|---|
| `MSB3027 文件被 LauncherVI(N) 锁定` | 启动器还开着，先杀进程再构建 |
| `sdk-not-found` / `NETSDK1045` | 没设 `DOTNET_ROOT` 与 `PATH`，脚本里调的是裸 `dotnet` |
| gtahub 返回 **HTTP 503 Maintenance** | 站点维护，不是我们的问题；过一会儿重试，GitHub 那边不受影响 |
| drift：R2 与 GitHub 附件字节不同 | 重新 build 会让 zip 字节变化。**以 R2 为准**（更新走 R2），GitHub/gtahub 附件需要重新上传（`gh release delete-asset` 后 `--clobber`） |
| `launcher-strings.json.gz` 冲突 | 二进制资源不手工合并，跑 `tools\Compress-Resources.ps1 -Root "."` 重新生成 |
| `.preview\publish\setup` 里的安装包忽然没了 | 有脚本/清理把它当临时文件删了。出包后立刻发版，别隔太久 |

### 10.7 发版后自检

1. R2：`manifest.json` 的 `version` / `sha256` 与本地一致；`packages/` 与 `setup/` 只剩当前版本
2. 老版本启动器点「检查更新」能收到（清单版本大于本机 `FileVersion`）
3. 装完版本角标显示发布标签（`0.2.0-alpha.2`），不是四段
4. GitHub 与 gtahub 的 release 附件齐全（exe / zip / manifest）
5. 群里公告的下载链接用 `LauncherVI-Setup-latest.exe`，不要贴带版本号的那条
---

## 11. 仓库维护：端口 EXE 发布到 Cloudflare R2

这一节管的是**端口仓库**（`TrustNo1/Darner`、`ReTerryDavis/ReVIctory` 这些）的制品发布，
和启动器自己的发版（第 10 节）是两条线。凭据不写进仓库文件：Cloudflare API token 从
环境变量 `CLOUDFLARE_API_TOKEN` 取（本机在 `token.txt`），SSH 用
`.server-access/port-tracker-vps-ed25519`。

### 11.1 数据在哪

| 东西 | 位置 |
|---|---|
| 线上索引 | `/srv/launcher-api/repos.json` |
| 母版副本 | `/root/GTAVI WEB/launcher_repo/repos.json` |
| 制品 | Cloudflare R2 桶 `launcher-assets`，公开域 `https://dl.ramirinko.top/<objectKey>` |
| 对象键 | `<RepoDir>/<版本>/<文件名>` |
| 站点 | `/opt/port-tracker/current`（`port-tracker.service`），`current` 是 `releases/` 里的软链；**目录改动按 mtime 自动重读，不用重启** |
| 仓库里的 `data/launcher-catalog` | **旧快照，不能当线上真源** |

两份 `repos.json` 必须同时改，改完回读。

### 11.2 推包（不需要 S3 凭据，也不需要 wrangler）

```powershell
curl.exe -X PUT --upload-file <exe> `
  -H "Authorization: Bearer $env:CLOUDFLARE_API_TOKEN" `
  -H "Content-Type: application/octet-stream" `
  -H "Content-Disposition: attachment; filename=<文件名>" `
  -H "Cache-Control: public, max-age=31536000, immutable" `
  "https://api.cloudflare.com/client/v4/accounts/<ACCOUNT>/r2/buckets/launcher-assets/objects/<objectKey>"
```

- 返回的 `etag` 就是对象 MD5，和本地 `Get-FileHash -Algorithm MD5` 对上才算传好
- 这四个头会存成对象元数据，**传完改不了，只能重传**
- VPS 到 R2 的 S3 端点握手失败，别走 S3；从本机经 `7890` 代理传，实测 5 MB/s

### 11.3 契约字段

- 每个 `executable` 写 `storage: "r2"`、`objectKey`、`publicUrl`，`storagePath` 留着当回滚
- `launch.arguments` 必须和二进制真实子命令一致：victory 系是
  `run {gameDir}/game_scarlett_master.exe --execute`（**没有 `play`**），Darner 才有 `preload` / `play`
- 环境变量前缀先对二进制 `strings` 实测（`VICTORY_*` / `JAXE_*` / `LEONIDA_*`），不要猜
- **布尔开关别用 `type: "boolean"`**：Leonida 的读法是「值不等于 `0` 就算开」，`false` 也会被当成开。
  改用 `select` + 选项 `["1","0"]`
- `shaderCache.precompile.arguments` **不要写 `--jobs {jobs}`**：老启动器不会摘空占位符，
  会剩一个裸 `--jobs`，clap 直接 exit 2
- 想要管线预热：`launch.environment` 加 `<前缀>_PIPELINE_BOOK=1`，否则端口从不写
  `known-pipelines.bin`，预热永远空转
- 可选组件 `extras[].source` 让启动器代下（走它自己的代理 / 断点续传 / SHA-256），
  `command` 保留做兜底；`sizeBytes` 要填真实值，它是上限核对

### 11.4 发布后必验

```powershell
# 期望 302 指向 dl.ramirinko.top
curl.exe -sS -o NUL -D - "https://console.vi.ramirinko.top/api/launcher/downloads/<assetId>"

# 期望 206
curl.exe -sS -r 0-65535 -o NUL "https://console.vi.ramirinko.top/api/launcher/downloads/<assetId>"
```

再整包下载一次，SHA-256 与目录登记值比对。

### 11.5 坑

- 另一个会话会用 `-contract` 后缀的备份重写 `repos.json`，刚写的字段会被抹掉；
  **改完立刻回读**，必要时重铺
- 图标只认 `https://vi.ramirinko.top/assets/repo-icons/<owner>.png`；给别的地址会回落到
  头像接口并 404
- 汉化只有带 `locales/` 的仓库能做（Darner）；victory 系（ReVIctory、VIda、Mandy、jaxe、foxhound）
  没有 i18n，界面文字只能等上游