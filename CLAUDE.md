# CLAUDE.md

本文件给在此仓库工作的 Claude 会话提供上下文。用户使用中文交流，界面文字也全部为中文。

## 项目概况

CAN 下载器：Avalonia 12.1 + .NET 10，用来安装、更新 CAN 的各个客户端。已接入 CAN API（线上 https://api.ceruleanavi.net，源码在 monorepo 的 `web/can-api`）：登录、软件列表、下载、下载器自更新都是真实的。界面风格与 `can-client-ui`（飞行员 / 管制员 / 通播客户端）一致，`Styles/Theme/*`、`TitleBar`、`DialogView`、`ResizeGrips` 是那边的副本（命名空间不同），改动通用外观时两边要同步。

```bash
dotnet build                                   # 通过 CanDownloader.slnx 编译，应当 0 警告 0 错误
dotnet run --project src/Downloader
dotnet run --project src/Downloader -- --offline   # 演示无法连接 API（启动窗口失败 → 重试 / 退出）
dotnet publish src/Downloader -p:PublishProfile=win-x64   # 单文件 publish/win-x64/Downloader.exe（自包含）
dotnet publish src/Downloader -p:PublishProfile=linux-x64 # 交叉编译检查（osx-arm64 / linux-arm64 同理），输出 publish/<平台>/Downloader
bash packaging/build.sh                                   # 在 macOS ARM64 / Linux 上：ARM64 .app 的 zip / tar.gz，输出 dist/
```

本机（Windows）没有 WSL / Docker，macOS / Linux 版只能交叉编译，实际运行靠 CI 的冒烟测试（Linux Xvfb、macOS ARM64 原生）。

## 结构

