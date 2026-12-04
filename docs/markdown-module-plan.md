# Markdown 编辑 / 查看模块・落地清单（v1）

> 状态：方案已定，等待开工指令。本文档是实现依据，不含代码。
> 参考产品：Typedown（WinUI 3 + WebView2 + Muya，MIT）。本模块不 fork 它，只在 SnapFlow 内实现同等体验。



***

## 0. 已定稿的决策



| 项     | 结论                                      | 理由                                |
| ----- | --------------------------------------- | --------------------------------- |
| 渲染内核  | **Vditor（IR 即时渲染模式）**，可切 WYSIWYG / SV   | 单文件 JS + CSS，零构建；MIT；中文文档全；三种模式共存 |
| 承载方式  | **WebView2**（WinUI 3 自带控件）              | 所见即所得必须网页引擎，原生控件做不到               |
| 外壳    | WinUI 3 窗口，复用 `WindowChrome.App`        | 与现有 5 个窗口同一套标题栏 / 材质 / 深浅色        |
| 入口    | 托盘「Markdown 笔记」+ `Alt + M`，单实例          | 与密码库同一层级                          |
| 运行时   | Evergreen WebView2 + **检测 + 引导**，不内嵌运行时 | 内嵌 Fixed Version 要多背～150 MB       |
| 第一版范围 | 单文档编辑、保存、最近文件、大纲面板                      | 见第 8 节 "明确不做"                     |

### 与最初设想的一处调整（需确认）

**多标签从 v1 拿掉。** 原因：多标签只有两种实现，都不好 ——



* 每标签一个 WebView2：3 个标签 = 3 个 Chromium 渲染进程，常驻内存多出 150\~200 MB，与 SnapFlow「内存与 CPU 占用极低」的定位直接冲突；

* 单 WebView2 + 切换时重新 `setMarkdown`：切换标签会**清空撤销栈**（用户删一大段想 Ctrl+Z 却退不回去）。

v1 用「单窗口单文档 + 最近文件列表」，要同时看两个文档就再开一个窗口（多窗口不受单实例锁限制，单实例锁只锁进程）。多标签进 v1.1，届时可选「每标签一个 WebView2 + 标签数上限 3 + LRU 回收」。



***

## 1. 新增文件（6 个）

### 1.1 `src/Jietu/Services/Markdown/MarkdownFileStore.cs`

纯 IO，不碰控件、不弹对话框，所有失败以返回值报告。



| 成员                                                        | 职责                                                                                                     |
| --------------------------------------------------------- | ------------------------------------------------------------------------------------------------------ |
| `ReadResult Read(path)`                                   | 返回文本、实际编码、是否有 BOM、字节数、行数、是否超阈值；只读预览标记                                                                  |
| `WriteResult SaveAsync(path, text, encoding, hasBom, ct)` | 原子写：`.tmp` → `File.Replace`（保留 `.bak`）                                                                 |
| `EditResult Run(...)`                                     | 统一错误分类：`Occupied` / `ReadOnly` / `AccessDenied` / `DiskFull` / `InvalidPath` / `NotFound` / `TooLarge` |
| `SaveDraftAsync / TryRecoverDraft`                        | 崩溃草稿，路径 `%LOCALAPPDATA%\SnapFlow\markdown-draft\<hash>.md`                                             |
| 编码策略                                                      | 严格 UTF-8 解码（`new UTF8Encoding(false, true)`），失败回落 **GB18030**；写回保持原编码与 BOM 状态                          |
| 阈值                                                        | 单文件 > 2 MB 或 > 5 万行 → `TooLarge`，由调用方切只读预览                                                             |

> 最近文件不进 SQLite：直接在 
>
> `settings.json`
>
>  里存 
>
> `RecentMarkdown`
>
> （上限 10 条），与现有设置同一套序列化。

### 1.2 `src/Jietu/Services/Markdown/EditorAssets.cs`



| 成员                                     | 职责                                                                      |
| -------------------------------------- | ----------------------------------------------------------------------- |
| `string? WebRoot`                      | 定位 `AppContext.BaseDirectory\Assets\vditor`；缺失返回 null                   |
| `IReadOnlyList<string> MissingFiles()` | 逐个列出缺哪个文件，供诊断文案直接用（不要只说 "资源缺失"）                                         |
| `bool IsRuntimeAvailable()`            | `CoreWebView2Environment.GetAvailableBrowserVersionString()` 抛异常 = 缺运行时 |
| `string BuildIndexHtml(theme, mode)`   | 生成最小宿主页（见第 3 节），注入 Vditor 初始化与主题                                        |

### 1.3 `src/Jietu/Services/Markdown/EditorBridge.cs`

全模块**唯一**允许 C# ↔ JS 通信的地方。



| 方向      | 消息                          | 说明                             |
| ------- | --------------------------- | ------------------------------ |
| JS → C# | `ready`                     | 页面与 Vditor 初始化完成，此后才允许下发内容     |
| JS → C# | `change{markdown, version}` | 内容变化，宿主侧合并节流 150 ms，过期版本直接丢    |
| JS → C# | `save{reason}`              | Ctrl+S / 工具栏保存                 |
| JS → C# | `openLink{url}`             | 只放行 http/https，其余丢弃并提示         |
| JS → C# | `pasteImage{name, base64}`  | 落盘到文档同级 `img\`，回写相对路径          |
| JS → C# | `error{message}`            | Vditor 内部异常，转状态栏不提窗            |
| C# → JS | `setMarkdown`               | **仅 "打开文件" 允许用**，其余场景禁止（会毁撤销栈） |
| C# → JS | `setTheme` / `setMode`      | 跟随系统深浅色 / 切 IR・WYSIWYG・SV      |
| C# → JS | `ping`                      | 心跳，用于判断页面是否假死                  |

### 1.4 `src/Jietu/Services/Markdown/MarkdownSession.cs`

编辑状态机，不碰 UI。



* 字段：`Path`、`IsDirty`、`Encoding`、`HasBom`、`LastSavedText`、`SaveState`

