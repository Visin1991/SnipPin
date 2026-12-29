<div align="center">

<img src="https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/icon.png" width="88" height="88" alt="SnipPin Logo" />

# SnipPin

**集齐「智能截图 · MP4 录屏 · GIF 动图 · 悬浮贴图 · 多媒体画布」的轻量级 Windows 桌面工具**

基于 `.NET 10 WPF` 与 Windows 原生 Win32 / Media Foundation 接口构建 · **零第三方 NuGet 依赖** · 安装包不到 `1 MB`

<p>
  <a href="https://github.com/Visin1991/SnipPin/releases/latest">
    <img src="https://img.shields.io/github/v/release/Visin1991/SnipPin?color=2A8CFF&label=Release&style=flat-square" alt="Latest Release" />
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/Runtime-.NET%2010%20Desktop-512BD4?style=flat-square" alt="Runtime" />
  <img src="https://img.shields.io/badge/Dependencies-Zero%20NuGet-34C759?style=flat-square" alt="Zero Dependencies" />
</p>

**[⬇️ 下载最新版 SnipPin-Setup.exe](https://github.com/Visin1991/SnipPin/releases/latest)** · [五大核心功能](#-五大核心功能) · [快捷键](#-快捷键一览) · [编译与打包](#-编译与打包)

</div>

---

## ✨ 五大核心功能

<table>
  <tr>
    <td align="center" width="20%">
      <a href="#-1-智能截图与标注f1">
        <b>📸 智能截图</b>
      </a>
      <br />
      <code>F1</code>
      <br />
      <sub>窗口自动识别 · 放大镜取色 · 11 种标注</sub>
    </td>
    <td align="center" width="20%">
      <a href="#-2-mp4-屏幕录制ctrl--shift--r">
        <b>🎬 MP4 录屏</b>
      </a>
      <br />
      <code>Ctrl+Shift+R</code>
      <br />
      <sub>原生 H.264 · 录前调参 · 3-2-1 倒计时</sub>
    </td>
    <td align="center" width="20%">
      <a href="#-3-精简-gif-动图录制ctrl--shift--g">
        <b>🎞️ GIF 动图</b>
      </a>
      <br />
      <code>Ctrl+Shift+G</code>
      <br />
      <sub>纯 C# 编码 · 体积缩小 57× · 三档预设</sub>
    </td>
    <td align="center" width="20%">
      <a href="#-4-桌面悬浮贴图f3">
        <b>📌 悬浮贴图</b>
      </a>
      <br />
      <code>F3</code>
      <br />
      <sub>图片 / 文本 / 色卡 · 可复制文字 · 穿透</sub>
    </td>
    <td align="center" width="20%">
      <a href="#-5-多媒体参考画布f4">
        <b>🗂️ 多媒体画布</b>
      </a>
      <br />
      <code>F4</code>
      <br />
      <sub>图片 + GIF + MP4 同屏 · 分组框 · 文件夹工程</sub>
    </td>
  </tr>
</table>

---

## 📸 1. 智能截图与标注（`F1`）

![SnipPin 智能截图与标注预览](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/feature-snip.png)

- **瞬时窗口与控件识别**：`DwmGetWindowAttribute` + `EnumWindows` / `EnumChildWindows` 自动高亮光标下窗口与子控件，滚轮 / `Tab` 自由切换层级。
- **像素级放大镜与取色**：支持 `HEX` / `RGB` / `HSL`（按 `Shift` 切换），按 `C` 复制当前像素色值。
- **无残影精细调整**：8 方向控制点缩放（`Shift` 锁定比例）、拖拽移动、方向键 `1px` 微调（`Shift` 为 `10px`，`Ctrl` 调选区大小）；移动或缩放选区期间完全透明透出真实画面，无旧画面残影。
- **11 种标注工具**：矩形 / 椭圆（轮廓或填充）、直线 / 箭头、画笔 / 荧光笔、内联文字（中文输入法、加粗、字号、换行）、马赛克 / 模糊画刷、递增序号、橡皮擦、撤销/重做（`Ctrl+Z` / `Ctrl+Y`）与历史回溯（`,` / `.`）。
- **直通所有工作流**：截图工具栏右侧一键触发 **`MP4`**（`V`）、**`GIF`**（`G`）、**`画布`**（`Ctrl+B`）、**贴图**（`Ctrl+T` / `F3`）、**保存**（`Ctrl+S`）。

---

## 🎬 2. MP4 屏幕录制（`Ctrl + Shift + R`）

![SnipPin MP4 屏幕录制流程预览](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/feature-mp4.png)

- **Windows 原生硬/软编码**：基于 Media Foundation (`IMFSinkWriter`) 输出 H.264 MP4，支持 **`15 / 24 / 30 / 60 FPS`** 与 **`2 ~ 12 Mbps`** 码率，无需安装 ffmpeg。
- **录前参数条 + 记忆上次设置**：框选后先弹出可拖动参数条，随时切换 `MP4` / `GIF`、码率、帧率、倒计时（`无 / 3 秒 / 5 秒`，默认 `3 秒`）及鼠标指针开关。
- **防录入居中倒计时与控制条**：选区正中显示大号 **`3 → 2 → 1`** 倒计时，录制边框、倒计时与控制条均启用 `WDA_EXCLUDEFROMCAPTURE`，绝不会被录进画面。
- **录制完成一键直达**：支持暂停 / 继续；结束后弹窗提供 **打开 / 收入画布 / 打开目录 / 复制文件 / 另存为**，默认自动复制文件到剪贴板方便直接粘贴发送。

---

## 🎞️ 3. 精简 GIF 动图录制（`Ctrl + Shift + G`）

![SnipPin GIF 动图录制与压缩对比](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/feature-gif.png)

- **纯 C# GIF89a 编码器**：内置容差去重、全局调色板（GCT）复用、最小 2 次幂调色板、动态 LZW 位宽、透明增量帧裁剪及 Median-Cut 量化，无需任何外部命令行工具。
- **默认均衡、体积友好**：默认 **`128 色 · 10 FPS · 最大宽度 800 px`**，实测 36 帧 `1280×720` 界面录制由 **`3.18 MB (3,959 ms)`** 降至 **`55.5 KB (700 ms)`**（**体积缩小 57×，编码提速 5.7×**）。
- **三档画质预设**：支持「体积优先（64 色）/ 均衡推荐（128 色）/ 高画质（256 色）」；遇到渐变法线等平滑画面时，可在录前参数条一键切回 `MP4`。

---

## 📌 4. 桌面悬浮贴图（`F3`）

![SnipPin 桌面悬浮贴图预览](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/feature-pin.png)

- **多种剪贴板内容即贴即用**：
  - 截图选区按 `F3` / `Ctrl+T` 在原位置精确像素浮起；
  - 剪贴板里的图片或图片文件（PNG / JPG / BMP / GIF / WebP / TIFF）；
  - 颜色代码（`#RGB`、`#RRGGBB`、`rgb(...)`）自动渲染为色卡；
  - 纯文本自动渲染为亮色 / 深色便签卡。
- **保留原始文字随时复制**：文本卡、色卡以及从画布带描述贴出的图片均记住原始文字，右键菜单顶部提供「**复制文字**」（快捷键 **`Ctrl+Shift+C`**）。
- **高自由度桌面置顶**：拖拽移动、滚轮缩放（`10% ~ 800%`）、`Ctrl`+滚轮调透明度、`Space` 原地标注、`1`/`2` 旋转、`3`/`4` 翻转、`0` 重置、`C` 取色、缩略图模式、始终置顶与鼠标穿透（`Alt+X` / 全局 `Ctrl+Shift+X`）。

---

## 🗂️ 5. 多媒体参考画布（`F4`）

![SnipPin 多媒体参考画布深色界面](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/board-dark.png)

- **文件夹即工程**：每个参考画布就是一个普通文件夹，布局、分组、便签与描述以相对路径原子写入 `snippin.board.json`，缩略图与视频封面缓存于 `.snippin/thumbs/`，对网盘同步与团队共享非常友好。
- **一体化 `32px` 深色标题栏**：将图标、折叠式传统菜单（**文件 / 编辑 / 视图 / 窗口**）、工程名、状态与窗口按钮整合为单行标题栏，最大化贴合工作区不遮挡任务栏。
- **图片 + GIF + MP4 同屏流畅预览**：
  - 静态图片支持视口裁剪与缩略图 / 原图分级加载（LRU 缓存）；
  - GIF 完整合成透明增量帧；
  - MP4 基于原生 `IMFSourceReader` 逐帧解码，缩放、旋转、翻转、透明度、灰度下均可流畅播放，选中视频卡片可拖进度条、切倍速（`0.5× ~ 2.0×`）与循环开关；
  - 屏外动图与视频自动暂停解码，限制并发解码器数量控制 CPU / 内存占用。
- **彩色分组框、自由便签与头顶绑定便签**：
  - 选中素材按 **`Ctrl+G`** 自动包裹创建彩色分组框（6 色主题、计数徽章、双击/`F2` 重命名、拖标题栏/边框整体移动、组内空白透传框选、贴合内部素材、`Ctrl+Shift+G` 仅解散分组保留素材）；
  - 文字便签支持 **8 方向自由上下左右伸缩**（四角 + 四边中点抓手，默认自由拉伸，`Shift` 锁比）；选中便签底部弹出 **`NoteBar` 快捷格式条**（`A-` / `12~56px` 字号 / `A+` / 7 色圆点 / 亮暗底 / 解绑），右键菜单同步可设；
  - 右键图片 / GIF / 视频 / 色卡选择 **「创建头顶便签」**，即在素材上方生成绑定便签并建立虚线锚点——拖素材带便签、拖便签带素材（按住 `Alt` 拖拽可单独微调相对位置），也支持按 **`F2`** 为卡片添加简短单行描述胶囊；
- **画布目录**：点击右上角列表图标展开或收起，拖动图标可重新定位；目录会避开画布窗口边缘。
  - 按全部 / 便签 / 视频 / 截图筛选；点击分组标题可折叠，未命名素材仍会显示。
  - 绑定的头顶便签与原素材合并为一条，目录优先使用便签首行作为标题。点击条目可缩放并平滑定位到原素材。
- **双向联动 & 工程分享**：
  - 截图（`Ctrl+B`）、贴图右键「收入参考画布」、录屏完成弹窗「收入画布」均可一键入板；
  - 反向选中画布里的任意图片 / GIF / 视频（取当前帧并保留变换）/ 便签 / 色卡，按 **`T`** 或右键「**贴到桌面**」即刻弹出桌面置顶贴图；
  - 画布 **`Ctrl+C`** 智能复制文字 / 色值 / 图像 / 文件；支持拖入自动入库、外部增删文件实时同步、缺失重定位、**另存为新工程文件夹**及**打包导出 `.zip`**。

<br />

![SnipPin 多媒体画布支持文字图片 GIF 视频同屏播放演示](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@42c96e0/docs/media/canvas-media-demo.gif)

<sub>演示：文字便签 + 静态图片 + 动态 GIF + MP4 视频（含底部进度条推进）同屏流畅预览</sub>

<br />

![SnipPin 头顶绑定便签 8 方向自由伸缩改字号改色演示](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@42c96e0/docs/media/note-bind-demo.gif)

<sub>演示：右键图片 / GIF / 视频创建头顶绑定便签 → 8 方向自由拉伸 → 快捷字号与 7 色切换 → 双向联动整体拖拽</sub>

<br />

![SnipPin 分组框整体拖拽与灰度对比演示](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/board-demo.gif)

<sub>演示：拖住分组框标题整体移动内部素材、动态切换灰度对比（本 GIF 由 SnipPin 内置 <code>AnimatedGifEncoder</code> 生成）</sub>

<br />

![SnipPin 多媒体参考画布浅色主题](https://cdn.jsdelivr.net/gh/Visin1991/SnipPin@ee365fa/docs/media/board-light.png)

<sub>浅色画布主题（描述胶囊与分组标题自适应配色）</sub>

---

## 🔄 一体化工作流

```text
   F1 截图 / 标注 ───────┐                       ┌──→  Ctrl+C 复制文字 / 色值 / 图片
   Ctrl+Shift+R 录 MP4 ──┼──→  F4 多媒体参考画布  ├──→  T 反向贴到桌面 (F3 悬浮置顶)
   Ctrl+Shift+G 录 GIF ──┘    (分组 · 描述 · 工程) └──→  另存为新工程文件夹 / 导出 ZIP
```

---

## 📦 安装、卸载与自动更新

- **单文件安装向导 (`SnipPin-Setup.exe`)**：免管理员权限安装至 `%LocalAppData%\Programs\SnipPin`，自动检测已安装版本并支持无损覆盖升级（保留个人配置与自启设置）。
- **卸载程序 (`Uninstall.exe`)**：注册至 Windows「设置 → 应用 → 已安装的应用」，可选删除 `%AppData%\SnipPin` 配置并在退出后自动清理安装目录。
- **应用内更新**：通过 GitHub Releases API 检查更新（托盘右键「检查更新...」、偏好设置或关于窗口），支持静默检查、下载进度展示、SHA-256 校验与一键升级重启。

---

## ⌨️ 快捷键一览

<details open>
<summary><b>全局热键（可在“偏好设置”中自定义）</b></summary>

| 功能 | 默认快捷键 |
| --- | --- |
| 智能截图 | `F1` |
| 快速截图并保存 | `Ctrl + Shift + S` |
| 录制视频 (MP4) / 停止 | `Ctrl + Shift + R` |
| 录制 GIF / 停止 | `Ctrl + Shift + G` |
| 从剪贴板贴图 | `F3` |
| 打开多媒体参考画布 | `F4` |
| 显示 / 隐藏全部贴图 | `Shift + F3` |
| 切换鼠标穿透 | `Ctrl + Shift + X` |

**热键冲突**　「偏好设置 → 热键」默认启用「优先响应 SnipPin 热键」。例如其他程序已经注册了 `F1`，SnipPin 会尝试先处理这次按键，原程序将收不到它。关闭此选项并保存即可恢复常规注册方式。

- 优先模式适用于功能键（`F12` 除外）、`Print Screen` 和带 `Ctrl` 或 `Alt` 的字母、数字组合。包含 `Win` 的组合及其他按键只走常规注册。
- 如果后来启动的软件又拦截了按键，右键点击托盘图标，选择「重新取得热键优先权」。Windows 不保证固定的处理顺序。
- 被占用的热键每 2 秒重试一次常规注册，释放后无需重启。如果 SnipPin 内的两个功能用了同一个热键，请修改其中一个并保存。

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
