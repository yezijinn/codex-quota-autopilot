# CodexQuotaAutopilot

一个**完全独立、单文件、仅针对 Codex** 的 Windows 桌面工具：集 **5 小时 / 每周实时额度监控、多账号 OAuth 静默切换、本地今日统计、内置离线 WinRT OCR 自动续跑** 于一体。

- GitHub: https://github.com/yezijinn/codex-quota-autopilot
- Gitee: https://gitee.com/yezijinn/codex-quota-autopilot

## 特性

- **零外部依赖**：无需 CC Switch、无需 Python / RapidOCR / pyautogui，单文件 `CodexQuotaAutopilot.exe` 直接运行。
- **实时准确 5 小时 / 每周额度**：内置 OpenAI OAuth 令牌自动刷新，直接并行调用 `https://chatgpt.com/backend-api/wham/usage` 获取最新百分比与精确重置时间。
- **内置原生账号管理**：支持浏览器 PKCE 登录添加 Codex 账号、导入当前 `~/.codex/auth.json`、删除账号；凭据使用 Windows DPAPI 加密保存于 `%APPDATA%\CodexQuotaAutopilot\accounts.dat`。
- **静默切号与重启**：切号前先同步当前活跃账号磁盘上的最新令牌防止丢失轮换，原子写入 `~/.codex/auth.json` 后优雅重启 Codex 桌面客户端。
- **本地今日统计**：直接扫描 `~/.codex/sessions/YYYY/MM/DD/*.jsonl` 统计今日消耗 Tokens（亿）、缓存命中率、总请求数及人民币估算成本（倍率 6.68）。
- **内置原生自动续跑 / 自动切号**：使用 Windows 10/11 系统自带的离线 WinRT OCR（`zh-Hans-CN`）+ Win32 `PrintWindow` 与键鼠模拟，完整集成 4 步自动化状态机，并在看板底部实时显示日志与倒计时。

## 目录结构

```
codex-quota-autopilot/
├─ config.example.json    # 自动续跑配置模板（首次运行自动复制为 config.json）
├─ continue.example.txt   # 继续文本模板（首次运行自动复制为 continue.txt）
├─ build.bat              # 一键编译脚本（仅需系统自带 .NET Framework 4.8 csc.exe）
├─ LICENSE                # GNU GPL-3.0
├─ assets/
│  ├─ CodexQuotaAutopilot.ico
│  └─ make_icon.py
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
3. 点击右下角 **设置**，导入当前 Codex 登录或通过浏览器登录添加多个账号。
4. 可按需修改 `config.json` 中的 `conversation_keyword` 和 `continue.txt` 发送内容，点击顶部 **自动** 开关即可启用自动续跑。

## 常用命令行

```bat
CodexQuotaAutopilot.exe --dump dump.txt                 # 输出所有账号实时 5h/7d 额度与今日统计
CodexQuotaAutopilot.exe --probe-ocr ocr.txt             # 检测 WinRT OCR 对 Codex 窗口或内置自检图的识别
CodexQuotaAutopilot.exe --switch-restart <email> r.log  # 静默切号并重启 Codex 客户端
CodexQuotaAutopilot.exe --test-sound                    # 试听内置提示音
```

## 许可

本项目基于 **GNU General Public License v3.0 (GPL-3.0)** 开源，详见 [LICENSE](LICENSE)。
