# SnipPin — 截图与贴图工具

参照 Snipaste 的核心交互体验设计的轻量级 Windows 桌面工具（基于 .NET 10 WPF + Win32 API，零第三方 NuGet 依赖，总大小约 385 KB）。

## 运行方式

直接双击运行已编译的可执行文件：

`bin\Release\net10.0-windows\SnipPin.exe`

启动后程序默认驻留在系统托盘（也可通过命令行参数 `--snip` 直接触发截图、`--settings` 直接打开偏好设置）。

## 核心功能

### 1. 智能截图 (`F1`)
- **自动窗口与子控件识别**：通过 `DwmGetWindowAttribute` + `EnumWindows` / `EnumChildWindows` 瞬时高亮光标下窗口与子控件。
- **滚轮 / Tab 切换层级**：实时在子控件、窗口、多显示器之间切换。
- **像素级放大镜与取色器**：支持 `HEX` / `RGB` / `HSL`（按 `Shift` 切换），按 `C` 复制当前像素色值。
- **精细选区调整**：8 方向控制点缩放（按住 `Shift` 锁定比例）、拖拽移动、方向键 `1px` 微调（`Shift` 为 `10px`，`Ctrl` 调整选区大小）。
- **历史记录回溯**：按 `,` / `.` 切换历次截图与标注记录。
- **高 DPI 与多显示器**：声明 `PerMonitorV2`，物理像素 1:1 映射不模糊。

### 2. 完整标注工具栏
- 矩形 / 椭圆（支持轮廓与填充、`Shift` 正方/正圆）
- 直线 / 箭头（`Shift` 吸附 0° / 45° / 90°）
- 画笔 / 荧光笔（半透明高亮）
- 内联文字标注（支持中文输入法、字号、加粗、多行换行，`Ctrl+Enter` 或失焦提交）
- 马赛克 / 模糊画刷（实时连续涂抹、可调强度）
- 序号标注（1, 2, 3... 自动递增）
- 橡皮擦（点击删除任意标注对象）
- 撤销 / 重做（`Ctrl+Z` / `Ctrl+Y`）
- 预设调色板 + 线宽 / 字号 / 强度调节面板

### 3. 屏幕录制：MP4 视频与 GIF 动图（零外部依赖）
- **三种发起方式**：
  - 在截图界面 (`F1`) 框选后，直接点击工具栏上的 **`MP4`**（或按 `V`）/ **`GIF`**（或按 `G`）按钮；
  - 全局热键 **`Ctrl + Shift + R`** 直接进入 MP4 视频录制，**`Ctrl + Shift + G`** 直接进入 GIF 录制（录制中再次按下即可停止并保存）；
  - 系统托盘右键菜单发起/停止录制。
- **MP4 视频录制**：基于 Windows 原生 Media Foundation (`IMFSinkWriter`) 硬/软编码 H.264，支持 15/24/30/60 FPS 与多档码率（2~12 Mbps），无需安装 ffmpeg。
- **GIF 动图录制**：纯 C# GIF89a 编码器，内置容差去重（吸收 ClearType/合成器微噪）、全局调色板（GCT）复用、最小 2 次幂调色板与动态 LZW 位宽、透明增量矩形（delta sub-frame）裁剪及 Median-Cut 量化；默认均衡预设（128 色、`10 FPS`、最大宽度 `800 px`），支持「体积优先 / 均衡推荐 / 高画质」三档预设。
- **录制体验**：录制边框与悬浮控制条启用 `WDA_EXCLUDEFROMCAPTURE`，不会录入画面；支持**暂停/继续**、可选 **3 秒倒计时**、可选**包含鼠标指针**、录制完成弹窗提供**打开 / 打开目录 / 复制文件 / 另存为**，默认自动复制文件到剪贴板方便直接 `Ctrl+V` 发送。

### 4. 悬浮贴图 (`F3`)
- **无缝原地贴图**：截图后按 `Ctrl+T` / `F3` 或点击图钉按钮，贴图会在原选区精确像素位置浮起。
- **剪贴板智能贴图**：
  - 图片 / 图片文件（PNG/JPG/BMP/GIF/WebP/TIFF）
  - 颜色代码（`#RGB`、`#RRGGBB`、`#AARRGGBB`、`rgb(...)`、`rgba(...)`）自动渲染为色卡
  - 纯文本自动渲染为亮色/深色便签卡片
- **贴图交互**：
  - 左键拖拽移动、滚轮缩放（10% ~ 800%）、`Ctrl` + 滚轮调节不透明度
  - `Space` 直接在贴图上进入标注模式
  - `1` / `2` 向左/右旋转 90°、`3` / `4` 水平/垂直翻转、`0` 重置视图
  - `C` 取色、`Ctrl+C` 复制、`Ctrl+S` 另存为、`H` 隐藏、`Esc` 关闭
  - 右键菜单支持缩略图模式、始终置顶、鼠标穿透（`Alt+X` / 全局 `Ctrl+Shift+X` 切换）

### 5. 安装、卸载与自动更新
- **安装向导 (`SnipPin-Setup.exe`)**：单文件安装程序，默认安装至 `%LocalAppData%\Programs\SnipPin`（无需管理员权限），自动检测已安装版本并支持无损覆盖升级（保留个人配置、快捷方式与自启设置）。
- **卸载程序 (`Uninstall.exe`)**：注册到 Windows「设置 → 应用 → 已安装的应用」，支持可选删除 `%AppData%\SnipPin` 个人配置，清理更新缓存并在退出后自动删除安装目录。
- **应用内更新**：通过 GitHub Releases API 检查更新（托盘右键「检查更新...」、偏好设置「立即检查更新」、关于窗口），支持后台静默检查、下载进度展示、SHA-256 校验与一键静默升级重启。

### 6. 全局热键（可在“偏好设置”自定义）
| 功能 | 默认快捷键 |
| --- | --- |
| 截图 | `F1` |
| 快速截图并保存 | `Ctrl + Shift + S` |
| 录制视频 (MP4) / 停止 | `Ctrl + Shift + R` |
| 录制 GIF / 停止 | `Ctrl + Shift + G` |
| 从剪贴板贴图 | `F3` |
| 显示 / 隐藏全部贴图 | `Shift + F3` |
| 切换全部贴图鼠标穿透 | `Ctrl + Shift + X` |

配置持久化保存在 `%AppData%\SnipPin\config.json`。

## 自行编译

```powershell
dotnet build SnipPin.csproj -c Release
```

## 打包安装程序与卸载程序

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-installer.ps1 -Configuration Release
```

构建完成后，单文件安装程序输出在 `dist\SnipPin-Setup.exe`（内嵌单文件 `SnipPin.exe` 与 `Uninstall.exe`，目标机器需安装 .NET 10 Desktop Runtime）。
