<div align="center">

<img src="docs/media/icon.png" width="88" height="88" alt="SnipPin Logo" />

# SnipPin

**轻量级 Windows 截图 · 录屏 / GIF · 悬浮贴图 · 文件夹参考画布**

基于 `.NET 10 WPF` 与 Windows 原生 Win32 / Media Foundation 接口构建 · **零第三方 NuGet 依赖** · 安装包不到 `1 MB`

<p>
  <a href="https://github.com/Visin1991/SnipPin/releases/latest">
    <img src="https://img.shields.io/github/v/release/Visin1991/SnipPin?color=2A8CFF&label=Release&style=flat-square" alt="Latest Release" />
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/Runtime-.NET%2010%20Desktop-512BD4?style=flat-square" alt="Runtime" />
  <img src="https://img.shields.io/badge/Dependencies-Zero%20NuGet-34C759?style=flat-square" alt="Zero Dependencies" />
</p>

**[⬇️ 下载最新版 SnipPin-Setup.exe](https://github.com/Visin1991/SnipPin/releases/latest)** · [功能概览](#-核心功能) · [快捷键](#-快捷键一览) · [编译与打包](#-编译与打包)

</div>

---

## ✨ 界面预览

<div align="center">
  <img src="docs/media/board-dark.png" width="96%" alt="SnipPin 参考画布深色界面（一体化菜单标题栏、彩色分组框与卡片文字描述）" />
  <br />
  <sub>一体化 <code>32px</code> 深色标题栏（折叠式 <b>文件 / 编辑 / 视图 / 窗口</b> 菜单） · 彩色分组框 · 正向自适应卡片描述 · 便签与色卡</sub>
</div>

<br />

<div align="center">
  <img src="docs/media/board-demo.gif" width="88%" alt="分组框拖拽联动与灰度对比演示 GIF" />
  <br />
  <sub>演示：拖住分组框标题整体移动内部素材、动态切换灰度对比（本 GIF 由 SnipPin 内置 <code>AnimatedGifEncoder</code> 生成）</sub>
</div>

<br />

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/media/board-light.png" width="100%" alt="浅色画布主题" />
      <br />
      <sub>浅色画布主题（描述胶囊与分组标题自适应配色）</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/media/recording-and-pin.png" width="100%" alt="录前设置条、倒计时与桌面贴图" />
      <br />
      <sub>录前参数条 + 3→2→1 居中倒计时 · 桌面文本/色卡贴图</sub>
    </td>
  </tr>
</table>

---

## 🚀 核心功能

### 1. 智能截图（`F1`）与标注
- **自动窗口与控件识别**：`DwmGetWindowAttribute` + `EnumWindows` / `EnumChildWindows` 实时高亮光标下窗口与子控件，滚轮 / `Tab` 切换层级。
- **像素级放大镜与取色**：支持 `HEX` / `RGB` / `HSL`（按 `Shift` 切换），按 `C` 复制色值。
- **无残影精细调整**：8 方向控制点缩放（`Shift` 锁定比例）、拖拽移动、方向键 `1px` 微调（`Shift` `10px`，`Ctrl` 调大小）；拖动或调整选区期间画面完全通透，不残留旧画面遮挡内容。
- **完整标注工具栏**：矩形 / 椭圆（轮廓或填充）、直线 / 箭头（`Shift` 吸附角度）、画笔 / 荧光笔、内联文字（支持中文输入法、加粗、字号、多行换行）、马赛克 / 模糊画刷、递增序号标注、橡皮擦、撤销/重做（`Ctrl+Z` / `Ctrl+Y`）及历史记录回溯（`,` / `.`）。
- **高 DPI 多显示器**：声明 `PerMonitorV2`，物理像素 1:1 映射。

### 2. 零依赖屏幕录制：MP4 与 GIF
- **三种发起方式**：截图工具栏点击 **`MP4`**（`V`）/ **`GIF`**（`G`）；全局热键 **`Ctrl + Shift + R`** / **`Ctrl + Shift + G`**；托盘右键菜单。
- **录前参数条与倒计时**：框选后先弹出可拖动的参数条，自由切换 `MP4` / `GIF`、画质预设、颜色数 / 码率、帧率、GIF 最大宽度、倒计时（`无 / 3 秒 / 5 秒`，默认 `3 秒`）与录制鼠标开关，并自动记忆选择；开录前居中显示大号 **`3 → 2 → 1`** 倒计时（均启用 `WDA_EXCLUDEFROMCAPTURE`，不会录入画面）。
- **原生 MP4 编码**：基于 Media Foundation (`IMFSinkWriter`) H.264 硬/软编码（`15/24/30/60 FPS`，`2~12 Mbps`），无需安装 ffmpeg。
- **精简 GIF89a 编码**：纯 C# 实现，内置容差去重、全局调色板复用、最小 2 次幂调色板、动态 LZW 位宽、透明增量帧裁剪及 Median-Cut 量化；默认均衡预设（128 色、`10 FPS`、`800 px`），支持「体积优先 / 均衡推荐 / 高画质」。
- **录制完成后**：弹窗支持打开、**收入画布**、打开目录、复制文件、另存为，并默认将文件复制到剪贴板方便直接粘贴发送。

### 3. 桌面悬浮贴图（`F3`）
- **原地贴图 & 剪贴板贴图**：截图后按 `Ctrl+T` / `F3` 原地浮起；也可直接贴出剪贴板里的图片、图片文件、颜色代码（自动渲染色卡）或纯文本（渲染为亮/深色便签卡）。
- **随时复制文字**：文本卡、色卡以及从画布带描述贴出的图片均会记住原始文字，右键菜单顶部提供「**复制文字**」（快捷键 **`Ctrl+Shift+C`**）。
- **灵活操控**：拖拽移动、滚轮缩放（`10%~800%`）、`Ctrl`+滚轮调透明度、`Space` 直接标注、`1`/`2` 旋转、`3`/`4` 翻转、`0` 重置、`C` 取色、`Ctrl+C` 复制图像、`Ctrl+S` 另存为、缩略图模式、始终置顶与鼠标穿透（`Alt+X` / 全局 `Ctrl+Shift+X`）。

### 4. 文件夹参考画布（`F4`）
- **文件夹即工程**：每个参考工程就是一个普通文件夹，布局、分组、便签与描述以相对路径原子写入 `snippin.board.json`，缩略图与视频封面缓存于 `.snippin/thumbs/`，方便备份、网盘同步与团队分享。
- **一体化 `32px` 深色标题栏**：将图标、折叠式菜单（**文件 / 编辑 / 视图 / 窗口**）、工程名、素材状态与窗口按钮整合为单行标题栏，最大化贴合工作区不遮挡任务栏。
- **图片 + GIF + MP4 同屏流畅预览**：
  - 静态图片支持视口裁剪与缩略图 / 原图分级加载（LRU 缓存）；
  - GIF 完整合成透明增量帧；
  - MP4 基于原生 `IMFSourceReader` 逐帧解码，在任意缩放、旋转、翻转、透明度、灰度下均可流畅播放，选中视频卡片可拖进度条、切倍速（`0.5× ~ 2.0×`）与循环播放；
  - 屏外动图与视频自动暂停解码，限制并发解码器数量节省资源。
- **卡片绑定文字描述**：双击标签或按 `F2` 为图片 / GIF / 视频 / 色卡添加显示在正上方的描述胶囊，旋转或翻转卡片时文字依然正向可读，自适应深浅画布背景，拖拽标签即带着卡片一起移动。
- **彩色分组框**：选中素材按 **`Ctrl+G`** 一键建组（或 `文件 → 新建分组框`）；支持双击/`F2` 重命名、6 色主题、贴合内部素材、锁定及 `Ctrl+Shift+G` 仅解散分组保留素材；拖标题栏或边框整体移动，框内空白处照常框选；自动排列会跳过已分组素材以免打乱布局。
- **双向联动与文字复制**：
  - 截图（`Ctrl+B`）、贴图右键「收入参考画布」、录屏完成弹窗「收入画布」均可一键入板；
  - 反向选中画布里的图片 / GIF / 视频（取当前帧并保留变换）/ 便签 / 色卡，按 **`T`** 或右键「**贴到桌面**」即刻弹出置顶贴图；
  - 画布 **`Ctrl+C`** 智能复制（便签 → 纯文本，多选纯便签/色卡 → 合并文本，色卡 → HEX，图片 → 位图，GIF/视频 → 文件）；
  - 支持拖入自动入库、外部文件实时同步、缺失占位重定位、**另存为新工程文件夹**与**打包导出 `.zip`**。

### 5. 安装、卸载与自动更新
- **`SnipPin-Setup.exe`**：单文件免管理员安装向导（默认 `%LocalAppData%\Programs\SnipPin`），支持无损覆盖升级并保留个人配置与开机自启。
- **`Uninstall.exe`**：注册至 Windows「已安装的应用」，可选删除 `%AppData%\SnipPin` 配置并在退出后自动清理目录。
- **应用内更新**：通过 GitHub Releases API 后台静默检查、下载进度展示、SHA-256 完整性校验与一键升级重启（右键托盘 →「检查更新...」）。

---

## ⌨️ 快捷键一览

<details open>
<summary><b>全局热键（可在“偏好设置”中自定义）</b></summary>

| 功能 | 默认快捷键 |
| --- | --- |
| 截图 | `F1` |
| 快速截图并保存 | `Ctrl + Shift + S` |
| 录制视频 (MP4) / 停止 | `Ctrl + Shift + R` |
| 录制 GIF / 停止 | `Ctrl + Shift + G` |
| 从剪贴板贴图 | `F3` |
| 打开参考画布 | `F4` |
| 显示 / 隐藏全部贴图 | `Shift + F3` |
| 切换鼠标穿透 | `Ctrl + Shift + X` |

</details>

<details>
<summary><b>参考画布常用快捷键</b></summary>

| 操作 | 快捷键 |
| --- | --- |
| 打开 / 保存 / 另存为工程 | `Ctrl+O` / `Ctrl+S` / `Ctrl+Shift+S` |
| 导入素材 / 粘贴 / 复制 / 刷新目录 | `Ctrl+I` / `Ctrl+V` / `Ctrl+C` / `F5` |
| 撤销 / 重做 / 全选 / 删除 | `Ctrl+Z` / `Ctrl+Y` / `Ctrl+A` / `Delete` |
| 编辑文字描述或分组名 / 贴到桌面 | `F2` / `T` |
| 打组 / 解散分组 | `Ctrl+G` / `Ctrl+Shift+G` |
| 灰度查看 / 锁定 / 水平翻转 / 垂直翻转 / 旋转 | `G` / `L` / `H` / `V` / `[` `]` |
| 适配全部 / 播放或暂停动图与视频 | `F`（`Home`） / `Space` |

</details>

<details>
<summary><b>命令行参数与配置位置</b></summary>

- `--snip`：启动即触发截图
- `--board`：启动即打开参考画布
- `--settings`：启动即打开偏好设置
- 配置文件：`%AppData%\SnipPin\config.json`

</details>

---

## 🛠️ 编译与打包

环境要求：Windows 10/11 (x64) + `.NET 10 SDK`

```powershell
# 编译主程序
dotnet build SnipPin.csproj -c Release

# 构建单文件安装程序（输出至 dist\SnipPin-Setup.exe，内置 SnipPin.exe 与 Uninstall.exe）
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-installer.ps1 -Configuration Release
```