| 界面 / 逻辑 | 文件 |
|---|---|
| 启动流程：**启动窗口 → 登录窗口 → 主界面**，窗口切换都在 `App.axaml.cs` | |
| 启动窗口：先检查下载器自身更新（检查中 → 已是最新 / 发现新版本 → 下载 → 安装并重启；失败时 重试 / 退出） | `Views/SplashWindow.axaml`，`ViewModels/SelfUpdateViewModel.cs` |
| 登录窗口：**登录后才能进入主界面，没有离线模式**。OAuth 2.1 授权码 + PKCE（公开客户端，在 https://platform.ceruleanavi.net 注册，client_id 是 `OAuthLogin.RegisteredClientId`，环境变量 `CAN_OAUTH_CLIENT_ID` 可覆盖）：浏览器打开授权页，`127.0.0.1` 随机端口收回调（注册的回调地址 `http://127.0.0.1/callback`，端口不参与匹配），scope `openid profile email`，勾选“自动登录”时才加 `offline_access`；发现文档里的地址必须可信（`CanApi.IsTrustedApi` / `IsTrustedWebsite`），OAuth 请求不跟随重定向；浏览器登录要校验 id_token（`Microsoft.IdentityModel.JsonWebTokens`：RS256 签名、签发者、受众、有效期、nonce），userinfo 的 `sub` 必须与它一致；userinfo 只有 401 才算令牌失效；“自动登录”保存 refresh 令牌（每次刷新都换新，要保存新的）：Windows 用 DPAPI 加密存 `account.json`；macOS 存钥匙串、Linux 存 Secret Service（`Services/TokenVault.cs`，用系统命令访问，令牌不放命令行参数），不可用时不保存（不要退回到文件），主界面提示下次需要重新登录，`account.json` 只存编号；退出登录时先清本机再吊销。下载器不接触密码 | `Views/LoginWindow.axaml`，`ViewModels/LoginViewModel.cs`，`Services/OAuthLogin.cs` |
| CAN API 客户端（错误码转中文、代理与超时取自设置；OAuth 请求经 `SendRawAsync`） | `Services/CanApi.cs`、`Services/ApiModels.cs` |
| 软件清单：由 `GET /api/v1/clients/latest` 生成——`apps` 包括 audio-for-can、atis-for-can、can-pilot、can-downloader，各自有版本、SHA-256、发布说明。`clients` 保留给旧消费者，同名条目优先用 `apps` 且只显示一次；`apps.can-downloader` 用于自更新，不进软件库。显示信息来自 `Assets/catalog.json`；`icon` 写 `Assets/icons/` 里的 SVG 文件名（24×24 线条图标，只用 `<path d>`，由 `Services/SvgIcon.cs` 读取，`Views/ProductTile` 绘制），否则当作图标块上的文字，Audio 运行 `ControllerClient.exe`、ATIS 运行 `atis-for-can.exe`。**软件库完全由 API 决定**，不要在代码里写死软件列表 | `ViewModels/Manifest.cs`，`Assets/catalog.json` |
| 自更新：下载 → 核对 SHA-256 → 解压为 `<原名>.new` → 以 `--apply-update <pid>` 启动它并退出 → 新版本先把自己完整复制到原位置旁的 `.tmp`，再一步替换原程序（`File.Replace`，原程序留作 `.old`，下次启动删除），失败时原程序不变。替换的对象：Windows `Downloader.exe`、Linux `Downloader`、macOS 整个 `CAN Downloader.app`（新包先复制到 `.tmp`，旧包改名 `.old` 后换上）。**不要在运行中给程序文件（或所在的 .app）改名后继续运行**（单文件程序之后加载程序集会失败）。程序目录不可写（如 Linux 的 /opt）时不自更新。自更新也使用设置里的下载缓存目录与限速；失败后重试前重新获取发布信息 | `Services/SelfUpdater.cs`、`ViewModels/SelfUpdateViewModel.cs` |
| 平台：Windows x64、macOS（仅 `osx-arm64`，直接打包 ARM64 单文件程序的 `.app`）、Linux（通用 tar.gz，不单独打发行版包）。按平台挑安装包：API 的 `platforms`（可选，键是 `win-x64`/`osx-arm64`/`linux-x64`…）优先，macOS 优先 ARM64、兼容客户端的 `osx-universal` 通用包；没有时顶层地址是 Windows 版，其他平台把 GitHub 地址的 `-win-x64.zip` 换成 `-osx-arm64.zip`/`-linux-x64.tar.gz`，SHA-256 查同一发布的 `SHA256SUMS`；都没有的软件不列出。软件库的 `xxx.exe` 在其他平台去掉 `.exe`，macOS 打开安装目录里的 `.app` | `Services/Platform.cs`、`ViewModels/Manifest.cs`、`packaging/` |
| 下载（续传、限速、本站 / GitHub 下载源）、zip / tar.gz 校验（zip 逐条核对 CRC32）、解压安装（保留可执行权限，.app 顶层目录不去掉）、卸载。旧版本地址会被 API 重定向到最新发布：大小与发布信息不符时不写入数据，抛 `ReleaseChangedException`，主界面重新获取清单后按新发布重新下载；续传核对 Content-Range 并带 If-Range（`.part.id` 里存强 ETag / Last-Modified） | `Services/PackageInstaller.cs` |
| 单实例（`data/instance.lock`，再次打开时通知已运行的窗口显示）、系统托盘（“关闭窗口时最小化到系统托盘”）、开机启动（Windows Run 注册表、macOS LaunchAgent、Linux autostart）、完成通知（Windows 借 PowerShell 弹 Toast、macOS osascript、Linux notify-send） | `Services/DesktopIntegration.cs`、`App.axaml.cs` |
| **目录都在 exe 所在目录下**（便携）：`data/`（设置、安装记录、自动登录的 refresh 令牌）、`logs/`（每天一个文件）、`downloads/`、`apps/`（默认安装目录）。Windows 不要改回 %LocalAppData%。只有 macOS 的 .app 包和不可写的程序目录（Linux /opt）才放用户目录（`~/Library/Application Support/CAN Downloader`、`~/.local/share/CAN Downloader`）；`AppPaths.Program` 是程序目录，`AppPaths.Base` 是数据目录。设置和安装记录（`installs.json`）里数据目录内的路径都存相对路径（`AppPaths.ToStored`） | `Services/LocalData.cs`（`AppPaths`）、`Services/Log.cs` |
| 安装位置：设置里的默认安装目录 + 安装对话框里询问（设置可关闭“安装时询问安装位置”，关闭后没有其他可选项时不弹对话框） | `Views/InstallView.axaml`、`ViewModels/InstallViewModel.cs`、`Views/FolderPicker.cs` |
| 主界面：工具栏（检查更新、全部更新、设置、⋯、账号）、提示条（新上架、可更新、下载器新版本、检查失败）、左侧按分类分组的软件库（清单里没有、本机装着的软件按安装记录显示为“已下架”）、右侧软件详情与下载进度。按设置的间隔定时检查更新；开启自动更新时启动时已有的新版本也会更新。离开主界面（退出登录、更新并重启）前 `StopAsync` 取消下载并等安装结束 | `Views/MainWindow.axaml`、`Views/ProductView.axaml`，`ViewModels/MainWindowViewModel.cs`、`ProductViewModel.cs` |
| 安装对话框（位置、组件、依赖、磁盘空间）、设置（常规 / 下载 / 更新 / 网络） | `Views/InstallView.axaml`、`Views/SettingsWindow.axaml` + `Views/Settings/*.axaml` |

