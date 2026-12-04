# SnapFlow (瞬流)

<p align="center">
  <b>轻量、现代的 Windows 智能截图、贴图、剪贴板、本地密码库、Markdown 笔记、AI 视觉与屏幕性能监控工具</b>
</p>

<p align="center">
  <a href="https://github.com/yw1528101170-ui/SnapFlow/actions/workflows/ci.yml"><img src="https://github.com/yw1528101170-ui/SnapFlow/actions/workflows/ci.yml/badge.svg" alt="CI"/></a>
  <a href="https://github.com/yw1528101170-ui/SnapFlow/releases/latest"><img src="https://img.shields.io/badge/release-v1.2.2-blue" alt="release"/></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="license"/></a>
</p>

---

## 📥 下载与安装

前往 **[Releases 发布页](https://github.com/yw1528101170-ui/SnapFlow/releases/latest)** 获取最新版本（要求 64 位 Windows 10 19041+ 或 Windows 11）：

| 文件 | 适用场景 |
| :--- | :--- |
| `SnapFlow-Setup-v<x.y.z>.exe` | **推荐安装版**：向导式安装到当前用户目录（无需管理员），支持桌面快捷方式、开机自启与一键卸载 |
| `SnapFlow-v<x.y.z>-win-x64-Portable.zip` | **绿色便携版**：解压即用，内置完整 .NET 与 WinUI 运行时 |
| `SHA256SUMS.txt` | 完整性校验清单（可用 `Get-FileHash` 或 `sha256sum` 比对） |

> 安装版与便携版均自带 .NET 10 与 Windows App SDK 运行时，开箱即用；仅「Markdown 笔记」依赖系统中的 Microsoft Edge WebView2 运行时（Windows 11 默认自带，缺失时该模块会显示引导下载页，其余功能不受影响）。

---

## 🌟 核心功能

### 截图、贴图与图像识别
- **智能选区与像素微调**：自动吸附窗口与 UI 控件边界，支持放大镜预览、多屏 / HDR 色调映射，以及方向键 1px / 10px 微调选区。
- **丰富标注工具**：矩形、椭圆、箭头、画笔、荧光笔、文字、马赛克、聚光灯、Emoji 表情与步骤序号；支持逐级 `Esc` 退回与 `Ctrl+Z` / `Ctrl+Y` 撤销重做。
- **贴图置顶 (Pin)**：截图一键钉在桌面最前，支持缩放、拖动、多图对照与鼠标穿透恢复。
- **滚动长截图 & 延时截图**：支持滚动网页/长列表自动拼接；托盘菜单提供 3 / 5 / 10 秒延时截图。
- **离线 OCR & 条码识别**：本地毫秒级提取截图文字并支持翻译，另有一键解析屏幕二维码 / 条形码。
- **屏幕取色器**：放大镜下实时显示像素 RGB / HEX，按 `C` 复制 HEX 色值，按 `Shift+C` 复制 `rgb(...)`。
- **AI 视觉对话**：截图一键发送给多模态大模型，支持流式输出、多轮追问与 Markdown 渲染（在「设置 → AI 视觉」配置端点与密钥）。

### 效率工具箱
- **剪贴板历史 (`Alt + V`)**：SQLite + 全文索引统一管理近期文本与图片记录，支持搜索、暂停记录、自动过滤密码管理器隐私标记（`ExcludeClipboardContentFromMonitorProcessing`）与终端进程。
- **本地加密密码库 (`Alt + P`)**：
  - Argon2id + AES-256-GCM 整库加密（80 字节头经 AAD 认证），主密码不出本机。
  - 支持 Windows Hello 快速解锁、加密备份与恢复、Chrome / Edge / Bitwarden CSV 导入、回收站与密码体检、TOTP 两步验证与密码短语生成（EFF 词表）。
  - 窗口防截屏、机密复制不入历史并定时清除、空闲 / 锁屏 / 睡眠自动锁定。
  - 配套 Chromium 扩展（`ext/snapflow-vault`，随包分发），支持 Chrome / Edge 按需注入自动填充、展示并复制当前条目 TOTP 验证码以及将网页登录凭据一键保存到密码库。
- **Markdown 笔记 (`Alt + M`)**：
  - 基于 WebView2 + 离线内置 Vditor 4.0.1（`https://snapflow.local` 虚拟域映射），断网也可正常排版代码高亮与数学公式。
  - 阅读态与编辑态统一画布：打开有内容文档默认为无工具栏阅读态，单击正文进入编辑态，`Esc` 退回阅读态；空白文档自动进入编辑态。
  - 支持标题大纲抽屉（`F9`）、专注模式（`F8`）、页面内查找替换（`Ctrl+F` / `Ctrl+H`）、图片灯箱、粘贴/拖入图片落盘到同级 `img/` 目录、拖拽或命令行传入 `.md/.txt` 文件直开、最近打开列表、导出 PDF / HTML、打开所在文件夹及深浅色自适应。
  - UTF-8 / UTF-8 BOM / GB18030 编码自动识别与保留；`.snapflow.tmp` + `File.Replace` 原子写入（上一版 `.bak` 留存数据目录，不污染笔记目录）；空闲 2 秒自动保存、每 15 秒崩溃草稿、外部修改冲突三选提示。
- **屏幕性能监控悬浮窗 (OSD)**：置顶极简状态条（鼠标全穿透、截图自动避让），实时监控 GPU（利用率 / 显存 / 温度，LUID 多卡适配）、CPU 频率与利用率、内存及网络速率；支持停靠主屏或跟随鼠标、悬停弹簧展开。

---

## ⌨️ 快捷键速查

### 全局热键（可在「设置 → 快捷按键」自定义）
| 功能 | 默认快捷键 | 说明 |
| :--- | :--- | :--- |
| 区域截图 | `Alt + A` | 启动全屏截图遮罩 |
| 剪贴板历史 | `Alt + V` | 打开 / 隐藏剪贴板历史窗口 |
| 本地密码库 | `Alt + P` | 打开 / 锁定本地密码库 |
| Markdown 笔记 | `Alt + M` | 唤出 Markdown 笔记（自动续开上次笔记） |

### 截图遮罩内
| 操作 | 快捷键 |
| :--- | :--- |
| 复制取色器色值 | `C`（HEX）/ `Shift + C`（RGB） |
| 切换标注工具 | `1`~`9` 或 `R / E / A / P / M / T / N / H / S` |
| 微调已锁定选区 | `方向键`（1px）/ `Shift + 方向键`（10px） |
| 撤销 / 重做标注 | `Ctrl + Z` / `Ctrl + Y`（或 `Ctrl + Shift + Z`） |
| 完成并复制 | `Enter`、`Ctrl + C` 或双击选区 |
| 逐级取消 / 退出 | `Esc` |

### Markdown 笔记窗口内
| 操作 | 快捷键 |
| :--- | :--- |
| 新建 / 打开 / 保存 / 另存为 | `Ctrl + N` / `Ctrl + O` / `Ctrl + S` / `Ctrl + Shift + S` |
| 查找 / 替换 | `Ctrl + F` / `Ctrl + H` |
| 大纲抽屉 / 专注模式 | `F9` / `F8` |
| 退出编辑态（或关闭查找栏/灯箱） | `Esc` |

---

## 🛠️ 构建、测试与打包

### 环境要求
- Windows 10 (19041+) / Windows 11（x64）
- [.NET 10 SDK](https://dotnet.microsoft.com/)（版本约束见 [global.json](global.json)）
- [Node.js](https://nodejs.org/)（用于运行 Markdown 宿主页无头冒烟测试）
- [Inno Setup 6](https://jrsoftware.org/isdl.php)（仅生成安装向导时需要）

### 离线依赖与构建命令
仓库默认通过 [nuget.config](nuget.config) 从 `.nupkg-cache/` 离线还原依赖。首次拉取或换新环境时先联网缓存依赖：

```powershell
.\scripts\fetch-nupkgs.ps1
```

常用构建与验证命令：

```powershell
# 编译主程序（Release x64）
dotnet build src/Jietu/Jietu.csproj -c Release --nologo

# 运行单元测试（299 项）
dotnet test tests/Jietu.Tests/Jietu.Tests.csproj -c Release --nologo

# 运行 Markdown 宿主页无头冒烟检查（16 项）
node scripts/markdown-page-smoke.js

# 运行程序内置自检
.\src\Jietu\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\SnapFlow.exe --self-test
```

### 一键发布打包

```powershell
.\installer\build.ps1
```

脚本会自动读取 [Jietu.csproj](src/Jietu/Jietu.csproj) 中的 `<Version>` 作为唯一版本号，依次执行发布前门禁（资源完整性 + 单元测试 + 宿主页冒烟）、`dotnet publish` 自包含发布、剥离 `.pdb`、Inno Setup 安装包编译、便携版 ZIP 打包、`--self-test` 二进制自检，最终在 `dist/` 输出安装包、便携 ZIP、`SHA256SUMS.txt` 与 `RELEASE_NOTES.md`。

> 注意：`src/Jietu/Assets/vditor/` 为离线编辑器内核资源，已纳入版本库；请勿在 `.gitignore` 中使用无锚定的 `dist/` 规则。

---

## 🔥 开发与调试

| 修改范围 | 推荐方式 | 说明 |
| :--- | :--- | :--- |
| XAML 布局 / 样式 / 颜色 | VS `F5` + XAML 热重载 | 平台选 `x64`，启动配置选 `SnapFlow (dev)` |
| C# 逻辑 / 新窗口 / `x:Bind` | `.\scripts\dev.ps1` | 源码保存后自动构建并同步到 `.dev-run\app` 优雅重启，不锁 `bin\` 且自动避让 VS 调试器 |
| Markdown 宿主页脚本 | `node scripts/markdown-page-smoke.js` | 用最小 DOM 桩验证 [index.html](src/Jietu/Assets/vditor-host/index.html) 的内联逻辑（16 项断言） |
| 窗口 UI 冒烟 | `.\scripts\ui-smoke.ps1` | 启动 Debug (`--dev`) 实例并用 UIAutomation 验证窗口挂载与优雅退出 |

其他诊断启动参数（见 [Program.cs](src/Jietu/Program.cs)）：`--self-test`（内置自检）、`--capture-test`（主屏抓屏检测）、`--ui-preview <dir>`（渲染遮罩预览图）、`--dev`（开发热重载通道，仅 Debug 启用）、`--native-messaging`（浏览器原生消息宿主模式）。

---

## 📁 项目结构

```text
jietu/
├─ .github/workflows/ci.yml      # GitHub Actions CI（构建、单测、宿主页冒烟、自检）
├─ src/Jietu/                    # 主程序源码（WinUI 3 / .NET 10 / x64）
│  ├─ Models/                    # 设置与剪贴板数据模型
│  ├─ Styles/                    # 主题令牌（Tokens.xaml）与基础控件样式（Controls.xaml）
│  ├─ Services/                  # 抓屏、OCR、剪贴板、OSD、材质、诊断更新与底层互操作
│  │  ├─ Markdown/               # Markdown 笔记读写层、会话状态机与 WebView2 桥接
│  │  ├─ Pipeline/               # 截图后处理管线与动作处理器
│  │  └─ Vault/                  # 本地密码库加密容器、会话、导入导出、体检与原生消息宿主
│  └─ Assets/                    # 应用图标、离线 Vditor 4.0.1 内核与宿主页
├─ tests/Jietu.Tests/            # xUnit 单元测试与历史版本二进制测试样本（Fixtures）
├─ ext/snapflow-vault/           # Chromium Manifest V3 密码库自动填充扩展
├─ installer/                    # 一键打包脚本（build.ps1）、Inno Setup 脚本与发布模板
├─ scripts/                      # dev.ps1（热重载）、fetch-nupkgs.ps1（离线依赖）、markdown-page-smoke.js、ui-smoke.ps1
├─ tools/IconGen/                # 应用多尺寸图标生成工具
├─ docs/                         # 架构与模块说明、第三方组件声明
└─ dist/                         # 打包发布产物目录（被 .gitignore 忽略）
```

延伸阅读：
- [架构与模块说明](docs/architecture.md)
- [第三方组件与数据来源声明](docs/third-party-notices.md)
- [浏览器扩展说明](ext/snapflow-vault/README.md)

---

## 💾 本地数据与隐私

- **数据目录**：`%LOCALAPPDATA%\SnapFlow`（存放 `settings.json`、`history.db`、`vault.spv`、`hello.blob`、`images/`、`thumbs/`、`temp/`、`webview/`、`markdown-draft/`、`markdown-backup/` 与 `log.txt`）。
- **加密保护**：AI API Key 使用当前 Windows 账户的 DPAPI 加密保存；本地密码库采用 Argon2id 密钥派生与 AES-256-GCM 整库加密，所有密码数据仅保存在本机。

---

## 📄 开源许可

本项目基于 [MIT License](LICENSE) 开源发布。
