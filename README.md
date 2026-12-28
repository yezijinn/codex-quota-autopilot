# CodexQuotaAutopilot

一个**完全独立、单文件、纯 Codex CLI 驱动**的 Windows 工具：集 **多账号独立 `CODEX_HOME` 隔离、按需低频额度看板、一键 CLI 终端、`codex exec` 自动续跑与 `token_revoked` 熔断保护** 于一体。

- GitHub: https://github.com/yezijinn/codex-quota-autopilot
- Gitee: https://gitee.com/yezijinn/codex-quota-autopilot
- 开源协议: **GNU GPL-3.0**（详见 [LICENSE](LICENSE)）
- 变更记录: [CHANGELOG.md](CHANGELOG.md)

## 系统要求

- **操作系统**：Windows 10 / Windows 11（64 位）
- **运行时**：.NET Framework 4.8（Windows 10/11 系统自带）
- **Codex CLI**：已安装官方 `@openai/codex`（例如 `npm i -g @openai/codex`，自动识别原生 `codex.exe`）
- **构建工具**（仅从源码编译时需要）：系统自带 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`

## 核心特性（v3.0.0 纯 CLI 精简版）

- **彻底告别桌面端与 OCR**：直接通过 `codex exec --json -C <项目目录> -`（UTF-8 标准输入传递 `continue.txt`）运行任务，不抢窗口焦点、不截屏、不模拟键鼠、不强杀桌面客户端。
- **每账号独立 `CODEX_HOME` 彻底隔离**：每个账号在 `%APPDATA%\CodexQuotaAutopilot\homes\<AccountId>\` 拥有独立的 `auth.json`、`installation_id`、`config.toml` 与 `sessions`，绝不覆盖全局 `~/.codex/auth.json`；切换账号时强制新开会话，避免跨账号指纹与 `thread_id` 关联。
- **`token_revoked` 熔断防连环掉号**：一旦 CLI 返回 `token_revoked` / `401 Unauthorized` / `refresh token was revoked`，立即标记该账号 `NeedsReauth`、提示音告警并**停止自动续跑**，绝不自动切向下一个健康账号。
- **零后台高频轮询**：启动与 30 秒本地定时仅读取本地 `sessions` 日志（零网络请求），彻底取消 3 分钟全账号齐步联网查询；仅在手动点击「刷新」时串行错峰查询，自动跳过失效与 `Free` 免费账号。
- **单账号独立代理 + 一键交互式终端**：可为每个账号单独配置独立代理（`HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY`），点击顶部「终端」即可在目标项目目录直接打开该账号隔离环境的 Codex CLI 窗口。
- **本地今日统计**：汇总 `~/.codex/sessions` 与全部独立 `CODEX_HOME/sessions`，展示今日消耗（亿，无千位逗号）、缓存命中率、总请求数及总成本（按每百万 Token 折合人民币 `¥13.40` 计价）。
- **完整账号管理与加密容灾**：支持浏览器 PKCE 登录、原位重新登录、导入 `~/.codex/auth.json`、删除与别名；DPAPI 加密存储于 `accounts.dat` 并自动维护原子镜像备份 `accounts.dat.bak`。

## 目录结构

```
codex-quota-autopilot/
├─ config.example.json    # CLI 续跑配置模板（首次运行自动复制为 config.json）
├─ continue.example.txt   # 续跑指令模板（首次运行自动复制为 continue.txt）
├─ build.bat              # 一键编译脚本（无 WinRT 依赖，启用 /optimize+）
├─ CHANGELOG.md           # 版本变更记录
├─ LICENSE                # GNU GPL-3.0 许可证全文
├─ README.md              # 项目说明文档
├─ .gitattributes
├─ .gitignore
├─ assets/
│  ├─ CodexQuotaAutopilot.ico
│  └─ make_icon.py
└─ src/
   ├─ AssemblyInfo.cs
   ├─ Models.cs             # 数据模型、隔离路径与 CLI 配置
   ├─ CodexOAuth.cs         # DPAPI 账号库、独立 CODEX_HOME 凭据同步、OAuth 刷新/登录
   ├─ CodexSessionStats.cs  # 汇总全部独立 CODEX_HOME 与 ~/.codex 的今日统计及 rate_limits
   ├─ CliAutopilotEngine.cs # 纯 CLI 自动续跑引擎、JSONL 事件解析、熔断保护与终端启动
   ├─ SoundHelper.cs        # 重置与熔断告警提示音
   ├─ Dialogs.cs            # 重命名 / 单账号代理 / 设置与账号管理 / 关闭确认对话框
   ├─ QuotaForm.cs          # 主界面与实时 CLI 日志区
   └─ Program.cs            # 单实例保护、CLI 工具参数与 18 项全隔离模拟自检