* **保存单飞**：`SemaphoreSlim(1,1)` + 复用同一 `Task`；重复调用返回同一个 Task，按钮侧据此禁用

* **写入取最新快照**：入队时取 "当前文本"，不是入队瞬间的副本（避免旧内容覆盖新内容）

* 自动保存：空闲 2 s 且内容有变化才写，不叠加写队列

* `TryClose()`：脏 → 保存 / 不保存 / 取消

### 1.5 `src/Jietu/MarkdownWindow.xaml` + `.cs`



```
┌ 标题栏（WindowChrome.App 复用）──────────────────────────┐
│ 文件  |  编辑  |  视图            [ 保存状态 ● / ⟳ ]      │
├──────────────────────────────────────────────────────────┤
│ （左侧大纲面板，可折叠：Vditor 自带 outline）              │
│ ┌──────────────────────────────────────────────────────┐ │
│ │  WebView2（Vditor IR）                                │ │
│ └──────────────────────────────────────────────────────┘ │
├──────────────────────────────────────────────────────────┤
│ 字数 1234 · UTF-8 · E:\notes\a.md · [撤销可用/不可用]     │
└──────────────────────────────────────────────────────────┘
```



* 复用 `WindowChrome.App(window, TitleBar, Root)`（自动拿到 DWM 亚克力与深浅色）

* 快捷键：`Alt+M` 唤出、`Ctrl+S` 保存、`Ctrl+O` 打开、`Ctrl+Shift+S` 另存为、`Ctrl+N` 新建

* 页面加载失败 / 运行时不存在的**降级页**：一页中文说明 + 打开下载页的按钮 + 「继续用记事本式纯文本编辑」入口（不白屏）

* 关闭拦截：脏标记走 `TryClose()`；`AppHost.Shutdown` 调 `AllowClose()`

### 1.6 `src/Jietu/MarkdownWindow.FileOps.cs`（拆分）

文件选择器、最近文件、另存为、拖放校验。全部走 `FileOpenPicker/FileSavePicker` + `InitializeWithWindow`（与 `PasswordWindow.Transfer.cs` 同一写法，无包应用必须这样初始化，否则弹不出）。



***

## 2. 修改的现有文件（4 处，改动面可控）



| 文件                                                                              | 改动                                                                                               | 行数量级   |
| ------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ | ------ |
| `src/Jietu/Jietu.csproj`                                                        | 显式 `PackageReference Microsoft.Web.WebView2 1.0.3719.77`；`Assets\vditor\**\*` 以 Content 复制到输出    | 2\~6 行 |
| `src/Jietu/AppHost.cs`                                                          | 字段 `_markdownWindow`；`OpenMarkdown(path)`；`EnsureMarkdownWindow()`；`Shutdown()` 里 `AllowClose()` | \~20 行 |
| `src/Jietu/Services/TrayMenuModel.cs`                                           | 密码库下方加一行「Markdown 笔记」（含快捷键提示）                                                                    | 5 行    |
| `Services/SettingsService.cs` + `SettingsApplier.cs` + `SettingsWindow.xaml.cs` | `AppSettings` 加 `MarkdownHotkey`、`RecentMarkdown`；注册 / 注销热键；设置页加一行                               | \~30 行 |

`TrayCommand` 枚举补 `ShowMarkdown`，`TrayController` 的分发补一个 case（与 `ShowVault` 同构）。

### csproj 的两个注意点



1. **WebView2 包已是传递依赖**（`WindowsAppSDK.WinUI` 依赖 `Microsoft.Web.WebView2 1.0.3719.77`），`.nupkg-cache` 里已有该包，离线构建不受影响。显式写一条只是为了锁定版本，防止将来升级 WindowsAppSDK 时被顺带改掉。

2. 如果 `Assets\` 下已有 `Content Include="Assets\**"` 这类通配，新增项要写成 `Update` 而不是 `Include`，否则报 `NETSDK1022` 重复项。



***

## 3. Vditor 资源落地（离线命门）

### 3.1 目录



```
src/Jietu/Assets/vditor/          ← 把 Vditor 官方 dist 原样拷进来（index.min.js、index.css、js/、images/）
src/Jietu/Assets/vditor-host/index.html   ← 宿主页（由 EditorAssets 生成或静态存放）
```

构建后落在 `<exe 目录>\Assets\vditor\...`。`artifacts\publish` 会带上它们 → **Inno Setup 的&#x20;**`[Files]`**&#x20;与 portable ZIP 都无需改动**（两者都是递归收 `artifacts\publish\*`）。

### 3.2 离线加载方式：虚拟域名映射（关键）

不能用 `file://`（Chromium 下 `file://` 的 origin 为 null，Vditor 按需 `fetch` 的 js 会被同源策略拦），也不要用 `--disable-web-security`。正确做法是 WebView2 官方的虚拟主机映射：



```
webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
    "snapflow.local",
    assetsDir,                                    // <exe>\Assets
    CoreWebView2HostResourceAccessKind.Allow);
webView.CoreWebView2.Navigate("https://snapflow.local/vditor-host/index.html");
```

宿主页里：



```
new Vditor('editor', {
  mode: 'ir',
  cdn: 'https://snapflow.local/vditor',   // ← 所有按需加载的 highlight/katex/mermaid 都走本地
  cache: { enable: false },                // ← 关掉 Vditor 自己的缓存，保存由宿主负责
  ...
});
```

三个必须项：



* `cdn` 指向本地虚拟域（否则断网 = 空编辑器，这是本模块最容易翻车的一条）；

* `cache.enable = false`（否则 Vditor 的 localStorage 缓存会和宿主的自动保存互相覆盖）；

* `UserDataFolder` 指到 `%LOCALAPPDATA%\SnapFlow\webview`（不指定会在 exe 同级建 `EBWebView`，装到 `Program Files` 下直接失败）。

### 3.3 验收方法

