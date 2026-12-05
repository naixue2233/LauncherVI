# Launcher VI 更新客户端

独立项目：LauncherVI.Updates.csproj，命名空间 LauncherVI.Updates。宿主如选用 ProjectReference，须在主工程排除 Updates/**/*.cs 的默认编译项；不要重复编译或引用。客户端默认禁重定向、不带会话 Cookie；实际节点地址和 RSA 公钥必须是发行版的可信配置，不可来自网络或普通用户偏好。

1. 构造 UpdateFeedClient(publicKeyPem, "stable", [preferredUri, fallbackUri])。节点 URI 必须是 HTTPS，路径为 /api/launcher/updates/stable/latest。
2. 清单、程序集 FileVersion 和版本比较统一使用严格四段数值版本 `major.minor.build.revision`；预发布序号作为第四段，省略或为 0 时取 1。映射示例：`0.1.0-alpha.1` → `0.1.0.1`、`0.1.0-rc.1` → `0.1.0.1`、`0.1.2-alpha` → `0.1.2.1`、`0.1.2-rc` → `0.1.2.1`。`CheckAsync(installedVersion, ct)` 返回首个验签通过且四段数值严格较新的 UpdateRelease；若至少有一个可信清单但均无更新，返回 null；全不可用则报错。
3. DownloadVerifiedAsync(release, stagingDirectory, ct) 下载到受当前用户保护、与安装目录分离的工作目录；主包失败后可回退另一节点。下载与应用均核对签名绑定的文件长度和 SHA-256。
4. 宿主把 ExportSignedManifest() 的字节、release.FeedUri、已下载 ZIP 路径传给**从安装目录外运行**的受信任更新辅助进程；辅助进程使用相同内置公钥、源与通道，调用 VerifyConfiguredEnvelope(bytes, feedUri)。主进程及 info-host 等占用安装目录的进程应先退出。辅助进程调用 ApplyZipAsync(release, zipPath, installDirectory, installedVersion, confirmNewVersionStartedAsync, ct)。参数 installedVersion 必须由可信宿主从原安装确定，不能由远端提供。
5. 回调须启动新 exe，等待宿主自定义的有界健康握手（不要仅用 Process.Start 成功判断）。失败、异常或取消时，回调须先停止新进程并等待其释放 Windows 文件句柄，再返回 false 或抛出。事务返回旧版备份路径；不要在首次握手后立刻删除。若回滚被文件占用阻止，错误中保留原版目录；关闭占用进程后由运维恢复。仅对专用应用目录使用；账号、设置和用户数据不得存放在被替换的目录。

更新助手已接入设置页更新流程。发行包内只交付其 apphost、托管入口、依赖描述和 `LauncherVI.UpdateHelper.files`；.NET 文件与主程序位于同一目录。更新前按构建生成的清单把助手运行环境复制到安装目录以外的独立位置，不从远端另下助手。临时空间不足时停止，不先退出或删除当前安装。启动器健康确认和回滚逻辑保持独立于新包。仍不承诺停电时无缝恢复：目录切换之间存在很短的无安装目录窗口，旧版本备份保留以便恢复。

专项验证：在 Windows 上对刚发布的 x64 包运行 `tests/shared-updater/Run-Checks.ps1 -Dist <包目录>`（不打开 Launcher UI）。原有更新清单/签名测试仍可用 .NET 9 SDK 运行 `dotnet run --project Updates/test/UpdateChecks.csproj -- <项目内专用临时目录>`。

通过 127.0.0.1:7890 查阅 [Velopack](https://github.com/velopack/velopack) 的安装、更新和重启边界，并参考本机 Dafeiyu-Go 的 UpdateMetadataReader、UpdateSupport、InstallerUpdateService。未引入 Velopack 包，也未复用 Dafeiyu-Go 的未签名回退路径。