```

## 快速开始

1. 运行 `build.bat` 编译生成 `CodexQuotaAutopilot.exe`。
2. 双击运行 `CodexQuotaAutopilot.exe`（启动零网络请求）。
3. 点击右下角 **设置**：
   - 选择 **项目目录**（`working_dir`），可按需设置模型、思考强度、全局代理或单账号独立代理；
   - 通过 **浏览器添加账号** 或 **导入当前登录** 添加 Codex 账号。
4. 编辑 `continue.txt`（每轮发送前实时重读）。
5. 点击顶部 **终端** 可手动打开当前账号隔离的交互式 Codex CLI；点击 **自动** 启动无人值守 CLI 自动续跑。

## 配置说明（`config.json`）

支持 `//` 与 `/* */` 注释。可在「设置」面板直接修改保存，也可手动编辑 `config.json`。

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `working_dir` | `""` | 目标开发项目根目录（通过 `codex exec -C` 传入） |
| `continue_file` | `continue.txt` | 每轮发送给 Codex CLI 的续跑指令文件（UTF-8，实时读取） |
| `codex_cli_path` | `""` | 可选：手动指定 `codex.exe` 路径；留空自动查找 |
| `model` | `""` | 可选：指定模型（留空使用默认） |
| `reasoning_effort` | `""` | 可选：思考强度（`""` / `low` / `medium` / `high`） |
| `full_access` | `true` | 是否启用 `--dangerously-bypass-approvals-and-sandbox` |
| `skip_git_repo_check` | `true` | 允许在非 Git 目录运行（`--skip-git-repo-check`） |
| `resume_same_account_session` | `true` | 同账号连续多轮复用会话；切号时强制开新会话隔离 |
| `proxy_url` | `""` | 可选：全局默认代理（单账号可单独覆盖） |
| `turn_interval_sec` | `15` | 每轮正常完成后等待多少秒继续下一轮 |
| `wait_before_switch_sec` | `30` | 判定 5 小时额度耗尽后切号前的等待秒数 |
| `exhausted_cooldown_sec` | `600` | 额度耗尽后的账号冷却秒数（按 `AccountId` 隔离） |

## 常用命令行

```bat
CodexQuotaAutopilot.exe --dump dump.txt              # 零网络输出本地账号快照与今日统计
CodexQuotaAutopilot.exe --dump-live dump.txt         # 串行联网查询实时 5h/7d 额度并输出
CodexQuotaAutopilot.exe --test-account-ops test.txt  # 运行 18 项全隔离沙箱模拟自检
CodexQuotaAutopilot.exe --test-sound                 # 试听提示音
```

## 安全与隐私

- 账号凭据使用 Windows DPAPI（`DataProtectionScope.CurrentUser`）加密保存于 `%APPDATA%\CodexQuotaAutopilot\accounts.dat`，并自动维护 `accounts.dat.bak` 容灾备份。
- 所有请求仅直连 OpenAI 官方端点（`auth.openai.com`、`chatgpt.com/backend-api/wham/usage`），无任何第三方中转或遥测。
- 公开仓库已忽略 `*.exe`、`config.json`、`continue.txt`、`*.pfx`、`*.log` 与 `doc/`。

## 许可

本项目基于 **GNU General Public License v3.0 (GPL-3.0)** 开源，详见 [LICENSE](LICENSE)。