拔网线（或 hosts 屏蔽 `unpkg.com` / `cdn.jsdelivr.net`）后打开文档：标题、列表、表格、代码高亮、公式、流程图必须全部正常。只要有一项要去网上拉，就是没做完。



***

## 4. 安装器与绿色版

### 4.1 `installer/Jietu.iss`（在 `[Code]` 里加 `InitializeSetup`）

检测 WebView2 Runtime 产品 GUID `{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}` 的 `pv` 值：



* `HKLM\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{GUID}`

* `HKCU\Software\Microsoft\EdgeUpdate\Clients\{GUID}`

存在且 `pv` 非空、非 `0.0.0.0` = 已安装。

缺失时：**一条中文提示框，不 Abort 安装**—— 说明 "Markdown 编辑器需要 WebView2 运行时，其它功能不受影响"，给下载链接（`https://go.microsoft.com/fwlink/p/?LinkId=2124703`），用户点 "继续安装" 照常完成。

> 不在 v1 内置运行时安装任务；如果后面发现缺运行时的用户比例高，再加 
>
> `[Tasks]`
>
>  里的联网引导项。

### 4.2 绿色版降级

`EditorAssets.IsRuntimeAvailable()` 为 false → Markdown 窗口显示降级页（说明 + 复制链接）+ 「以纯文本方式打开」（内部退回到 `TextBox` 只读 / 可编辑，保证功能不归零）。

### 4.3 自检

`Services/SelfTest.cs` **不要**新增 WebView2 相关项：CI 与 `--self-test` 是无界面环境，初始化 WebView2 会拖慢甚至失败。新增自检只覆盖 `MarkdownFileStore` 的编码与原子写。



***

## 5. 分步施工（每步独立可验证，不做大爆炸）



| 步     | 内容                                           | 验证方式                                             |
| ----- | -------------------------------------------- | ------------------------------------------------ |
| **1** | `MarkdownFileStore` + 单元测试（先不碰 UI）           | `dotnet test` 全绿；手工喂一个 GBK 编码的 md，读→写→再读内容一致     |
| **2** | `EditorAssets` + 宿主页，独立窗口手工跑通 "打开 → 编辑 → 保存" | 断网环境下表格 / 代码 / 公式正常；改完保存后文件内容与编辑器一致              |
| **3** | `EditorBridge` 双向 + 节流 + 脏标记 + 撤销栈规则         | 连续打字 10 秒，保存写入次数为 0（未到 2 s 空闲）；Ctrl+Z 能退回 10 步以上 |
| **4** | `MarkdownWindow` 外壳 + 托盘 + `Alt+M` + 设置页     | 热键唤出、单实例、深浅色跟随、关闭脏文档有三选确认                        |
| **5** | 异常路径：只读、占用、磁盘满、文件被删、大文件、草稿恢复                 | 逐个手工造：`attrib +R`、另一个进程独占、拔盘、2 MB md             |
| **6** | 安装器检测 + 绿色版降级页                               | 装一台没有 WebView2 的虚拟机（或临时改注册表）验证提示文案               |
| **7** | 打包：`installer\build.ps1` 全流程 + 断网人工回归        | `dist` 里 zip 体积增量在预期内（预计 +5\~8 MB）；断网全功能可用       |

依赖顺序：1 → 2 → 3 → 4，5/6/7 可与 4 并行。



***

## 6. 单测清单（进 `tests/Jietu.Tests`，照 `VaultSaveSchedulerTests` 的写法）



1. 编码往返：UTF-8 有 BOM / 无 BOM / GB18030，读→写→读，字节完全一致

2. 空白内容：全空格 / 全换行 → 拒绝写盘，原文件不变

3. 原子写：写 `.tmp` 后模拟中断 → 原文件未损坏，`.bak` 可恢复

4. 保存单飞：并发 10 次 `SaveAsync` → 实际写入 1 次，且落盘内容是最新文本

5. 草稿：写入 → 不删 → `TryRecoverDraft` 能读回；正常保存后草稿被清掉

6. 路径校验：`../` 穿越、非法字符、超长路径、目录不存在

7. 阈值：2 MB / 5 万行边界值 → 正确返回 `TooLarge`



***

## 7. 风险登记



| #  | 风险                              | 处置                                        |
| -- | ------------------------------- | ----------------------------------------- |
| R1 | 多标签 = 多 WebView2，内存翻倍           | v1 不做多标签（见第 0 节）                          |
| R2 | 大文件进 WebView2 卡顿                | > 2 MB 切只读预览，顶部提示 "已切换为预览模式"              |
| R3 | 中文输入法候选窗在 Win10 上偶发错位           | 先观察；不因此改架构（Chromium IME 是成熟路径）            |
| R4 | Vditor 升级改动 HTML 结构，导致宿主页失效     | dist 固定版本入库、不跟 npm latest；升级单独提一次验证       |
| R5 | WebView2 渲染进程崩溃（低内存 / 显卡驱动）     | 监听 `ProcessFailed` → 提示 + 用内存快照 reload 一次 |
| R6 | 用户把 md 放在 OneDrive / 网络盘，写入慢或超时 | 异步写 + 超时 5 s + 明确提示，不阻塞 UI 线程             |



***

## 8. 明确不做（v1）



* 文件夹树 / 全库索引 / 全文搜索

* 导出 PDF / HTML / Word

* 图片拖拽上传图床

* 双击 `.md` 关联打开（要改注册表 + 安装器文件关联）

* AI 回答 / OCR 文字一键存为笔记（v1.1，与现有 `AiVisionWindow`、`CodeExtractService` 对接）

* 多标签、分屏并排两个文档

***

## 9. 实施进展（2026-11-17）

### 9.1 已完成并验证

