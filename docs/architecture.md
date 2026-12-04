# SnapFlow 架构与模块说明

本文档面向项目维护者，说明 SnapFlow（瞬流）当前代码结构、核心模块边界、数据目录约定与构建质量门禁。

---

## 1. 运行时与进程模型

- **目标平台**：`.NET 10`（`net10.0-windows10.0.19041.0`）、`WinUI 3`（Windows App SDK 自包含无包应用 `WindowsPackageType=None`）、固定 `x64` / `win-x64`。
- **入口分派**（[Program.cs](../src/Jietu/Program.cs)）：
  - 默认模式：通过 [SingleInstance.cs](../src/Jietu/Services/SingleInstance.cs) 获取单实例互斥体，初始化 WinUI 消息循环并创建 [AppHost.cs](../src/Jietu/AppHost.cs) 组合根；若传入 `.md` / `.markdown` / `.txt` 文件路径，冷启动或经单实例命名管道转发给运行中实例并直接由 Markdown 窗口打开。
  - `--self-test`：执行 [SelfTest.cs](../src/Jietu/Services/SelfTest.cs) 无界面自检并返回退出码。
  - `--native-messaging`：作为 Chromium 原生消息宿主运行（[NativeMessagingHost.cs](../src/Jietu/Services/Vault/NativeMessagingHost.cs)），不占用单实例锁，通过本机命名管道与已运行的桌面端通信。
  - `--capture-test` / `--ui-preview <dir>`：抓屏与遮罩渲染诊断入口。
  - `--dev`（仅 `DEBUG`）：启用 [DevBridge.cs](../src/Jietu/DevBridge.cs) 独立单实例通道与热重载重启管道，配合 `scripts/dev.ps1` 使用。

---

## 2. 核心业务模块

### 2.1 截图与后处理流水线
- **协调与抓屏**：[CaptureOrchestrator.cs](../src/Jietu/CaptureOrchestrator.cs) 与 [CaptureService.cs](../src/Jietu/Services/CaptureService.cs) 负责全屏/选区抓屏、窗口元素探测（[WindowPicker.cs](../src/Jietu/Services/WindowPicker.cs)）、滚动长截图（[LongShot.cs](../src/Jietu/Services/LongShot.cs)）及多屏 HDR 色调映射（[HdrDisplay.cs](../src/Jietu/Services/HdrDisplay.cs)、[HdrTone.cs](../src/Jietu/Services/HdrTone.cs)）。
- **遮罩与标注**：[OverlayWindow.xaml.cs](../src/Jietu/OverlayWindow.xaml.cs) 与 [OverlayWindow.Ink.cs](../src/Jietu/OverlayWindow.Ink.cs) 承载选区交互、放大镜取色、1px/10px 键盘微调及标注工具，渲染导出由 [AnnotationRenderer.cs](../src/Jietu/Services/AnnotationRenderer.cs) 与 [MosaicRaster.cs](../src/Jietu/Services/MosaicRaster.cs) 统一处理。
- **后处理管线**：`src/Jietu/Services/Pipeline/` 通过 `PostCapturePipeline` 与 `ICaptureActionHandler` 解耦截图完成后的动作（复制入库、OCR 提取文字、二维码/条码解析、翻译、AI 视觉对话、分享）。
- **桌面贴图**：[PinManager.cs](../src/Jietu/PinManager.cs) 与 [PinWindow.xaml.cs](../src/Jietu/PinWindow.xaml.cs) 管理置顶贴图及其文件占用保护（避免历史清理误删仍在贴图中的图片）。

### 2.2 剪贴板历史与隐私过滤
- **监听与入库**：[ClipboardService.cs](../src/Jietu/Services/ClipboardService.cs) 监听系统剪贴板变更，经 [ClipIngestService.cs](../src/Jietu/Services/ClipIngestService.cs) 与 [ClipFormat.cs](../src/Jietu/Services/ClipFormat.cs) 规范化后写入 SQLite（[HistoryStore.cs](../src/Jietu/Services/HistoryStore.cs)，内置损坏自动备份与恢复）。
- **隐私拦截**：[SensitiveForeground.cs](../src/Jietu/Services/SensitiveForeground.cs) 检查系统隐私剪贴板格式（如 `ExcludeClipboardContentFromMonitorProcessing`）、密码管理器进程及终端进程（可在设置中按需开启终端记录）。

