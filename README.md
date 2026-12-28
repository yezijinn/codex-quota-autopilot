# CodexQuotaAutopilot

一个**完全独立、单文件、仅针对 Codex** 的 Windows 桌面工具：集 **5 小时 / 每周实时额度监控、多账号 OAuth 静默切换、本地今日统计、内置离线 WinRT OCR 自动续跑** 于一体。

- GitHub: https://github.com/yezijinn/codex-quota-autopilot
- Gitee: https://gitee.com/yezijinn/codex-quota-autopilot
- 开源协议: **GNU GPL-3.0**（详见 [LICENSE](LICENSE)）
- 变更记录: [CHANGELOG.md](CHANGELOG.md)

## 系统要求

- **操作系统**：Windows 10 / Windows 11（64 位）
- **运行时**：.NET Framework 4.8（Windows 10/11 系统自带）
- **OCR 语言包**：如需使用自动续跑，请确保系统已安装简体中文语言包（`zh-Hans-CN`），Windows 内置离线 `Windows.Media.Ocr` 即可直接工作
- **构建工具**（仅从源码编译时需要）：系统自带 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 与 `C:\Windows\System32\WinMetadata\`

## 特性

- **零外部依赖**：无需 CC Switch、无需 Python / RapidOCR / pyautogui，单文件 `CodexQuotaAutopilot.exe` 直接运行。
- **实时准确 5 小时 / 每周额度**：内置 OpenAI OAuth 令牌自动刷新，直接并行调用 `https://chatgpt.com/backend-api/wham/usage` 获取最新百分比与精确重置时间；自动过滤已过重置时间的旧周期数据。
- **内置原生账号管理**：支持浏览器 PKCE 登录添加 Codex 账号、导入当前 `~/.codex/auth.json`、删除账号、重命名别名与隐藏邮箱。
- **静默切号与重启**：切号前先同步当前活跃账号磁盘上的最新令牌防止丢失轮换，原子写入 `~/.codex/auth.json` 后优雅重启 Codex 桌面客户端。
- **本地今日统计**：直接扫描 `~/.codex/sessions/YYYY/MM/DD/*.jsonl` 统计今日消耗（单位「亿」，无千位逗号）、缓存命中率、总请求数及总成本（按每百万 Token 折合人民币 `¥13.40` 计价）。
- **关闭防误触确认**：用户点击关闭时弹出确认框（`确定关闭` / `取消`），避免误关中断自动续跑。
- **内置原生自动续跑 / 自动切号**：使用 Windows 自带离线 WinRT OCR（`zh-Hans-CN`）+ Win32 `PrintWindow` 与键鼠模拟，在看板底部实时显示执行日志与倒计时。

## 目录结构

```
codex-quota-autopilot/
├─ config.example.json    # 自动续跑配置模板（首次运行自动复制为 config.json）
├─ continue.example.txt   # 继续文本模板（首次运行自动复制为 continue.txt）
├─ build.bat              # 一键编译脚本（启用 /optimize+，支持可选签名）
├─ CHANGELOG.md           # 版本变更记录
├─ LICENSE                # GNU GPL-3.0 许可证全文
├─ README.md              # 项目说明文档
├─ .gitattributes         # 换行符与二进制属性规范
├─ .gitignore
├─ assets/
│  ├─ CodexQuotaAutopilot.ico
│  └─ make_icon.py        # 图标生成脚本（可选，仅重绘图标时需要 Pillow）
└─ src/
   ├─ AssemblyInfo.cs
   ├─ Models.cs            # 数据模型、配置与 JSON/JWT 工具
   ├─ CodexOAuth.cs        # 账号存储(DPAPI)、OAuth刷新/浏览器登录、wham/usage 实时额度
   ├─ CodexDesktop.cs      # Codex 桌面客户端发现、进程检测与重启
   ├─ CodexSessionStats.cs # 直接解析 ~/.codex/sessions JSONL 今日统计
   ├─ SoundHelper.cs       # 重置提示音播放
   ├─ WinRtOcr.cs          # Windows 内置离线 WinRT OCR 封装
   ├─ AutoContinueEngine.cs# 原生 4 步自动续跑与切号状态机
   ├─ Dialogs.cs           # 重命名 / 设置与账号管理对话框
   ├─ QuotaForm.cs         # 主界面与实时自动化日志区
   └─ Program.cs           # 入口（DPI 感知）与调试命令行参数
```

## 快速开始

1. 运行 `build.bat` 编译生成 `CodexQuotaAutopilot.exe`。
2. 双击运行 `CodexQuotaAutopilot.exe`（首次运行会自动从模板生成 `config.json` 与 `continue.txt`）。
3. 点击右下角 **设置**，点击 **导入当前 Codex 登录** 或 **浏览器登录添加账号**。
4. 可在 **设置** 中直接打开并编辑 `config.json`（修改 `conversation_keyword` 等参数）和 `continue.txt`（发送文本，每次发送前实时读取）。
5. 点击看板顶部 **自动** 开关即可启用或关闭自动续跑。