| 步骤 | 产物 | 状态 |
| -- | -- | -- |
| Step 1 文件层 | `MarkdownFileStore.cs`（编码识别 / 原子写 / 草稿）+ 16 例单测 | 完成 |
| Step 2 资源层 | `Assets/vditor/dist`（Vditor 4.0.1，白名单裁剪后 **5.63 MB / 56 文件**）、`Assets/vditor-host/index.html`、`EditorAssets.cs` + 6 例单测 | 完成；资源已随构建复制进输出目录 |
| Step 3 会话与桥 | `MarkdownSession.cs`（写盘单飞 / 快照基线 / 代际号）、`EditorBridge.cs`（虚拟域映射 / 消息线 / 白屏兜底）、`EditorWire` | 完成，14 例单测 |
| Step 4 窗口与入口 | `MarkdownWindow.xaml` + `.xaml.cs`、托盘「Markdown 笔记」、`Alt+M`（热键 id 4）、`LastMarkdownPath` 续开 | 完成，已真机验证 |
| Step 5 异常路径 | 外部改动冲突三选、崩溃草稿恢复、只读/占用「另存为」引导、自动保存遇冲突暂停、对话框统一等 `XamlRoot` 就绪 | 完成 |
| Step 6 安装器 | `Jietu.iss` 的 `InitializeSetup` 检测 WebView2（只提示、不中断安装） | 脚本已写入，已随打包完整编译通过 |

测试总数 **284 例全绿**（原 258 + 新增 26）。

### 9.2 真机验证记录

* 启动 Debug 版并向消息窗口投递 `WM_HOTKEY(4)`：Markdown 窗口正常弹出，WebView2 初始化成功（`%LOCALAPPDATA%\SnapFlow\webview\EBWebView` 被创建），未在 exe 同级生成目录。
* 编辑器渲染正常：Vditor 工具栏（标题 / 加粗 / 斜体 / 列表 / 表格 / 撤销重做 / 编辑模式 / 大纲）中文界面齐全；表格能渲染成所见即所得，说明 lute 引擎已从本地虚拟域加载成功。
* 空文档干净：首屏不再出现 Vditor 自带的 `col1/col2/col3` 示例表格。

### 9.3 施工中踩到并已解决的坑（维护必看）

1. **`CoreWebView2Environment.CreateAsync` 的 WinRT 投影签名与文档不一致**：2 参、3 参调用都报 `CS1501`。改用官方支持的环境变量 `WEBVIEW2_USER_DATA_FOLDER` 指定数据目录，再 `EnsureCoreWebView2Async(null)`。既避免在 exe 同级生成 `EBWebView`，也不依赖那个投影签名。
2. **消息线键名必须小写**：页面读 `msg.type` / `msg.payload`，而 `System.Text.Json` 默认输出 `Type` / `Payload`，一错就是"编辑器永远收不到内容"。已在 `EditorWireMessage` 上用 `[JsonPropertyName]` 钉死，`EditorWireTests` 守着。
3. **宿主页必须是磁盘上的真实文件**：`NavigateToString` 的页面 origin 为空，Vditor 按需 `fetch` 的 lute/highlight 会被同源策略拦。页面固定在 `Assets/vditor-host/index.html`，走虚拟域名。
4. **`Vditor` 构造时会带一段默认示例表格**（`value` 未给时 IR 模式首屏出现 `col1/col2/col3`）。已在 `after` 回调里 `setValue("")`，且此时 `booted=false`，不会被误报成用户编辑。
5. **保存的"同步完成"路径**：本地小文件常在第一个 `await` 前就写完；若不留 `task.IsCompleted` 检查就回填单飞标记，后续保存会一直拿到已完成的旧任务，再也写不进磁盘。已加 `IsCompleted` 检查 + `ContinueWith` 兜底 + 代际号防串档。
6. **`ContentDialog` 在窗口刚 `Activate` 的瞬间拿不到 `XamlRoot`**：`Present()` 里 `Activate()` 后立刻 `OpenPath()`，此时 `Root.XamlRoot` 仍为 null，`dialog.ShowAsync()` 直接抛 `This element does not have a XamlRoot`（真机日志实测抓到）。已把所有对话框收敛到 `ShowDialogAsync(dialog)`：先轮询等 `Root.XamlRoot` 非空（最多约 1 秒）再赋给 dialog 并 Show，拿不到就跳过提示而不崩。

### 9.4 与原计划的差异

* **多标签已从 v1 移除**（用户已同意）：单窗口单文档 +「上一次打开的笔记」自动续开。
* **`MarkdownWindow.FileOps.cs` 未拆分**：文件操作目前约 90 行，与窗口逻辑同处一文件；等异常路径补齐后再判断是否值得拆。
* **自动保存的防抖计时放在窗口层**（`DispatcherQueueTimer`，空闲 2 秒），`MarkdownSession` 只负责状态与写盘单飞——UI 计时器比在 Session 里再养一个定时器更省，也避免跨线程回调。

### 9.5 仍未完成

* **真实断网的人工验收**：资源侧已核实（`Assets/vditor` 59 个条目 / 5.63 MB 全在发布包里、宿主页指向本地虚拟域、表格渲染已在真机验证），但"拔网线后逐项点一遍标题/列表/表格/代码高亮/公式"还需要人工做一次。
* **设置页第四项的肉眼确认**：XAML 与事件处理已编译通过（`RowTileBlueStyle`、`RowGlyphBlueBrush`、`OnMarkdownHotkeyClick` 全部解析成功），但没在真机上打开设置页看过排版。

### 9.6 已知但暂不修

* 粘贴/拖入图片时 Vditor 默认把它转成 base64 内嵌，会让文档迅速变大。v1 不动（不崩、不丢），留到图片落盘方案（`AppPaths\images` + 相对链接）时一并处理。

### 9.7 打包结果（2026-11-17）

`installer\build.ps1` 全流程跑通（publish → ISCC → 便携 ZIP → `--self-test` → SHA256 → Release Notes）：

| 产物 | 大小 |
| -- | -- |
| `dist\SnapFlow-Setup-v1.2.0.exe` | 45.9 MB |
| `dist\SnapFlow-v1.2.0-win-x64-Portable.zip` | 70.3 MB |
| `dist\SHA256SUMS.txt`、`dist\RELEASE_NOTES.md` | 已生成 |

核验项：

