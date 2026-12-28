# Changelog

本项目变更记录遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 规范，版本号遵循 [Semantic Versioning](https://semver.org/lang/zh-CN/)。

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
