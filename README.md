# auralife-client-win

DSH 插件 [dsh-auralife](https://github.com/hsushjk/dsh-auralife) 的 Windows 客户端，协议与 [安卓端](https://github.com/hsushjk/auralife-client-android) 一致。

**系统要求**

- 本客户端使用 `C# + WPF，net9.0-windows`
- 理论最低系统要求：Windows 10 1809 (x64)
- 推荐系统：Windows 11
- 兼容：Windows 11 (arm 64)

**入口 / 连接**

- 服务端默认监听 `2332` 端口的前提下，地址栏可以只填 ip：`192.168.1.5` → `http://192.168.1.5:2332`
- 支持 https
- 登录态本地保存
- 自签证书会弹「指纹（SHA-256）确认」对话框，核对一致才信任并连接，其余连接仍走系统信任链。
- 支持 `--silent` 参数静默启动（`-silent`、`/silent` 同效）

**导航**

- 聊天 / 空间 / 生命 / 记忆 / 设置 / 日志 —— 结构照网页端顶层导航；记忆、日志按角色只对主人显示
- 空间 / 生命 / 记忆 / 日志点开是独立的 standalone 窗口（`AuraLife · 空间/生命/记忆/日志`）
- 生命页（2.0.0 起对齐网页端 7 个 tab）：总览（卡片 + 「现在」）、闹钟、内分泌（含「会推它的事」基线/半衰期说明）、身体（冲动/作息）、执念、人格（现在的人格/形象/Ta 自己认定的）、器官（出厂自带 / Ta 自己长的 / 熔断停用；Ta 自己长的器官可进「设置」改 schema 参数）
- 记忆页（2.0.0 起对齐网页端 4 个 tab）：事实 / 事件 / 联想 / 衰减（清晰度条、遗忘倒计时、冷箱汇总）
- 调试面板：聊天页左上角头像连点，第 5 下提示、第 6 下开/关，开启后顶栏出现「调试」按钮（模块 + 动作 + 结构化参数表单 → `api/debug`；仅主人可用，开关落 `debug.flag`）
- 设置（顶栏「设置」进入）：含「数据」分节 —— 一键下载服务端全量备份 zip（记忆含冷箱、聊天记录、媒体、设置、人格、用户）

**聊天**

- 文字 / 表情 / 图片 / 语音 / 文件收发，SSE 实时收消息 + 断线自动重连 + 重连补拉（按 id 去重）
- 图片 / 语音按 `mediaId` 下载并落盘缓存；媒体被服务端清掉显示「图片已过期 / 语音已过期」
- 分片分页：首屏 `file=last`，滚到顶自动 `file=prev&before=`，顶部「查看更早的记录」按钮兜底，`history` 事件裁掉过期消息
- 语音播放进度（`3″ / 6″` 已播 / 总秒数 + 蓝色进度条），再点一下停止；未缓存时先显示「下载中…」再自动播放
- 发送失败：气泡标红色感叹号与失败原因，附「重试」（原样重发）与「扔掉」（移除）按钮
- 未读数：窗口标题 `<Ta 的名字> (n)`、托盘气泡提示（窗口不在前台时弹）、右下角圆形下箭头按钮跳回底部
- 草稿：输入 500ms 后自动存，重开回填；头部放大镜搜索（Ctrl+F 不变，Esc 关闭）
- 日期分隔（今天 / 昨天 / M月d日，跨年带年份）；右键气泡：引用这条 / 复制文字 / 保存图片 / 保存语音…（存到 `图片\AuraLife`）
- 双击托盘图标回到聊天；窗口不在前台时收到新消息弹托盘气泡通知（带去抖），收进托盘时也会提示一次

## 编译

需要 .NET **9 SDK**。提供工具链脚本，会装到 `%USERPROFILE%\tools\dotnet`，不修改系统 PATH：

```
powershell -ExecutionPolicy Bypass -File _setup-toolchain.ps1
build.cmd
```

已有 .NET 9 SDK 的机器跳过第一步。`build.cmd` 会先找本地 tools 目录，再找 PATH 上的 `dotnet`，把单文件 exe 发布到 `dist\`——可执行产物只有 `AuraLife.exe`（旁边还会生成 `AuraLife.pdb` 调试符号文件，运行用不到）。触摸/手写输入走 WM_POINTER 指针栈（`App.xaml.cs` 静态构造函数里 `AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true)`，先于任何窗口创建执行）：WPF 默认的 Wisp 手写笔栈要 P/Invoke `PenImc_cor3.dll`，单文件自解压在部分触屏机器上解析不出它，托盘唤起窗口即崩（`System.DllNotFoundException`，dotnet/runtime#36590 一族），切栈后 `PenImc_cor3.dll` 不再被加载，问题从根上绕开。运行期未处理异常会追加写入 exe 同目录的 `crash.log`。

手动发布：

```
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o ..\dist
```

> 编译前先关掉正在运行的 `AuraLife.exe`，否则复制产物时会因文件占用失败（MSB3027）；`build.cmd` 会提前检查。

没有本地 .NET SDK 时可以用 GitHub Actions：`.github/workflows/build.yml`（push 到 main、推 `v*` 标签或手动触发时运行）用与 `build.cmd` 相同的参数编译 win-x64、win-arm64、win-x86 三种单文件 exe，在对应 workflow run 的 Artifacts 里下载。

## 连接方式

| 你填的 | 实际请求的 |
| --- | --- |
| `192.168.1.5` | `http://192.168.1.5:2332` |
| `192.168.1.5:2332` | `http://192.168.1.5:2332` |
| `chat.example.com` | `http://chat.example.com:2332` |
| `https://chat.example.com` | `https://chat.example.com` |