* 便携 ZIP 内 `Assets/vditor/*` 共 59 个条目、解压 5.63 MB；`Assets/vditor-host/index.html` 在包内。
* `Microsoft.Web.WebView2.Core.dll`、`.Core.Projection.dll`、`WebView2Loader.dll` 三个都在包内。
* `--self-test` 通过（无界面自检不涉及 WebView2，符合第 4.3 节的设计）。
* 安装器 `[Code]` 段的 `InitializeSetup` 随 ISCC 完整编译通过。
* `RELEASE_NOTES.md` 与便携版 `使用说明.txt` 已补上 Markdown 模块、`Alt+M` 与 WebView2 依赖说明。
* 体积增量：Vditor 裁剪资源 5.63 MB + WebView2 三个 DLL 约 3 MB，落在计划预期区间。
### 9.8 前端对标 Typedown（2026-11-17）

目标：把 Markdown 编辑页从「Vditor 默认皮」升级到 Typedown / Typora 的观感与手感。定位不变——**Vditor 只当渲染内核，排版、工具栏、侧栏全部自己接管**。

改动清单：

* **正文排版**：CSS 变量体系（`--sf-bg/--sf-panel/--sf-fg/--sf-fg-soft/--sf-fg-dim/--sf-line/--sf-hover/--sf-code-bg/--sf-accent/--sf-quote-bg/--sf-shadow`）随 `body[data-theme]` 切换深浅色；内容 768px 居中、`padding: 22px 44px 32vh`、16px / 行高 1.82；h1 1.92em、h2 1.5em 带下边框、h3 1.24em；引用左侧 3px 强调条 + 淡底；行内代码与代码块圆角 10px；表格紧凑；图片圆角；`hr` 细线。
* **工具栏瘦身**：透明底、1px 细下边框、无阴影，图标按钮 28px 圆角 6 + hover 淡底，字数计数器弱化到 11px。
* **大纲改为自建抽屉**：Vditor 自带的 `.vditor-outline` 在本项目实测一条都不渲染，改为页面自己从 `editor.getValue()` 逐行解析 `#`~`###`（跳过 ``` / ~~~ 围栏）生成条目到 `#sfOutline`；点击按序号 `scrollIntoView` 跳到对应 `h1/h2/h3`；`scheduleOutline()` 600ms 防抖，绑在 input 回调，`after` / `setMarkdown` 各补一次。
* **专注模式**：`body.sf-focus` + `.sf-dim`，`selectionchange` 时找出光标所在顶层块，其余块淡化到 `opacity .34`。
* **空文档提示** `#emptyHint`：真空文才显示"开始写点什么 / 直接打字即可排版 · Ctrl + S 保存"。
* **模式按钮移入窗口标题栏**：`OutlineToggle`（☰，F9）/ `FocusToggle`（◎，F8），`Checked`/`Unchecked` → `EditorBridge.Post("setOutline"/"setFocus")`；页面内 F8/F9 切换后经 `uiState` 回传，宿主 `OnEditorUiState` 把按钮拨到同一边；编辑器 ready 后补发一次状态（避免用户抢在启动前点按钮被桥丢弃）。

四个真机坑（均已修）：

1. **自定义 toolbar item 必崩**：Vditor 4 内部点击派发直接取 `item.click`，自定义项没有 → `Uncaught TypeError: n.click is not a function`，整页进入降级页。**结论：模式按钮一律放在窗口 chrome，不进工具栏。**
2. **`Click` 事件里读 `IsChecked` 拿到旧值**：首次点击上报 `{"body":"","lastMsg":"setOutline:off"}`，`body` 类没加上。改用 `Checked` / `Unchecked`。
3. **内置 outline 渲染 0 条目**：`outline.enable: true` + `position: left` 时面板容器存在、`outlineItems = 0`，不可用。
4. **自动化点击容易点错按钮**：标题栏按钮密集，按截图估算坐标会命中隔壁（点 ☰ 实际点到 ◎，正文"变灰"是专注模式而不是 bug）。改用 UIAutomation 取工具提示名 + 逐段扫描 x 偏移定位，最终 `☰ ≈ 740`、`◎ ≈ 790`（1100 宽窗口）。

验证（真机 1100×760）：默认排版、大纲抽屉（16 条目录、正文右移 262px、工具栏不被抽屉遮挡）、专注模式（光标段落清晰、其余淡化）三态均截图确认。

仍未做：查找替换、图片灯箱预览、打字机模式、F8/F9 的全局热键绑定（目前只在编辑器页面内生效）。

### 9.9 前端第二轮打磨与 v1.2.2（2026-11-19）

v1.2.1 交付后用户反馈"页面还不够"，对着真机截图逐项修，本轮只动 `Assets\vditor-host\index.html`（前端），C# 侧除调试日志上限外无改动。

**视觉与排版**

| 问题 | 处理 |
| -- | -- |
| 段间距过大，标题被大空档撕裂 | `p` margin 收到 `.62em`；`.vditor-ir .vditor-reset > .vditor-ir__node` 的节点 margin 归零；`hr` 收到 `1.6em` |
| 正文偏窄、左右留白过头 | `max-width` 768 → **820px**，`padding: 40px 44px 32vh`，`margin: 0 auto`（Vditor 会给 `pre.vditor-reset` 写内联 `padding:10px 142px`，必须 `!important` 才能压住） |
| 引用块正文发灰 | `blockquote` 内文字改回 `var(--sf-fg)`，只留左侧 3px 强调条与淡底 |
| 页面出现白色分块 / 底部灰条 | `.vditor-content`、`.vditor-ir`、`.vditor-wysiwyg`、`.vditor-preview` 统一 `background: var(--sf-bg) !important`；`.vditor-resize` 隐藏 |
| 滚动条太粗太抢眼 | 8px、track 透明、thumb 用 `--sf-line` + `2px` 透明边 + `background-clip: content-box` |
| 大纲抽屉压住工具栏 | 抽屉 `top` 由 0 改 `40px`，正好卡在工具栏下沿 |

