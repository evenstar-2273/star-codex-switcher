# Antigravity 兼容说明

浏览器授权、导入和令牌续期均直接使用 Google OAuth。授权由本应用打开浏览器并接收本机回调，使用随机状态和 PKCE 验证。回调收到后核对 Google 邮箱，重复授权更新已有账号，保存成功后后台查询额度。取消授权会关闭本机监听。

默认桌面客户端配置、权限范围、离线授权参数以及提前 15 分钟续期的行为参考 [Cockpit Tools v1.6.2](https://github.com/jlcodes99/cockpit-tools/tree/v1.6.2)，作者为 jlcodes99 与该项目贡献者。相关来源包括 [oauth.rs](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.2/src-tauri/src/modules/oauth.rs) 和 [oauth_server.rs](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.2/src-tauri/src/modules/oauth_server.rs)。本项目将流程适配为 Windows 与 Mac 共用的 C# 实现，复用现有本机回调监听和中文页面。

1.0.27 的保留窗口与授权恢复流程参考 jlcodes99 和贡献者的 [Cockpit Tools v1.6.9 桌面后台重载](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/antigravity_service_reload.rs) 和 [授权恢复弹窗](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src/components/antigravity/AntigravityRecoveryDialog.tsx)。Codex 相关实现参考同版本的 [本地侧栏](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/ssh_server_sidebar.rs)、[切号顺序](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/codex_switch_order.rs) 与 [会话续跑](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/codex_app_enhancements/session_resume.js)。本项目适配到原生 Windows 和 Mac 界面、共享的账号服务和本机任务检测通道。

1.0.28 参考 Cockpit Tools v1.6.9 的 [Antigravity 当前登录核对](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/antigravity_active_sync.rs)、[自定义分组补齐](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/ssh_server_sidebar.rs#L129)、[自动切号范围](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/modules/codex_account_mutations_quota.rs#L1139)、[运行中切号](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src-tauri/src/commands/codex_active_switch.rs)、[逐会话续跑](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src/components/codex/CodexRecoveryResults.tsx) 和 [重新授权后继续切号](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.9/src/pages/useCodexAccountsOAuthController.ts#L1270)。本地核对仅更新已保存账号的当前标记，不从回退文件推断活跃账号。授权续切使用原账号标识并核对本次浏览器授权结果。

上游声明采用 [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh-hans)。从上游沿用和适配的内容遵循该许可，保留署名、非商业用途及相同方式共享要求。上游作者和 Google 均未为本项目背书。

原有本地记录和 Cockpit 导入数据可能不携带客户端标识，使用兼容默认值续期。显式携带不同客户端标识时会要求重新授权。桌面客户端配置与用户账号令牌分别处理，日志和界面不显示令牌或授权码。

OAuth 客户端配置通过构建环境注入，不保存为源码常量。源码构建者需设置 `STAR_ANTIGRAVITY_OAUTH_CLIENT_ID` 和 `STAR_ANTIGRAVITY_OAUTH_CLIENT_SECRET`，运行 `python scripts/prepare-antigravity-oauth.py`，生成被 Git 忽略的 `.secrets/antigravity-oauth.json`。Windows 与 Mac 从同一 JSON 生成嵌入资源；缺少配置时构建明确失败。正式 CI 使用 GitHub 加密 Secrets 提供配置，构建日志不输出配置值。发行包已包含授权所需配置，安装用户无需配置或下载 agy。

续期对照上游提前 15 分钟执行。服务暂时不可用时，仅在原访问令牌仍有超过 30 秒有效期的情况下核对身份并继续使用；明确撤销不会走此回退。`invalid_grant` 延迟 500 毫秒确认一次，取消会停止等待；授权回调最多等待 10 分钟。

Windows 桌面切号的统一会话和旧凭据槽同步参考 [antigravity_credential.rs](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.2/src-tauri/src/modules/antigravity_credential.rs)，通过系统凭据 API 更新 Antigravity 对应条目，并保留统一会话的客户端字段。Mac 继续更新 `gemini/antigravity` 钥匙串条目。切号前核对身份，写入失败按原值还原，不修改项目或对话内容。

“获取本地账号”优先读取桌面版对应的系统凭据，再按适用条件读取本地文件；Windows 存在统一登录标识但凭据已退出时，不导入旧文件中的账号。同步文件前核对原内容，失败还原时只恢复本次写入，保留其他进程的新登录。

agy 仅作为可选的官方额度查询工具，授权及令牌续期不启动 agy。没有安装、版本过低或 CLI 请求失败时，使用 HTTP 查询额度。只有用户主动点击安装工具时才会下载并校验其文件。Google 要求网页验证时保留账号状态及验证入口，验证完成后刷新恢复。

账号卡片布局和额度显示参考 [Cockpit 的账号总览](https://github.com/jlcodes99/cockpit-tools/blob/v1.6.2/src/pages/AccountsPage.tsx)。模型读数与周期额度分别处理。模型接口成功后，如果只有周期接口要求订阅，卡片保留已识别的套餐。没有可显示的周期时显示“暂无配额数据”。网页验证和授权失效仍会单独提示。

账号备注弹窗中的密码为手动填写的可选项。Windows 使用当前用户的 DPAPI，Mac 使用本机钥匙串中的应用密钥保护密码。密文与账号标识绑定，清空密码后保存或彻底删除账号会移除该记录。密码不参与授权、查询和切号，也不随账号导出。普通备注仍会随账号导出，请勿把密码写进备注正文。

服务端的客户端策略、权限范围和账号验证要求可能变化。开发测试覆盖本机回调、导入、续期、取消、网络失败和网页验证模拟。2026-12-19 使用默认授权参数匿名访问 Google，进入登录页并获得 HTTP 200，未发送账号 Cookie，也未选择账号或确认授权，真实 Google 账号端到端授权仍需验证。
