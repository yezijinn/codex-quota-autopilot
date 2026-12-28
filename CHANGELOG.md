# Changelog

本项目变更记录遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 规范，版本号遵循 [Semantic Versioning](https://semver.org/lang/zh-CN/)。

## [3.0.0] - 2026-12-29

### Changed
- **全面重构为纯 Codex CLI 精简版（彻底告别桌面端与 WinRT OCR）**：
  - 自动续跑引擎改由 `CliAutopilotEngine` 直接调用原生 `codex exec --json -C <项目目录> -`（通过 UTF-8 标准输入传递 `continue.txt`），不再截屏、不再抢焦点、不再模拟键鼠点击、不再强杀/重启桌面端。
  - **每账号独立 `CODEX_HOME` 隔离**：每个账号在 `%APPDATA%\CodexQuotaAutopilot\homes\<AccountId>\` 下拥有独立 `auth.json`、`installation_id` 与 `sessions`，绝不覆盖全局 `~/.codex/auth.json`，切换账号时强制新开隔离会话，彻底消除跨账号会话与指纹串号。
  - **取消后台每 3 分钟全账号齐步联网轮询**：启动与 30 秒本地定时均采用零网络读取（直接读取各独立 `CODEX_HOME/sessions` 与 `~/.codex/sessions` 的最新 `rate_limits` 与今日统计）；联网查询仅在手动点击「刷新」时串行错峰（600ms）执行。
  - 更新 `User-Agent` 为 `codex_cli_rs/0.180.0` 并补齐 `originator: codex_cli_rs` 请求头；修复 `SyncLiveAuthPairLocked` 在 `NeedsReauth` 状态下回填失效 `AccessToken` 的瑕疵。
  - 构建脚本 `build.bat` 移除所有 WinRT / WinMD 编译依赖，编译更轻量纯粹。

### Added
- **`token_revoked` 立即熔断停机保护**：一旦 CLI 返回 `token_revoked` / `401 Unauthorized` / `refresh token was revoked`，立即标记该账号 `NeedsReauth`、告警并**停止自动续跑**，绝不自动切向下一个健康账号造成连环掉号。
- **单账号独立代理与全局代理支持**：可在设置面板为单个账号或全局配置 `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY`，自动注入 `codex.exe` 子进程与手动额度查询。
- **一键「终端」按钮**：直接打开已预加载当前账号独立 `CODEX_HOME`、独立代理并自动 `cd` 到目标项目目录的交互式 Codex CLI PowerShell 窗口。
- 扩展 `--test-account-ops` 至 **18 项全隔离模拟测试**，新增独立 `CODEX_HOME` 隔离验证、CLI `token_revoked` 熔断停机验证与正常 5h 额度耗尽后跨账号独立隔离切换验证。

### Removed
- 移除 `src/WinRtOcr.cs`、`src/CodexDesktop.cs` 与旧版桌面 OCR `src/AutoContinueEngine.cs`。

## [2.2.0] - 2026-12-28

### Fixed
- **消除陈旧快照覆盖与令牌竞态**：`CodexQuotaClient.FetchOne` 更新套餐标签改为 `UpdatePlanOnly`；`CodexOAuthClient.EnsureFreshAccessToken` 改用基于旧 `refresh_token` 的 CAS 原子提交（`CommitRefreshedTokens`）；`SyncFromLiveAuth` 与 `ReplaceAccountTokens` 统一纳入单账号锁与跨进程凭据互斥锁。
- **消除缺失/相等时间戳下的盲目覆盖**：`SyncLiveAuthPairLocked` 仅在双方均具备有效 `last_refresh` 时间戳时按先后顺序同步或写回，时间缺失或相等但 `refresh_token` 不同时视作歧义并保持双方原样。
- **强化切号事务安全性**：`ActivateAccount` 增加切换前状态校验（拒绝 `HasRevertedWorkspace` 异常副本）、原 `auth.json` 字节备份、写后回读全字段校验（邮箱、Workspace ID、`access_token`、`refresh_token`）及失败自动回滚。
- **加固账号库持久化**：`SaveLocked` 改用 `File.Replace` 原子替换并保留 `accounts.dat.bak`；`LoadLocked` 在主文件缺失或损坏时自动从 `.bak` 恢复。
- **修复多工作区同邮箱冷却与切号并发**：`AutoContinueEngine` 冷却键改为按 `AccountId` 隔离，`WaitUntilExhausted` 改用 `IsSameAccount` 判等；`QuotaForm` 新增 `switchGate` 互斥闸门防止手动与自动切号并发。

### Added
- **单实例保护与跨进程凭据互斥锁**：防止双开导致并发刷新同一 `refresh_token`；二次启动自动激活已有窗口。
- **后台跳过 Free 账号联网轮询**：仅在手动点击「刷新」时重新检查 `Free` 账号是否已升级。
- **15 项严格对抗性模拟测试（`--test-account-ops`）**：内置本地单次使用令牌 Mock OAuth/WHAM 服务器，全隔离沙箱覆盖并发刷新风暴、跨账号串行化、磁盘轮换恢复、歧义时间戳防覆盖、跨工作区劫持拦截、CAS 防陈旧提交、`.bak` 损坏恢复、切号写后校验与回滚以及跨进程重载一致性。

## [2.1.1] - 2026-12-28

### Fixed
- **浏览器登录回调加固**：从 `HttpListener` 切换为无需管理员权限的 `TcpListener(127.0.0.1, 1455)`，兼容 `/auth/callback` 与 `/auth/callback/`，支持点击「取消登录」即时中断并释放 1455 端口。
- **AccountId 稳定性与退避清理**：`UpsertLocked` 命中已有账号时保留原 `AccountId`；添加、重新登录、导入、删除后立即清理对应退避状态与缓存，并在 `ReplaceAccountTokens` 时同步回写当前活跃 `~/.codex/auth.json`。
- **界面即时刷新与套餐解析**：设置保存/变更账号后跳过 10 秒防抖强制补刷；导入和登录自动解析 `Plan` 套餐标签；扩大账号状态提示区为两行高度。

### Added
- **自动排除不可用账号（含免费账号视作无额度）**：自动续跑/切号统一排除失效、报错、`Free` 免费账号、5 小时或每周额度耗尽及冷却中账号，仅在健康可用账号中选择最快重置的一个；看板中 `Free` 账号明确显示「免费账号（无额度）」。
- 新增 `--test-account-ops` 沙箱端到端自检参数，覆盖 1455 回调、4 个账号管理按钮核心路径与自动排除逻辑。

## [2.1.0] - 2026-12-28

### Added
- **防风控与令牌轮换防撞毁加固**（对齐最新 `cc-switch 4.0.64` 与 `codex-account-switcher` 机制）：
  - 新增跨账号全局串行令牌刷新锁（`GlobalRefreshNetworkLock` + 刷新间隔 `400ms`）与单账号独占刷新锁，杜绝同一账号并发刷新触发 OpenAI `refresh_token_reused`。
  - 刷新成功后双向原子回写 `~/.codex/auth.json`，并自动向同用户且持有同一旧 `refresh_token` 的其他 workspace 副本同步新令牌。
  - 新增 `NeedsReauth` 持久化熔断状态：被 OpenAI 永久拒绝（HTTP 401 / `invalid_grant` / `refresh_token_expired` / `refresh_token_reused` / `refresh_token_invalidated`）且磁盘无更新一代时，立即清空失效 `access_token` 并停止后续后台请求。
  - 新增拒绝跨 Workspace 刷新覆盖保护：刷新响应返回不同 `chatgpt_account_id` 时拒绝写回原账号，防止账号串号或生成重复账号。
  - 新增 CC Switch 进程共存检测：检测到 `cc-switch` 正在运行时自动暂停后台 OAuth 令牌刷新并在状态栏提示。
  - 新增本地 `~/.codex/sessions` 最新 `rate_limits` 零请求读取：看板每 30 秒通过本地日志刷新活跃账号额度，网络轮询放缓至每 3 分钟一次（手动刷新加 10 秒防抖）。
  - 「设置与账号管理」新增 **重新登录选中** 按钮，支持浏览器 PKCE 登录后原位修复失效账号。

### Changed
- 额度查询并发从全账号同时并发改为最多 2 并发 + 350ms 错峰，并加入 HTTP 429/5xx 指数退避（5m → 15m → 30m）与非活跃账号 401 六小时冷却。
- 严格区分 `(Email + ChatGptAccountId)` 身份匹配；`SyncFromLiveAuth` 不再静默把未托管的临时账号自动追加进列表。
- 切号顺序修正为：**先停止 Codex 客户端 → 再回读同步刚退出账号令牌 → 再原子写入目标 `auth.json` → 延时 2 秒重启 Codex**。

## [2.0.1] - 2026-12-28

### Changed
- 今日统计第一项文案精简为「今天消耗」（保留中文单位「亿」，数字无千位逗号），成本改为固定按 **每百万 Token 折合人民币 ¥13.40** 计价（`CostUsd` 按固定倍率 `6.68` 折算）。
- 精简 `CodexSessionStats.cs`，移除不再使用的分模型/分档位估算表。

### Added
- 程序关闭时弹出暗色确认弹框（`确定关闭` / `取消`），自动续跑运行中时额外提示停止风险。

## [2.0.0] - 2026-12-28

### Added
- 完全独立的单文件 Windows 桌面程序 `CodexQuotaAutopilot.exe`，不再依赖 CC Switch、Python、RapidOCR 或 pyautogui。
- 直连 OpenAI OAuth (`https://auth.openai.com/oauth/token`) 自动刷新令牌，并并行查询 `https://chatgpt.com/backend-api/wham/usage` 获取实时准确的 5 小时 / 每周额度与重置时间。
- 内置账号管理对话框：支持浏览器 PKCE 登录（`http://localhost:1455/auth/callback`）、导入当前 `~/.codex/auth.json`、删除账号；凭据使用 Windows DPAPI 加密存储于 `%APPDATA%\CodexQuotaAutopilot\accounts.dat`。
- 内置离线 WinRT OCR（`Windows.Media.Ocr`，`zh-Hans-CN`）+ Win32 `PrintWindow` 与键鼠模拟，完整集成 4 步自动续跑与自动切号状态机（含 2x 双三次插值放大与中文拆字容错）。
- 本地今日统计：直接扫描 `~/.codex/sessions/YYYY/MM/DD/*.jsonl` 计算今日消耗 Tokens（亿）、缓存命中率、请求数及人民币估算成本（倍率 `6.68`）。
- 底部集成实时自动化日志区与倒计时状态栏。
- 新增 `config.example.json`、`continue.example.txt` 模板、`.gitattributes`、完整 GNU GPL-3.0 `LICENSE` 与 `CHANGELOG.md`。

### Changed
- 正式更名为 **CodexQuotaAutopilot**，数据目录迁移至 `%APPDATA%\CodexQuotaAutopilot\`（首次启动自动从旧目录迁移）。
- 切号前先回读同步 `~/.codex/auth.json` 最新令牌，防止丢失 Codex 客户端轮换后的 Refresh Token。
- 构建脚本 `build.bat` 启用 `/optimize+` 发布优化，签名密码环境变量统一为 `CQA_SIGN_PASSWORD`。

### Fixed
- 修复从第三方界面抓取导致的 5 小时已用/剩余百分比滞后与重置时间错配问题。
- 修复 `QuotaForm` 关闭时 `Timer` 与 `Font` GDI 资源未显式释放的问题。
- 清理源码中硬编码的个人邮箱种子与旧命名残留。

### Removed
- 移除 UI Automation 读取 CC Switch、`winsqlite3.dll` 读取 `cc-switch.db` 以及 `src/auto_continue/` Python 脚本依赖。