**关键发现：标题左侧那枚 "H1/H2/H3" 标签**

连续三轮排查都指向"它不存在于 DOM"——`probe` 扫 `.vditor-ir *` 找 `textContent === "H1"` 恒为 `none`，给 `.vditor-ir__marker*` 加 `display:none !important` 乃至 `opacity:0 + width:0 + font-size:0` 全部无效。最后在 `index.css` 里按**字符串常量**（而不是 `attr()`）检索才找到真身：

```css
.vditor-ir .vditor-reset > h1:before, … > h6:before {
  float: left; margin-left: -29px; content: 'H1'; color: var(--second-color);
}
```

它是**标题元素的 `::before` 伪元素**，内容写死在样式表里，跟 `--marker` 系列毫无关系。修法是整组关掉：

```css
.vditor-ir .vditor-reset > h1:before … > h6:before,
.vditor-ir div[data-type="link-ref-defs-block"]:before,
.vditor-ir div[data-type="footnotes-block"]:before,
.vditor-ir .vditor-toc:before { content: none !important; display: none !important; }
```

顺带把 `#`、`**` 这类行内语法标记压到 `opacity .34`、`.78em`，阅读态只剩排版结果，标题左对齐，观感与 Typora 一致。

**教训**：查"某个字从哪来"时，只 grep `content: attr(…)` 会漏掉 `content: 'H1'` 这种写死的字符串；且**伪元素不会出现在 `textContent` 里**，先用 DOM 扫文本的做法对它天然失效，应该直接搜样式表里的 `content:` 常量。

**自己造成的坑（第二次）**：给 `postDebug()` 加诊断字段时多留一行 `}));`，整段内联 JS 语法错误，页面卡在"正在启动编辑器…"，Vditor 根本不启动，而日志里**没有任何 error**。结论：改完 `index.html` 必须 build + 真机截图，光看构建成功会漏。

**调试代码清理**：`postDebug()` 保留为手动工具（DevTools 里敲 `postDebug()` 即可把 `body/outlineItems/dimCount/content/reset/markers` 写进 `log.txt`），但**去掉了 `after` 里的 `setTimeout(postDebug, 3000)` 自动调用**，正常使用不再往日志写调试行；`EditorBridge` 的 debug 摘要上限保留 1500 字符。

**验证与打包**

* 284 项单测全绿。
* 真机三态重截：默认（820 宽居中、标题无标签、段距紧凑）、大纲抽屉（16 条、正文右移 262px、不遮工具栏）、专注模式（光标块清晰、其余淡化）。
* `Jietu.csproj` `<Version>` 1.2.1 → **1.2.2**，`installer\build.ps1` 跑通：`SnapFlow-Setup-v1.2.2.exe`（48,107,720 B）、`SnapFlow-v1.2.2-win-x64-Portable.zip`（73,724,330 B）、`SHA256SUMS.txt`、`RELEASE_NOTES.md`，`--self-test` 通过。
* **注意**：`build.ps1` 内部直接调 `dotnet`，本机 `dotnet` 不在 PATH 时会 `CommandNotFoundException`。跑之前先 `$env:PATH = "C:\Program Files\dotnet;$env:PATH"` 再执行脚本。

### 9.10 阅读优先：默认只读、工具栏默认隐藏（2026-11-19，未打包）

用户反馈"顶部这坨太复杂"、"默认就弄成阅读模式"。这一轮把"打开即读、单击即写"的模型落到实现上。

**做法（关键取舍）**

一开始想用 `editor.setPreviewMode("preview")` 切 Vditor 自带的预览面板当阅读态。实测两个硬伤：

1. 切回 `editor` 后预览面板仍占着一半宽度，正文被挤到屏幕右侧（`.vditor-sv` 同理会抢左半），必须再靠 CSS 抢回布局。
2. 启动时 `setPreviewMode("preview")` 依赖异步渲染，`after` 阶段调用时机早，页面会**整块空白**。

最终放弃预览面板，改成**同一份 IR 容器两种状态**：

| | 阅读态（默认） | 编辑态 |
| -- | -- | -- |
| 工具栏 `.vditor-toolbar` | `display:none` | 显示，且从 20 项精简到 10 项 |
| 正文 `pre.vditor-reset` | `contenteditable="false"` | `contenteditable="true"` |
| 语法标记 `#` `**` | 完全隐藏 | 淡到 `opacity .34` |
| 标题栏 ☰ / ◎ | 隐藏（只有打开/保存） | 显示 |
| 进入方式 | 单击正文（有选区时不打断） | — |
| 退出方式 | — | `Esc` |

好处：两态像素级一致、切换零重排、不依赖预览面板的异步渲染。

**踩到的坑**

* Vditor 对只读正文有默认样式 `.vditor-ir pre.vditor-reset[contenteditable="false"] { opacity: .3; cursor: not-allowed }`，直接切只读会整页发灰。必须按回去（`opacity:1`、`cursor:text`）。
* `.vditor-sv`（分屏源码容器）在编辑态 `display:block` 且占 546px，正文被挤到右半屏。排查手段是临时往 `log.txt` 打 `.vditor-content` 各子容器的 `width/x/display/flex`，一眼看出是 `vditor-sv` 而不是 `vditor-preview` 在抢位。
* 工具栏精简后的清单：`headings bold italic | list ordered-list quote | code undo redo`（去掉删除线、任务列表、分隔线、行内代码、表格、edit-mode）。
* 阅读态底部有一条 4 秒淡出的提示"单击正文开始编辑 · Esc 回到阅读"，只在有内容时出现。

**状态**：已 `dotnet build` 通过、真机三态截图确认；按用户要求**暂不打包**，`dist` 仍是 v1.2.2。

### 9.11 第三轮：读写正确性 + 交互补齐（2026-11-20，未打包）

这一轮不再改"看起来怎么样"，专治"用起来别扭"和"存得对不对"。前端集中在 `Assets\vditor-host\index.html`，
C# 侧动了 `EditorBridge` / `MarkdownWindow` / `MarkdownSession`。