### 2.3 本地密码库与浏览器扩展
- **容器与加密**（`src/Jietu/Services/Vault/`）：
  - `VaultFormat.cs` / `VaultCrypto.cs`：v2 容器格式包含 80 字节不可变明文头（含格式版本、KDF/AEAD 算法标识、Argon2id 参数、密文长度、16 字节盐与 12 字节随机 Nonce），头部整体作为 AES-256-GCM 的 AAD 进行完整性认证；v1 容器样本保留在 `tests/Jietu.Tests/Fixtures/` 用于兼容拒识测试。
  - `VaultSession.cs` / `VaultSaveScheduler.cs` / `VaultPayloadWriter.cs`：管理解锁态内存密钥（`VaultKey`）、防抖单飞写盘与主密码变更。
  - `HelloUnlock.cs` / `VaultSession.Hello.cs`：Windows Hello 派生密钥包裹副本（`hello.blob`）。
  - `VaultRecycleBin.cs` / `VaultHealthService.cs` / `VaultImportExport.cs` / `Totp.cs` / `PasswordGenerator.cs`：回收站、密码强度与重复体检、加密备份与 CSV 导入导出、TOTP 动态口令、基于 EFF 大型词表（[EFFLargeWordlist.cs](../src/Jietu/Services/Vault/EFFLargeWordlist.cs)）的密码短语生成。
- **浏览器自动填充**：
  - 桌面端 `VaultBridge.cs` + `VaultBridgeGuards.cs` + `BrowserIntegration.cs` 负责一键写入 Chrome/Edge 原生消息注册表、扩展首次配对确认、令牌 SHA-256 校验与限流；除 `get-logins`（含当前站点 TOTP 动态码与剩余秒数）外，还支持 `save-login` 将浏览器页面凭据保存或更新到已解锁密码库。
  - 扩展端 [ext/snapflow-vault/](../ext/snapflow-vault/README.md) 为无构建链的 Manifest V3 扩展，通过 `activeTab` 与 `scripting` 按需注入表单填充/读取脚本。

### 2.4 Markdown 笔记模块
- **窗口与交互**（[MarkdownWindow.xaml.cs](../src/Jietu/MarkdownWindow.xaml.cs)、[MarkdownWindow.FileOps.cs](../src/Jietu/MarkdownWindow.FileOps.cs)）：单窗口单文档，自动续开上次编辑的笔记（`LastMarkdownPath`）并维护最多 10 条最近打开列表（`RecentMarkdown`），提供大纲（`F9`）、专注模式（`F8`）、拖拽或命令行传入 `.md/.markdown/.txt` 打开、导出 PDF（`CoreWebView2.PrintToPdfAsync`）与独立 HTML、打开所在文件夹、隐藏空闲 5 分钟后自动挂起 WebView2 进程释放内存，以及 WebView2 不可用时的降级引导页。
- **文件读写层**（[MarkdownFileStore.cs](../src/Jietu/Services/Markdown/MarkdownFileStore.cs)）：
  - 与 UI 彻底解耦，通过结构化结果码分类报告只读、占用、权限、磁盘满、路径无效或超大文件等错误。
  - 编码识别：严格 UTF-8（含 BOM 区分）失败后自动回落 GB18030，写回保持原文件编码。
  - 保护阈值：超过 `2 MB` 或 `50,000` 行自动切换只读预览；超过 `32 MB` 拒绝加载。
  - 原子写与备份：先写同目录 `.snapflow.tmp` 并 `Flush(true)`，再 `File.Replace` 替换目标文件，上一版 `.bak` 存入数据目录 `markdown-backup/`，不污染用户笔记目录；空白内容拒绝覆盖写盘。
  - 草稿与冲突：空闲 2 秒自动保存、每 15 秒更新崩溃草稿（`markdown-draft/`，保留 30 天），保存前比对文件时间戳与大小，外部改写时弹「覆盖 / 另存为 / 取消」。