下载在后台线程进行，`MainWindowViewModel` 用 `DispatcherTimer` 把进度刷新到界面；遵守设置里的同时下载数、限速与下载源。设置保存在 `data/settings.json`（`SettingsViewModel` 所有可写公共属性），程序目录内的路径存相对路径；设置窗口“取消”/✕ 会还原；写入失败时底部显示原因，修改保持未保存、窗口不关闭。

发布是**单文件**（`Properties/PublishProfiles/<平台>.pubxml`，共用 `SingleFile.props`）：新增数据文件要嵌入程序（`EmbeddedResource`），不要依赖程序旁边的文件。

## 设计要求（与 can-client-ui 一致，不要回退）

- **风格**：深色、极简、扁平、紧凑的开发者工具风格；不要 Fluent / Material 观感；不用渐变、玻璃拟态、夸张阴影；跨平台。
- **不使用 FluentAvalonia**，底层是 Avalonia 自带的 `SimpleTheme`。
- **字号小**：基础 12，控件高 26。
- **跨平台**：Windows / macOS / Linux 同一套界面；平台差异只放在 `Services/Platform.cs`、`AppPaths`、`SelfUpdater`、`Shell`、`TokenVault`、`Services/DesktopIntegration.cs`，界面里不判断平台。
- **窗口**：无系统标题栏（`WindowDecorations="None"`），拖动工具栏空白处移动；主窗口右上角 — / ✕，边缘由 `ResizeGrips` 缩放；没有底部状态栏。子窗口用 `Views/TitleBar` 自绘标题栏；打开设置时主窗口蒙上暗色遮罩。
- 设置界面：左侧菜单 + 右侧面板 + 底部 确定/应用/取消，“应用”只在有改动时可用。

## 主题结构（修改外观的唯一入口）

- `Styles/Theme/Tokens.axaml`：所有颜色、字体、尺寸、间距、圆角。**页面里不要硬编码颜色**，一律 `{DynamicResource Brush.*}`。业务语义色是 `Brush.State.*`（已安装 / 可更新 / 进行中 / 失败）和 `Brush.Speed`。软件图标块颜色由清单提供，属于数据。
- `Styles/Theme/ControlThemes.axaml`、`Controls.axaml`：控件主题与通用样式（与 can-client-ui 相同）。
- `Styles/App.axaml`：启动窗口、登录窗口、提示条、软件库、软件详情、下载进度等业务样式。

## 代码约定