**前端（index.html）**

| 问题 | 处理 |
| -- | -- |
| 空白文档首屏写着"直接打字即可排版"，但阅读态 `contenteditable=false`，一个字也敲不进去 | `setMarkdown` 里判空：空文档直接 `enterEdit()`，有内容才留在阅读态 |
| 每敲一个字就 `getValue()` 全文 → JSON → 过一次进程边界，长文档打字发滞 | 页面侧 140 ms 合并上报；`input` 回调改用 Vditor 递进来的 `value`，省一次 `getValue()` |
| 合并上报会吞掉"打完最后一个字立刻 Ctrl+S" | `flushChange()` 挂在 Ctrl+S、退出编辑、窗口失焦上；宿主另有 `getText` 兜底 |
| 大纲逐行扫 Markdown：长文档每次都要全文切分，且引用块里的标题会与跳转序号错位 | 改为从 DOM 取**顶层** `h1~h4`（剔除 `.vditor-ir__marker` 得到干净标题），条目与跳转目标同源；新增 h4 层级 |
| 大纲没有"我在哪" | 滚动时按 `getBoundingClientRect` 找当前章节并高亮（`.sf-outline-active`），rAF 节流 |
| 阅读态没有工具栏时抽屉仍下移 40px，顶部留一条缝 | `body:not(.sf-editing) #sfOutline { top: 0 }` |
| 笔记里没法找关键词（WebView2 没有浏览器查找面板） | 新增查找栏：Ctrl+F 唤出，输入即时计"共 N 处"，Enter / Shift+Enter 上下跳，Esc 收起；命中用 `window.find` 定位，**不改 DOM**，不影响撤销栈 |
| F5 / Ctrl+R 会整页重载（撤销栈清零）、Ctrl+P 弹打印框 | 页面级拦截并 `preventDefault` |
| 阅读态点图片 = 顺手进入编辑，而不是"想放大看" | 新增灯箱：点图全屏预览，再点或 Esc 关闭 |
| 进编辑时 `focus()` 把光标块滚到视口中间，页面自己跳一下 | `focus({ preventScroll: true })` |
| 细节 | 选中色改强调色淡底、列表 marker 弱化、标题 `scroll-margin-top`、大纲当前项/空态样式 |

**C# 侧**

| 问题 | 处理 |
| -- | -- |
| 保存读的是内存里的节流文本，可能少最后几个字 | `EditorBridge.RequestTextAsync()`：保存前向页面要一次"此刻全文"（600 ms 超时回落内存文本）；`MarkdownSession.Generation` 防止等回应期间换了文档把旧文本写进新会话 |
| 焦点不在 WebView 里时 Ctrl+S 完全没反应（只有网页自己拦到才算） | 窗口加 `KeyboardAccelerator`：Ctrl+N / Ctrl+O / Ctrl+S / Ctrl+Shift+S |
| 没有"新建" | 标题栏加「新建」按钮 + Ctrl+N；复用窗口不重建 WebView2 |
| 脏了没有视觉提示，只能盯状态栏 | 文件名左侧一颗强调色圆点，随 `MarkdownSession.IsDirty` 显隐 |
| 状态栏只有路径和一句话 | 补「N 字 · UTF-8/UTF-8 BOM/GB18030」，字数按非空白字符计 |
| 页面 `post("error")` 会把编辑器整块换成降级页（一个图片 404 就会丢掉正在写的现场） | 新增 `EditorBridge.PageError`：已 ready 的脚本异常只记日志 + 状态栏；只有"还没 ready 就失败"才走降级页 |
| 切文档/关窗口时旧的空闲自动保存计时器还会触发一次 | `OpenPath` / `NewDocument` / `CloseWithSave` 里统一 `Stop()` |
| 保存单飞标记在"瞬时写完"的路径上靠 `IsCompleted` 特判清位，`await SaveAsync()` 返回时标记偶尔还挂着（`SaveAsync_IsSingleFlight` 会偶发失败，保存按钮也可能一直灰着） | 改成 `TaskCompletionSource` 收口：先清标记、再完成返回的 Task，语义变成"await 回来时一定已不是保存中" |

**验证**

* `dotnet build -c Release`：通过（Debug 输出被正在运行的 SnapFlow.exe 锁着，改 Release 验证）。
* `dotnet test -c Release`：**284 例全绿**，连跑三次稳定（其中 `SaveAsync_IsSingleFlight` 原本会偶发失败，见上表单飞那行）。
* 新增 `scripts/markdown-page-smoke.js`：用最小 DOM 桩在 Node 里跑宿主页内联脚本，断言"空文档进编辑 / 有内容回阅读 / Ctrl+F 计数 / Enter 跳转 / F9·F8 上报 / Ctrl+S flush / getText 回包 / 点正文进编辑"共 9 项，全绿。
  > 这类"拼错一个名字整页卡住"的错误构建查不出来，只能真机白屏才发现，所以留一个不依赖 WebView2 的冒烟入口：`node scripts/markdown-page-smoke.js`。

**真机验证时又抓到一个丢稿路径（已修）**

点「新建」拿到一篇未命名笔记，这时按 Alt+M（或点托盘图标）把窗口拎到最前面，会被 `Present()` 里
"接着上次的笔记"那段逻辑直接换回上次的文件——**这条路径没有任何确认对话框**：

* 已经写了两行的稿子直接被顶掉；
* 即使一个字没写，标题栏也会莫名其妙从「未命名」变回上次的文件名。

修法两条：

1. `Present()` 自动恢复的前置条件加 `!_session.IsDirty && Text.Length == 0`——有未保存内容绝不自动换文档；
2. 新增 `_restoreLastDone`：每次唤出只恢复一次（`NewDocument` 置位、`CloseWithSave` 复位），
   所以"新建 → Alt+M"现在是稳定的空笔记，"关闭窗口 → Alt+M"仍然接着上次的笔记。
3. 顺带把 `Present(path)` 这条外部入口也接到 `ProtectDirtyAsync`，不再绕过未保存保护。