## 配置说明（`config.json`）

支持 `//` 与 `/* */` 注释。修改保存后，关闭再打开看板顶部 **自动** 开关（或重启程序）生效。

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `continue_file` | `continue.txt` | 额度未用完时发送的文本文件（UTF-8，每次发送前实时重读） |
| `conversation_keyword` | `Codex` | 侧栏目标对话关键字；找不到时自动点击「最近」展开列表 |
| `codex_process` | `ChatGPT.exe` | Codex 桌面客户端进程名（自动兼容 `Codex.exe`） |
| `wait_before_switch_sec` | `60` | 判定额度耗尽后、切换账号前的等待秒数 |
| `wait_after_switch_sec` | `60` | 切号并重启 Codex 后，等待客户端完全启动的秒数 |
| `exhausted_cooldown_sec` | `600` | 客户端窗口提示额度用完后的账号冷却秒数（10 分钟） |
| `poll_interval_sec` | `5` | 发送文本后轮询识别额度是否耗尽的间隔秒数 |
| `busy_pause_sec` | `600` | 识别到「正在思考」或「处理中」时停止全部识别的秒数（10 分钟） |

## 自动续跑流程

1. **检查运行状态**：确认 Codex 桌面客户端运行中并置于前台。
2. **判断额度与执行续跑**：
   - 优先识别客户端底部「使用额度已用完」横幅（明确排除「你已达到使用上限」）；若命中，记录当前账号冷却并跳至步骤 3。
   - 若识别到「正在思考」或「处理中」，停止全部识别并倒计时暂停 `busy_pause_sec` 秒。
   - 若额度仍可用，定位侧栏目标对话 → 核验/切换至「完全访问」→ 实时读取 `continue.txt` 粘贴回车发送 → 轮询等待额度耗尽。
3. **等待与选号切号**：等待 `wait_before_switch_sec` 秒后，从所有非当前、未在冷却期、5 小时额度可用的账号中选择**最快重置**的一个，静默写入 `~/.codex/auth.json` 并重启 Codex。若无可用账号，持续等待而绝不单纯结束 Codex。
4. **等待启动**：等待 `wait_after_switch_sec` 秒让客户端完全启动后回到步骤 2。

## 常用命令行

```bat
CodexQuotaAutopilot.exe --dump dump.txt                 # 输出所有账号实时 5h/7d 额度与今日统计
CodexQuotaAutopilot.exe --probe-ocr ocr.txt             # 检测 WinRT OCR 对 Codex 窗口或内置自检图的识别
CodexQuotaAutopilot.exe --switch-restart <email> r.log  # 静默切号并重启 Codex 客户端
CodexQuotaAutopilot.exe --test-sound                    # 试听内置提示音
```

## 安全与隐私

- 账号 OAuth 凭据使用 Windows DPAPI（`DataProtectionScope.CurrentUser`）加密保存于 `%APPDATA%\CodexQuotaAutopilot\accounts.dat`，仅当前 Windows 用户可解密。
- 所有网络请求仅直连 OpenAI 官方端点（`auth.openai.com`、`chatgpt.com/backend-api/wham/usage`），无任何第三方中转或遥测上报。
- **防风控与多工具共存**：使用本工具时建议关闭 CC Switch（若检测到 `cc-switch` 进程正在运行，本工具会自动暂停后台令牌刷新以防双方同时轮换导致账号 401 失效）。单账号与跨账号刷新均已串行加锁，永久失效的账号会自动熔断停刷，请在 **设置 → 重新登录选中** 原位恢复。
- 公开仓库已忽略 `*.exe`、`config.json`、`continue.txt`、`*.pfx`、`*.log` 与 `doc/`，避免误提交个人配置或凭据。

## 常见问题（FAQ）

- **浏览器登录提示无法监听 `localhost:1455`**：说明本机有其他 Codex 登录流程正占用该回调端口，关闭后再试。
- **自动续跑无法识别中文**：请确认 Windows「时间和语言 → 语言」中已安装简体中文（包含基本键入/OCR 组件），并运行 `--probe-ocr ocr.txt` 检查输出。
- **可选代码签名**：如需对编译产物做本地 Authenticode 签名，将证书放在 `%APPDATA%\CodexQuotaAutopilot\CodexQuotaAutopilot-signing.pfx` 并设置环境变量 `CQA_SIGN_PASSWORD` 后运行 `build.bat`。

## 许可

本项目基于 **GNU General Public License v3.0 (GPL-3.0)** 开源，详见 [LICENSE](LICENSE)。