- MVVM，CommunityToolkit.Mvvm（`[ObservableProperty]`、`[RelayCommand]`）；启用编译绑定，XAML 必须写 `x:DataType`。
- 对话框用自绘的 `DialogView`，通过 `MainWindow.ShowDialogAsync(...)` 显示在窗口内遮罩层上；不要用系统对话框。
- 注释和界面文字使用中文。

## 踩过的坑（Avalonia 12）

- `TextBox` 占位符属性是 `PlaceholderText`；窗口装饰是 `WindowDecorations` 枚举。
- 一个 Style 选择器里混用不同类型设置 `FontFamily` 会编译失败，要拆开。
- `TextBlock` 里多个 `<Run>` 之间的换行会产生空格，写在同一行。
- 按钮、标签头字符串里的下划线会被当成快捷键吞掉。
- `catalog.json` 既嵌入 exe（`LogicalName="catalog.json"`），也用 `Link="catalog.json"` 复制到编译输出目录根（方便修改，发布时不复制）。
- 单文件发布时 SkiaSharp 包会带出 100 MB 的原生 .pdb，发布配置里已排除。
- PowerShell 5 读不带 BOM 的 UTF-8 脚本会把中文弄乱；UI Automation 脚本里有中文时存成带 BOM 的文件。
- can-api 的登录接口要求 `Content-Type: application/json`，否则返回 415。
- 联调未部署的 can-api：设环境变量 `CAN_API_URL=http://127.0.0.1:端口` 启动下载器（非本机地址必须 https；令牌另存 `account.dev.json`）。
- `packaging/` 下的脚本、`.desktop` 必须是 LF（`.gitattributes` 已设置；本机 `core.autocrlf=true`）。bash 里紧挨中文的变量写成 `${var}`（macOS 的 bash 会把全角标点读进变量名）。
- .NET 单文件程序不能用 `strip` 处理，会截掉单文件程序的托管部分；macOS 直接把 ARM64 程序放进 `.app`，不需要额外启动器。

## 验证方式

运行 `dotnet run --project tests/Downloader.RegressionTests -c Release` 验证真实清单构建、本机 HTTP 下载、安装事务及独立子进程恢复；不访问线上服务。子进程通过 `PATH` 启动 `dotnet`，临时目录使用 `TMPDIR` / `TMP` / `TEMP`。不要用真实账号测试登录（线上服务）；OAuth 的本机回调可以用不打开浏览器的方式测试（`OAuthLogin.SignInAsync` 的 openBrowser 参数）。改界面后编译到单独目录（`dotnet build -o <临时目录>`）另开实例，用 PowerShell UI Automation 点击按钮、`PrintWindow` 截图确认；不要关闭或干扰用户正在运行的窗口。

## Git

- 远程：`https://github.com/JianyueLab-Org/can-downloader`，分支 `main`。
- 本机 Clash 代理（127.0.0.1:7897）连 GitHub 时 TLS 会失败，推送时绕过代理：`git -c http.proxy= push`。
- 只在用户要求时提交或推送。
- CI：`.github/workflows/build.yml`。推送 main / PR：Windows、Linux、macOS ARM64 都编译打包，Linux / macOS 做启动冒烟测试，安装包作为构建产物。**改动一律走 PR**：PR 合并进 main 后，如果 `Downloader.csproj` 的 `<Version>` 还没有对应的 tag `v<版本号>`，CI 自动打 tag 并发布（要发新版本就在 PR 里改 `<Version>`，版本号没变则只编译，PR 检查里会提示）；手动推送 tag `v<版本号>`（必须与 `<Version>` 一致，否则失败）也会发布。发布时把 `CAN-Downloader-<版本号>-win-x64.zip`（只含 `Downloader.exe`）、`-osx-arm64.zip`、`-linux-x64.tar.gz`、`SHA256SUMS` 上传到同名 Release。Release 已存在时只覆盖安装包、不改发布说明（发布说明会显示为下载器的更新说明）；0.x 标为预发布，其余标为正式版、最新版。正式版号从 3.0.0 起（曾发过 1.0.0），下一个版本在此基础上递增。