## 数据

数据文件在 `AuraLife.exe` 同目录：`client.json`（登录态）、`draft.txt`（草稿）、`ui.json`（主题）、`wallpaper.jpg`（背景图）、`debug.flag`（调试台开关，存在即开启；目录只读时退到 `%LOCALAPPDATA%\AuraLife\debug.flag`）、`crash.log`（运行期未处理异常记录）、`media\`（媒体缓存，LRU 300 MB）。删目录即彻底清数据。聊天记录和媒体本身在**服务端**。

## 使用的接口

`api/login`、`api/logout`、`api/state`、`api/messages`（GET/POST，`?file=last|prev&before=`；GET `api/messages/locate?id=`）、`api/media/<id>`、`api/stream`、`api/stream-ticket`、`api/typing`、`api/sticker/<md5>`、`api/stickers`（GET，含 `api/stickers/upload`、PATCH/DELETE `api/stickers/<md5>`）、`api/config`（GET/PATCH）、`api/models`、`api/logs`（GET，含 `api/logs/clear`）、`api/test`、`api/debug`（module + action）、`api/life`、`api/self`、`api/memory`（GET，2.0.0 响应含 decay）、`api/wishes`、`api/organs`（GET，含 `api/organs/settings` GET/POST）、`api/diary`（GET，含 comment/reply）、`api/guests`（GET/POST，含 PATCH/DELETE `api/guests/<subject>`）、`api/account/password`、`api/avatar`、`api/voice`（语音转文字）、`api/voice/test`、`api/voice/edge`（GET/POST）、`api/backup`。

## 目录结构

```text
auralife-client-win/
├── AuraLife.Windows/                源码
│   ├── App.xaml / App.xaml.cs       入口 + 主题加载 + 全局异常兜底（crash.log）
│   ├── MainWindow.xaml(.cs)         主窗（聊天 + 顶栏导航 + 托盘）
│   ├── DebugWindow.xaml(.cs)        调试台（状态快照 + 动作表单 + 结果 JSON）
│   ├── DebugActionCatalog.cs        调试台动作表（module/action/参数 schema）
│   ├── DebugGate.cs                 调试台开关（debug.flag 持久化）
│   ├── SelfTest.cs                  --probe 无界面自检
│   ├── SettingsWindow.xaml(.cs)     设置窗（子窗口 standalone 也用）
│   ├── SettingsWindow.Pages.cs / .Sections.cs / .Sections2.cs
│   ├── Api.cs                       HTTP 接口 + SSE + 自签证书指纹
│   ├── Bubble.cs                    消息气泡模型
│   ├── MediaCache.cs                媒体下载缓存
│   ├── ImageUtil.cs                 图片解码 / 压缩（含 GIF）
│   ├── Mci.cs                       语音录制（winmm/MCI 重采样为 PCM16/16k）
│   ├── Theme.cs                     主题与玻璃效果
│   ├── AuraLife.Windows.csproj
│   └── app.ico / app.manifest
├── icon/                            图标源
├── dist/                            编译产物（build.cmd 生成）
├── build.cmd                        编译
├── _setup-toolchain.ps1
└── README.md
```
