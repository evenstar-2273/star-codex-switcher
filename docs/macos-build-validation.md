# macOS 构建、验证与发布

本次新增 Apple Silicon ARM64 和 Intel x64 两种独立版本，不生成 Universal。Mac 使用原生 SwiftUI 界面，业务功能直接编译复用 Windows 的 C# 代码以及现有 Swift 账号核心，不复制另一套额度、授权或会话修复实现。

## 支持范围与状态

- 目标系统：macOS 15 或更新版本；.NET 10 当前支持的 macOS 范围以微软清单为准。`Info.plist` 和 Swift 部署目标同步设置最低版本，不宣称支持未经验证的旧系统。
- ARM64 在 Apple Silicon 主机构建，x64 在 Intel 主机构建；不通过 Rosetta 代替原生验证。每个 Mach-O（包括依赖）都检查并保留目标芯片的一份代码。
- 用户无需安装 .NET SDK、Swift 工具链或 Codex CLI；包内提供运行组件。浏览器授权、导入和本地账号管理不要求安装 Codex Desktop。实际切号和启动仍需要官方桌面应用。
- 当前开发电脑为 Windows，用户尚无可用 Mac；Mac 编译、钥匙串、原生入口和 DMG 安装由 GitHub 原生 macOS runner 验证。每次结果以[验证分支的 Actions](https://github.com/evenstar-2273/star-codex-switcher/actions/workflows/macos-validation.yml?query=branch%3Acodex%2Fmacos-validation)为准；CI 测试使用独立临时目录及合成凭据，不代表真实账号和用户机器上的交互已验收。
- 用户已授权提交、重新构建并在验证通过后发布。1.0.21 起两种 Mac DMG 与 Windows 安装包统一发布；保留历史包，不上传服务器。Mac 当前使用临时签名，未经过 Apple 公证，不配置自动更新源。

## 与 Cockpit 对照

参考 Cockpit v1.5.7 的发布流程、`process_codex_runtime.rs`、`process_codex_app_server.rs`、`codex_account_authority_sync.rs` 和 `codex_account_projection.rs`。

| 功能 | 本项目实现 |
| --- | --- |
| 两种芯片安装 | 两个原生构建任务、独立 DMG、`.app` 拖入 Applications；保留统一 bundle ID 以覆盖安装 |
| 运行组件 | Swift 原生入口；独立 helper app 内带自包含单文件 .NET 后端和 Swift Host；托管程序集嵌入后端，当前运行时的原生组件静态链接，避免散放 DLL 影响 Mac 签名；无需用户安装开发环境 |
| 切号与启动 | 按 `CODEX_HOME` 区分实例，关闭 UI 前记录所属 app-server；等待退出并核对进程身份，保留独立 CLI；通过 NSWorkspace 启动安装的官方应用 |
| 桌面应用发现 | 保留刚关闭实例的应用路径，支持系统及当前用户 Applications 目录、LaunchServices 和设置内手动选择；校验真实 `.app` 入口，不能误选命令行程序 |
| 登录存储 | 默认 `auth.json`，根据配置支持 Mac Keychain / auto；服务名 `Codex Auth`，账号键为规范化目录 SHA-256 的前 16 位；两层业务调用同一 Swift Security 实现 |
| 授权与重新授权 | 共用浏览器 OAuth、取消、同账号更新、令牌续期协调；不启动 Codex CLI 来添加账号 |
| 额度、套餐和重置卡 | 共用额度窗口、Free/订阅判断、错误分类、最早到期选择、自动重置；后台刷新不锁整个界面 |
| 项目与会话 | 共用项目归属、重复入口修复、压缩会话读取及事务恢复；SQLite 使用系统库；不合并大小写不同的 Mac 目录，不重写对话正文 |
| 导入导出 | 共用四种格式和脱敏预览；默认 Star Codex Switcher，提供复制和保存 |
| 界面 | 当前账号置顶、拖拽排序、主题、独立刷新、重新授权、重置卡列表、绿色恢复倒计时；完成弹窗 2.5 秒自动关闭 |
| 更新 | Mac 原生 Sparkle；分别配置两个芯片的 appcast、自己的更新公钥；未配置签名源的预览版不接入正式更新 |
| 正式分发检查 | Developer ID、Hardened Runtime、公证、staple、Gatekeeper 检查；使用自己的证书和密钥，不能复用 Cockpit 的发布身份 |

没有直接使用 Cockpit 的 Tauri 构建链：本项目现有核心是 Swift 与 C#，直接换用 Tauri 会引入另一套业务实现。这里复用现有业务，对照它的安装和进程管理行为适配 Mac。

## 本机构建

需要 Xcode 命令行工具、Swift 6.2 或更新版本、.NET 10 SDK、Python 3，以及下载 NuGet/Sparkle 的网络。`global.json` 固定使用稳定的 .NET 10 工具链，防止 runner 预装的新主版本意外改变打包结果。第一次 Swift 构建锁定 Sparkle 2.9.6；未使用旧项目保留的发布密钥。

```sh
# 在 Apple Silicon 主机上
python3 macos/scripts/build.py --arch arm64

# 在 Intel 主机上
python3 macos/scripts/build.py --arch x64
```

输出进入新的 `macos/artifacts/build-<arch>-<随机值>/` 目录，包含独立 DMG、SHA-256 和构建中的应用。脚本不删除旧包、不动源码、不读取真实账号用于测试、不提交或发布。

默认生成临时签名、未经过 Apple 公证的 DMG，可供用户手动安装。CI 安装与启动通过**不代表通过浏览器下载后的 Gatekeeper 检查**。用户首次打开可能需要在“系统设置 → 隐私与安全性 → 仍要打开”中允许，步骤见 [Mac 安装说明](macos-installation.txt)。两种芯片的 DMG 均附带同一份 `安装说明.txt`；是否上传 Release 仍需单独按用户发布指令执行。

`--distribution` 用于额外生成 Developer ID 签名和 Apple 公证的包，本身不是发布开关。该模式需要自己的 `MACOS_SIGNING_IDENTITY`、`MACOS_NOTARY_PROFILE`、`SPARKLE_PUBLIC_KEY`、`SPARKLE_FEED_URL`，地址分别以 `appcast-arm64.xml` / `appcast-x64.xml` 结尾。脚本完成签名、公证、staple 和 Gatekeeper 检查后才接受此类包，仍不会发布。启用自动更新还需签名更新资产、生成两份 appcast，并完成真实下载更新检查；未配置更新源的预览版使用手动下载覆盖升级。

## 验证入口

`.github/workflows/macos-validation.yml` 只由验证分支推送或手动触发，没有 Release 权限。macOS 15 分别原生编译两种架构，随后将同一安装包放到 macOS 26 对应芯片验证。

1. Apple Silicon 与 Intel 原生 runner 分别检查工具链，编译 Swift 和执行 Swift 测试。
2. 同一份 C# 业务执行授权、取消、导出、错误提示、套餐、订阅和重置卡回归。
3. Mac 专项检查 0700/0600 权限、配置目录别名、内部符号链接拒绝、空目录首次运行、SQLite 会话可见性与失败恢复、压缩对话内容保持不变。
4. 临时独立目录对应的钥匙串条目进行读写、更新与删除；不访问真实登录条目。测试后删除仅属于该测试的条目。
5. 构建 DMG，逐个检查二进制架构与动态库依赖；校验内外层签名、图标和运行组件。
6. 移除 SDK 搜索路径，并把 .NET 运行时查找位置指向空目录，在空账号目录启动真实 backend 和原生窗口，确认无 Codex CLI 时正常进入，并验证退出后无遗留账号后台进程。
7. 挂载 DMG，检查 Applications 入口及中文安装说明与下载文档一致；复制到含中文和空格的目录运行，再覆盖复制检查签名。用户数据在应用包外，覆盖安装不替换数据目录。
8. 工作流仅保存 Actions 产物，不自动发布。用户授权发布时，核验两个架构及较新 macOS 的全部任务成功后，再按下方步骤发布同一提交的产物。

## 发布入口与固定下载

1. 核对版本号、逐条编号的更新记录，以及通过全部验证的准确提交；Windows 包与两个 Mac 包使用同一版本和提交。
2. 从对应 CI 下载 DMG 和 SHA-256 文件，验证 artifact 摘要、文件摘要、版本与架构；不重新打包通过验证的 DMG。
3. 为 ARM64 和 Intel 分别复制同内容的固定名 `Star-Codex-Switcher-macos-arm64.dmg`、`Star-Codex-Switcher-macos-x64.dmg`，确认大小和摘要与各版本包一致。
4. 创建版本 tag 和草稿 Release。上传 Windows 原有四项资产、两个 Mac 版本 DMG 与对应校验文件、两个 Mac 固定名副本，以及 `macos-installation.txt`。发布说明必须写明 macOS 最低版本、芯片选择、未公证状态、手动升级方式和真实交互验证的范围。
5. 十一项资产全部上传且摘要核对通过后，才将草稿发布为 Latest。重新从公开地址下载版本包、固定名包、校验文件和 Windows 更新清单，核对大小、摘要、版本与更新明细；历史 Release 和 tag 保留。
6. 只有公开下载核验全部通过后，才清理本地交付及测试打包目录内的旧安装包和对应校验文件；保留源码、账号数据、运行组件、操作脚本与验证记录。

- [Apple Silicon 固定最新版](https://github.com/evenstar-2273/star-codex-switcher/releases/latest/download/Star-Codex-Switcher-macos-arm64.dmg)
- [Intel 固定最新版](https://github.com/evenstar-2273/star-codex-switcher/releases/latest/download/Star-Codex-Switcher-macos-x64.dmg)

后续 Latest 发布继续包含这两个固定名 DMG 和 Windows 原有固定入口，避免新增版本导致旧下载链接失效。

后续仍需在真实 Mac 上验证浏览器授权交互、系统钥匙串权限提示、安装的 Codex 退出和启动、切号后项目与会话保留、菜单栏、登录启动以及正式签名包的下载升级。这些不能用 Windows 编译或 CI 假凭据测试代替。

## 参考来源

- [Cockpit v1.5.7](https://github.com/jlcodes99/cockpit-tools/releases/tag/v1.5.7)
- [Cockpit 发布构建](https://github.com/jlcodes99/cockpit-tools/blob/v1.5.7/.github/workflows/release.yml)
- [Microsoft .NET 10 系统支持](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)
- [Microsoft macOS 分发与 JIT 签名](https://learn.microsoft.com/en-us/dotnet/core/deploying/macos)
- [Apple 应用包结构](https://developer.apple.com/documentation/bundleresources/placing-content-in-a-bundle)
- [Sparkle 集成和签名](https://sparkle-project.org/documentation/)
