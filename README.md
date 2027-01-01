# 跨屏键鼠（kuaping）

局域网键鼠共享（软件 KVM）：用一台笔记本的键盘、鼠标、触控板控制同一局域网内的台式机，按一个组合键（或把光标滑到屏幕边缘）在两台电脑的控制权之间来回切换，并支持双向剪贴板同步、文件传输与配对确认。

- 平台：Windows 10 / 11（x64），.NET 8
- 同一个 exe 通过 `--role desktop`（台式机，被控端）或 `--role laptop`（笔记本，控制端）切换角色
- 无需安装驱动，纯用户态（低级钩子 + `SendInput`）

## 功能

- **一键切换**：默认热键 `Ctrl+Alt+F12`（可在托盘菜单修改），在笔记本本机控制与远程控制之间切换
- **屏幕边缘穿越**：默认光标滑到笔记本屏幕**顶部**即进入台式机（光标落在台式机屏幕**底部**内侧）；在台式机上把光标滑到屏幕底部即切回笔记本。托盘菜单「屏幕边缘穿越」可开关（`config.json` 的 `LaptopEdge` / `DesktopEdge` 可改为 `top|bottom|left|right`）
- **键鼠转发**：键盘（含扩展键、扫描码）、鼠标移动/按键/滚轮，位移合并发送、低延迟
- **触控板手势（v1.3 重做）**：远程模式下由全屏透明手势窗口（Win11 `RegisterTouchpadCapableWindow` + `WM_POINTER`）接收触控板多指触点，自研手势引擎识别后转发到台式机：
  - 双指上下/左右滑动 → 滚轮（托盘菜单「触控板自然滚动」可反转方向）
  - 双指捏合/张开 → `Ctrl+滚轮` 缩放
  - 双指轻触 → 右键；三指轻触 → 中键
  - 三指滑动 → 上：任务视图 `Win+Tab`；下：显示桌面 `Win+D`；左：上一个窗口 `Alt+Shift+Tab`；右：下一个窗口 `Alt+Tab`
  - 不支持该 API 的系统（Win10）自动退回旧方案：转发系统合成的滚轮/点击
- **剪贴板同步**：任一端复制的文本、图片同步到另一端，可直接粘贴（托盘菜单可开关）
- **文件传输**：两种方式，文件保存到对端的 `下载\LaptopKvm`（重名自动加 ` (1)`，先写 `.part` 校验字节数后改名，单文件上限 16GB）：
  - 复制文件自动同步：在一端资源管理器里 `Ctrl+C` 复制文件即自动发往对端（托盘菜单「复制文件自动同步」可关）
  - 手动发送：托盘菜单「发送文件到对端...」可多选文件发送
  - 收到文件后会自动把文件列表写入本机剪贴板，直接在资源管理器 `Ctrl+V` 即可粘贴到别处
- **自动发现与配对**：UDP 广播发现台式机（只发现一台时自动选中，双击直接连接）；6 位配对码配对，配对后保存长期密钥，后续自动重连
- **配对确认**：台式机收到新笔记本的配对请求时弹出确认框（显示设备名、IP、配对码，45 秒不操作自动拒绝），点「允许配对」才真正配对
- **防卡键**：切回、断线、退出时自动补发所有按键抬起
- **托盘常驻**：状态图标、开机自启（计划任务最高权限，无 UAC 弹窗）、日志

## 快速开始

1. 从 Releases 下载 `LaptopKvm.exe`，**两台电脑各放一份**。
2. 台式机运行：`LaptopKvm.exe --role desktop`，托盘菜单「显示配对码...」查看 IP 和 6 位配对码（首次启动会自动添加防火墙入站规则）。
3. 笔记本运行：`LaptopKvm.exe --role laptop`，点「配对台式机...」输入台式机 IP 和配对码。
4. 连接成功后，在笔记本上按 `Ctrl+Alt+F12`（或把光标滑到笔记本屏幕顶部）接管台式机；再按一次热键（或在台式机上把光标滑到屏幕底部）切回笔记本。

## 构建与测试

需要 .NET 8 SDK。

```bash
dotnet build LaptopKvm.sln
dotnet run --project tests/Kvm.Tests            # 34 项单元/回环集成测试

# 发布单文件 exe（约 66MB）
dotnet publish src/Kvm.App/Kvm.App.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o build/publish
```

## 命令行参数

| 参数 | 说明 |
| --- | --- |
| `--role desktop\|laptop` | 指定角色（不指定则首次启动弹窗选择） |
| `--no-elevate` | 不提权运行（无法控制管理员窗口） |
| `--show-pin` | 启动后立即显示配对码（被控端） |
| `--reset-role` | 清除角色选择 |
| `--self-test` | 自检注入通道、全局钩子、剪贴板编解码，结果写入数据目录 `selftest.txt` |
| `--data-dir <目录>` | 指定配置/日志目录（默认 `%APPDATA%\LaptopKvm`） |

## 项目结构

```
src/Kvm.Core     协议帧、握手与配对、配置、热键状态机、设备发现、边缘计算（ScreenEdges）、
                 触控板手势引擎（TouchpadGestures）、文件接收（FileTransfer）、
                 DesktopServer（被控端）、KvmClient（控制端）、InputSender（合并发送队列）
src/Kvm.App      WinForms 托盘程序：低级钩子（InputCapture）、SendInput 注入（InputInjector）、
                 触控板手势窗口（TouchpadOverlay）、剪贴板同步（ClipboardSync）、对话框、自检、防火墙/自启
tests/Kvm.Tests  零依赖控制台测试运行器 + 34 项测试（协议、热键、地址解析、握手、
                 发现、回环集成、剪贴板大帧、触控板手势、边缘穿越、文件传输、配对确认等）
```

## 安全说明

- 配对码 6 位数字、5 分钟有效，连续 3 次输错即作废；长期密钥由 PBKDF2(100k 次, 随机盐) 派生
- 握手用 HMAC-SHA256 双向校验 nonce，防重放与中间人伪造
- 会话数据（键鼠事件、剪贴板文本/图片、文件内容）走局域网明文 TCP，**请只在可信局域网使用**；剪贴板里的密码等敏感内容也会同步到对端，可在托盘菜单关闭
- 新笔记本首次配对需要在台式机的确认框里点「允许配对」；拒绝不会泄露任何密钥材料

## 已知限制

- `Ctrl+Alt+Del`、UAC 安全桌面无法通过 `SendInput` 注入
- 以管理员身份运行时才能控制台式机上的管理员窗口；普通权限下部分系统级窗口无响应
- 内核级反作弊游戏可能不认 `SendInput`
- 触控板多指手势（滚动/缩放/三指滑动）依赖 Win11 的 `RegisterTouchpadCapableWindow`；Win10 上退回旧方案（由系统合成的滚轮/点击转发，三指滑动仍会留在笔记本本地生效）
- 剪贴板同步仅支持文本和图片（CF_DIB，单次上限约 24MB）；复制的文件走独立的文件传输通道（仅 `Ctrl+C` 复制文件时触发，剪贴板里的 HTML 富文本不同步）
- 边缘穿越使用主屏边缘（`ScreenEdges` 按主屏尺寸判断），多显示器扩展屏下请在主屏上使用，或关闭该功能改用热键

## 许可证

MIT
