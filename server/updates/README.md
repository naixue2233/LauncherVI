# Launcher VI 双节点更新服务

独立、只读的 Node.js 服务。香港和大陆各运行相同代码，分别通过已批准的 HTTPS 反代转发到回环端口（默认 127.0.0.1:8790）。仅公开 GET/HEAD /api/launcher/updates/stable/latest 和 /api/launcher/updates/stable/packages/LauncherVI-<version>.zip；不提供上传、执行、更新指令或管理 API。服务使用 UPDATE_DATA_DIR=<dedicated-feed-root>/current 和 UPDATE_MANIFEST_PUBLIC_KEY_FILE=<trusted-SPKI-public-PEM>；不读签名私钥，也不访问账号或网站数据。反代应关闭重定向、路径改写、压缩和缓存，并限制同来源并发。只使用仍受支持的 Node.js 版本。

## 版本规则

清单的 `version`、`packageFile` 与 Windows `FileVersion` 都使用四段数字 `major.minor.build.revision`，每段为非负 `Int32` 且没有前导零。`node publish.js` 同时接受 alpha/rc 标签并映射为数值版本：`0.1.0-alpha.1` → `0.1.0.1`、`0.1.0-rc.1` → `0.1.0.1`、`0.1.2-alpha` → `0.1.2.1`、`0.1.2-rc` → `0.1.2.1`。同一个四段版本只能签发一份包。

## 制备发布包

在受保护的签名环境中提供专用私钥路径 UPDATE_SIGNING_KEY_FILE，执行 node publish.js <package.zip> <new-output-directory> <release-version> stable。ZIP 根应有 LauncherVI.exe，包含自包含的应用程序目录，不包含用户数据。工具只创建全新的输出目录，不覆盖现有版本。不得给同一版本重签不同 ZIP；需要修复时递增版本。签发的 JSON 封装原始 payload 和 RSA-PSS/SHA-256 签名（32 字节 salt），payload 绑定 schema、通道、版本、文件名、大小、哈希、签发时间。清单以 90 天为有效窗口，可对**同一包**续签；应在到期前续签。两端上传同一份经过验证的清单与包。包校验独立于 HTTPS；反代或节点无签发权。

## 双节点发布（仅交付脚本，本次不执行）

网站维护手册里的 SSH overlay 是既有网站服务流程，不是 Launcher 更新节点的部署配置。没有确认更新服务的独立主机映射、目录和路由，不猜测值；deployment.example.json 是填写模板。用现有受控 SSH 配置与已核对的 known_hosts；脚本不读或打印任何私钥。每个节点须先由管理员专门预配置好目录、稳定通道基线、回环服务和 HTTPS 路由。current 必须是指向该根目录下 releases/<id> 的符号链接；旧版发布目录必须保留。需要 GNU/Linux 的 flock、coreutils、curl 和 OpenSSH。脚本不做首次引导，不改服务、反代或共享站点目录。

从本目录执行：pwsh -File ./deploy.ps1 -ConfigPath ./deployment.local.json -Node hong-kong -ReleaseDirectory <bundle> -PublicKeyFile <public-pem>。不带 -Apply 仅本地验签/验包并只读核对远端基线；mainland 独立执行同样预检。明确批准后才能分别使用 -Apply。脚本先核对基线并保存旧版的绝对路径备份链接，精确上传两个文件；锁内再次核对基线与两份文件的哈希，随后原子切换 current。公开入口健康校验失败时尝试恢复旧链接。SSH 中断时不要直接重试，先以只读方式核对 current 与备份；若需人工恢复，在同一把部署锁下核对现行版本再把 current 原子切回备份链接指向。确认两节点稳定后再按运维保留策略回收旧目录和未激活的 incoming。

定向测试：node --test test/update-feed.test.js；pwsh -File ./test/deploy-plan.test.ps1（模拟 SSH/SCP，不联网）。生产节点未连接、未部署、未重启。