**真机验证记录（Debug，运行目录 `.dev-run\app`，pid 17248）**

| 场景 | 结果 |
| -- | -- |
| 阅读态打开 `ai.md` | 标题栏只有『新建 / 打开 / 保存』，☰ 与 ◎ 隐藏，无格式工具栏，正文 820px 居中、标题无 H1 标签 |
| `Ctrl+F` | 右上角出现查找栏（输入框 + `—` 计数 + ↑ ↓ ✕），不挡正文 |
| `F9` 大纲 | 抽屉标题『大纲 · 16』、层级缩进正确、**首条高亮**、抽屉贴顶与内容区齐平且不遮挡正文 |
| 点『新建』 | 文件名变『未命名』，工具栏自动浮出（空文档直接进编辑态），☰ / ◎ 出现 |
| 输入文字 | 文件名左侧出现强调色小圆点（脏标记），右下计数随输入变化 |
| 新建后再按 `Alt+M` | 保持『未命名』、正文内容不丢（修复前会变回 `ai.md`） |
| 关窗后按 `Alt+M` | 正常回到 `ai.md` |
| 状态栏 | 左：完整路径；右：`3,884 字 · UTF-8` + `已打开`（字数按非空白字符，UTF-8 正确识别） |

> 运行方式：`scripts\dev.ps1 -Mode run`。产物跑在 `.dev-run\app`，与 `bin` 分离，所以后续构建不会再被运行中的 exe 锁住（上一轮就是因为这个只能拿 Release 验证）。截图与按键脚本（ctypes 抓屏 / keybd_event / WM_CLOSE）都在 `.dev-run` 里，不属于仓库产物。

### 9.12 第四轮：查找替换 + 焦点归还 + 复制放行（2026-11-20，未打包）

**前端（index.html）**

| 改动 | 说明 |
| -- | -- |
| 查找栏升级为查找 + 替换 | 第二行替换行（替换 / 全部），Ctrl+H 或「替换」按钮展开；替换走 `execCommand("insertText")`，撤销栈不受影响；Tab 在查找框/替换框之间直接循环（中间隔着按钮，默认 Tab 要按四五下） |
| 替换的死循环防护 | 全部替换先把插入符挪回正文开头、再关掉 wrapAround 顺序扫一遍——否则「a→aa」这类替换文本包含关键词时会反复命中刚写进去的字；循环上限 = 预计命中数 |
| `flushChange(force)` | 全部替换后强制 flush 一次；原来 `changePending` 为 false 时 flushChange 直接 return |
| `openFind` 消息 | 宿主 KeyboardAccelerator 转发 Ctrl+F / Ctrl+H；打开时焦点永远先落查找框（替换行的入口打开时查找词往往还没填） |
| 阅读态放行 `.vditor-copy` | **发现 Vditor 在 IR 代码块右上角自带复制按钮**（`pre:hover .vditor-copy`，隐藏 textarea + execCommand copy）。自研的悬浮复制按钮已删（与自带按钮重复且位置重叠）。阅读态点它原来会误触 enterEdit，整篇文档文本进了剪贴板；现在捕获层直接放行，点击只复制代码块、不进编辑态 |
| **捕获阶段 stopPropagation 的坑** | 第一版放行时顺手加了 `e.stopPropagation()`——**捕获阶段调用会把事件拦在半路，target 上的内联 onclick 根本收不到**，tooltip 停在「复制」不变成「已复制」、剪贴板也不更新。冒烟桩没建模 target 阶段所以没抓到，真机才暴露。修法：捕获层只 `return`，Vditor 自己的 onclick 内含 stopPropagation，恰好挡住冒泡层的进编辑监听 |

**C#（MarkdownWindow / EditorBridge）**

| 改动 | 说明 |
| -- | -- |
| 焦点归还 `FocusEditor()` | 点「新建」/打开文件/Alt+M 唤出后，焦点常留在 XAML 按钮上，打字、Ctrl+F/V 全没反应（真机实测：新建后 Ctrl+V 粘贴直接丢掉）。现在 `EditorView.Focus(FocusState.Programmatic)` 统一归还；真机复测"新建 → 直接 Ctrl+V"已通 |
| Ctrl+F / Ctrl+H 快捷键 | 焦点不在 WebView 里时由 XAML 接住转 `openFind` 消息，与 Ctrl+S 同一套双路模式 |
| 宿主页 URL cache-busting | 虚拟域映射的内容会进 WebView2 的 HTTP 缓存，且用户数据目录跨进程保留——升级后 index.html 变了页面还是旧的，排查极其费劲。`Navigate` 加 `?v=<宿主页 mtime ticks>`：文件没变缓存照常生效，变了立刻失效 |

**教训**

1. 捕获阶段 `stopPropagation()` 会连 target 一起拦掉——想让 target 自己的 handler 跑，捕获层只能放行。
2. 测试脚本里 `SetForegroundWindow` 经常失败，键事件发到别的窗口；点一下窗口内容才是可靠的前置动作。另外 mdshot 误发热键 id 0 会把窗口藏起来，后续点击全部落空——验证脚本每一步都要读回窗口状态，不能盲发。
3. Vditor 复制后隐藏 textarea 里留着选区，`getSelection().toString()` 非空，会让"阅读态点正文进编辑"的判断误跳过——第一次点击不进编辑要点第二次。

**验证**

* 冒烟 14 项全绿（新增：Ctrl+H 展开替换行 / openFind 消息 / 全部替换 flush / 替换框 Esc / .vditor-copy 放行且事件到达 target）。
* `dotnet test -c Release` 284 例全绿。
* 真机（Debug，`.dev-run\app`，pid 6920）：查找/替换栏两行结构、计数「共 2 处/无结果」、Tab 循环、Enter 替换一处（`def hello` → `def world`）全部实拍确认；新建后直接 Ctrl+V 粘贴成功（焦点归还生效）；阅读态点代码块复制图标，剪贴板得到纯代码块文本、模式保持阅读态。