- **会话与通信桥**（[MarkdownSession.cs](../src/Jietu/Services/Markdown/MarkdownSession.cs)、[EditorBridge.cs](../src/Jietu/Services/Markdown/EditorBridge.cs)、[EditorAssets.cs](../src/Jietu/Services/Markdown/EditorAssets.cs)）：
  - `MarkdownSession` 保证写盘单飞、`TaskCompletionSource` 状态收口及文档代际号（`Generation`）防串档。
  - `EditorBridge` 通过 `SetVirtualHostNameToFolderMapping` 将 `Assets/` 映射为本地虚拟域 `https://snapflow.local`，拦截虚拟域下的相对路径图片请求安全读取，并支持粘贴/拖入图片自动落盘到文档同级 `img/` 目录（未命名草稿暂存 `markdown-draft/img/`，另存时自动迁移）；所有外链交由 C# 校验 `http/https` 后打开。
  - [index.html](../src/Jietu/Assets/vditor-host/index.html) 承载离线裁剪的 Vditor 4.0.1（`src/Jietu/Assets/vditor/`），实现阅读/编辑同容器双态切换、自建标题大纲、段落专注、查找替换（`Ctrl+F` / `Ctrl+H`）与图片灯箱。

### 2.5 OSD 性能监控与视觉体系
- **硬件采集与渲染**：[HardwareMonitorService.cs](../src/Jietu/Services/HardwareMonitorService.cs)、[NvmlAdapter.cs](../src/Jietu/Services/NvmlAdapter.cs)、[DxgiPdhGpuAdapter.cs](../src/Jietu/Services/DxgiPdhGpuAdapter.cs) 与 [PdhInterop.cs](../src/Jietu/Services/PdhInterop.cs) 采集 GPU（LUID 多卡）、CPU、内存与网络指标；[OsdWindow.cs](../src/Jietu/OsdWindow.cs) / [OsdRenderer.cs](../src/Jietu/Services/OsdRenderer.cs) 实现置顶全穿透灵动岛渲染、热区自适应轮询降频与截图避让。
- **玻璃质感与窗口铬**：[ScreenGlass.cs](../src/Jietu/Services/ScreenGlass.cs)、[GlassSurface.cs](../src/Jietu/Services/GlassSurface.cs)、[WindowChrome.cs](../src/Jietu/Services/WindowChrome.cs) 与 [App.xaml](../src/Jietu/App.xaml)（合并 [Tokens.xaml](../src/Jietu/Styles/Tokens.xaml) 与 [Controls.xaml](../src/Jietu/Styles/Controls.xaml)）统一管理主题令牌、控件样式与玻璃背景渲染。
- **维护支持**：[AppDiagnostics.cs](../src/Jietu/Services/AppDiagnostics.cs) 负责版本更新检查与脱敏诊断包导出。

---

## 3. 本地数据目录约定

所有运行期用户数据统一保存在 `%LOCALAPPDATA%\SnapFlow`（[AppPaths.cs](../src/Jietu/Services/AppPaths.cs)，首次启动时自动从旧版 Roaming 目录无损迁移）：

| 路径 | 用途 |
| :--- | :--- |
| `settings.json` | 应用设置（热键、保留天数、OSD 与 AI 配置；API Key 经 DPAPI 加密） |
| `history.db` | 剪贴板与截图历史 SQLite 数据库（含全文检索索引） |
| `vault.spv` / `hello.blob` | v2 加密密码库容器与 Windows Hello 解锁副本 |
| `images/`、`thumbs/`、`temp/` | 历史图片、缩略图与临时截图缓存 |
| `webview/` | WebView2 `WEBVIEW2_USER_DATA_FOLDER` 数据目录 |
| `markdown-draft/`、`markdown-backup/` | Markdown 崩溃草稿与原子写 `.bak` 备份目录 |
| `log.txt` | 本地运行日志 |

---

## 4. 质量门禁与自动化

| 检查项 | 覆盖内容 | 执行入口 |
| :--- | :--- | :--- |
| 单元测试 | 密码库加解密/格式/回收站/恢复、Markdown 读写/会话/离线资源、剪贴板/历史、诊断脱敏、OSD 与选区几何逻辑等（299 项） | `dotnet test tests/Jietu.Tests/Jietu.Tests.csproj -c Release` |
| 宿主页无头冒烟 | Node DOM 桩验证 Markdown 宿主页内联脚本主流程（16 项断言） | `node scripts/markdown-page-smoke.js` |
| 窗口 UI 冒烟 | UIAutomation 验证 `--dev` 启动后主窗口挂载与优雅退出 | `.\scripts\ui-smoke.ps1` |
| 二进制内置自检 | 互操作结构体布局、热键解析、剪贴板隐私排除、图像与密码库契约 | `SnapFlow.exe --self-test` |
| CI 与发布门禁 | 上述构建 + 单测 + 冒烟 + 自检均在 GitHub Actions 与 `installer/build.ps1` 中强制执行 | `.github/workflows/ci.yml` / `.\installer\build.ps1` |
