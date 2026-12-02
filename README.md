# 路灯打点器

> 边看直播边按一下，事后按时间点批量切片。
> **它解决的是这一行里最烦的那件事：把你的打点时间，换算成录播文件里真实的时间轴。**

[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-informational)](#环境要求)
[![.NET](https://img.shields.io/badge/.NET-8-512bd4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)

支持 **B站 / 斗鱼 / 虎牙** 三个平台自动拉取开播时间。

很多打点工具只给你「直播已进行了多久」。但你真正要切的是**录播文件**，而录播姬 / OBS 都是等开播之后才开始录的 —— 录播文件的第 0 秒，通常比开播时刻晚几十秒到几分钟。这个差值没人替你算，于是所有时间点整体偏移，切片全部错位。

这个工具把这一步自动化了。

---

## 下载

**[⬇ 下载 `路灯打点器.exe`](https://github.com/Forever985/ludeng-marker/releases/latest)**

| | |
|---|---|
| 体积 | 约 64 MB（单文件，运行时已打包进去） |
| 安装 | **不需要安装**。双击就用，删掉文件夹即卸载 |
| 依赖 | 需要 WebView2 运行时 —— Win11 和较新的 Win10 已自带，老系统[下一份](https://developer.microsoft.com/microsoft-edge/webview2/)即可 |
| 不需要 | .NET 运行时、Node、Python、任何命令行工具 |

放在**有写权限的目录**里（桌面、`D:\路灯\` 都行，**不要放 `Program Files`**），首次运行会在 exe 旁边生成 `data\` 存配置。
想自己编译见下面的[从源码构建](#从源码构建)。

---

## 它到底怎么解决偏移问题

假设主播 21:00:00 开播，你在 21:05:27 按了一下打点。

- 只算「直播已进行」→ `00:05:27`
- 但录播姬是 21:01:13 才开始录的 → 录播文件里的那一刻其实是 `00:04:14`

差的这 73 秒，就是**录制延迟 D**。

手动校准的老办法是：等录播出来，找一个你认得出的画面，用「它的录播时间 − 本表给它的时间」倒推 D。麻烦、还容易算错。

本工具的做法是：**把录播姬生成的那份同名 `.xml` 弹幕文件拖进窗口**，它直接读文件头里录播姬自己写下的录制起始时刻，一次算出精确的 D，全表即刻重算。

```
录播时间 = (打点时刻 − 开播时刻) − D
```

而「开播时刻」也不用你手填 —— 填个房间号，点一下，直接问 B 站要。

---

## 三个按钮就能用起来

### ① 填房间号 → 拉取开播时间

粘直播间链接最省事，也可以只填房间号。点 **拉取开播时间**，三个平台都能自动认出来：

| 平台 | 认得的写法 |
|---|---|
| **B站** | `https://live.bilibili.com/21484828`、`live.bilibili.com/6?broadcast_type=0`、`/h5/6`、`/blanc/6`、`b23.tv/xxxx` 短链 |
| **斗鱼** | `https://www.douyu.com/9999`、`https://www.douyu.com/82088`（靓号会自动换成真实房间号） |
| **虎牙** | `https://www.huya.com/660000`、`https://www.huya.com/amazingj`（字母别名也行） |

只填纯数字（如 `21484828`）时，会依次尝试 B站 → 斗鱼 → 虎牙，取第一个查到的。

拉取成功后自动填好：

| 字段 | B站 | 斗鱼 | 虎牙 |
|---|---|---|---|
| 真实房间号 | `room_init.room_id` | 靓号换 `window.room_id` | `liveData.profileRoom` |
| 开播时间 | `room_init.live_time` | `betard.show_time` | `liveData.startTime` |
| 直播状态 | `live_status` 0/1/2 | `show_status` 1/2 + `videoLoop` | `liveStatus` ON/REPLAY/OFF |
| 标题 / 主播 | `get_info` + `get_anchor_in_room` | `room.room_name` / `nickname` | `liveData.introduction` / `nick` |

顶部徽章会显示「直播中 / 轮播中 / 未开播」，状态不对时一眼能看出来。

> **平台报"直播中"，但开播时间是几天甚至几个月前？** 工具会自动识别这种情况并在界面上高亮警告 —— 那是平台残留的旧值（实测虎牙有些房间的 `startTime` 是 33 天、130 天前）。直接拿它打点会让整张表的时间轴偏掉，请手动核对。
>
> 这一步**必须由程序本体发请求**，网页版做不到：三家平台的接口都不给 CORS 头，从别的源带 `Origin` 直接 403。实测确认过。所以自动拉取只在桌面版可用。

### ② 拖入录播姬 XML → 自动算出 D

把录播姬录完的那份 `.xml`（和视频同名、同目录）**直接拖进窗口**，或者点 **校准 D…** 选文件。

- 支持一次拖多个（分段录制的情况），取最早那段
- 读的是 `<BililiveRecorderRecordInfo start_time="...">`，录播姬用 `DateTimeOffset.Now.ToString("O")` 写入，精确到 0.1 微秒、带时区
- D 算完当场显示在输入框里，也可以手动微调

如果连 XML 都没有，还有一条退路：随便填个大概的 D，导出后看第一个点偏多少，把差值补进 D，全表自动跟着改。

### ③ 打点 → 导出

看直播的时候按一下就行：

- **窗口在前台**：空格 / 回车 / 点大按钮
- **窗口在后台**（比如全屏看直播）：全局热键，任何程序里都生效，任务栏会闪一下确认
  - 启动时自动挑选一个没被占用的组合键（依次尝试 `Ctrl+Alt+J` → `Ctrl+Alt+K` → `Ctrl+Shift+J` → `Ctrl+Alt+\`` → `F9`），**实际生效的那个会显示在界面上**
  - 特意避开了 `Ctrl+Alt+L` —— 那是 QQ 的锁定快捷键
- 打完还能回头补备注

---

## 常用直播间

切片的人通常盯固定的几个主播。每次开播前都要翻关注列表找直播间、切进来、再粘一次链接——工具把这一步省了。

展开「常用直播间」，填好房间号点 **把当前房间加进来**，之后：

- **点一行就直接切过去**——房间号、平台、场次名、开播时间一起换好
- **刷一次看谁在播**——所有收藏房间并发查一遍，在播的标红点、轮播的标黄点，一眼看到目标
- 有人在播时面板自动展开，标题旁边会显示「N 个在播」
- 从「不在播」变成「在播」时会提示一句，这是唯一值得提醒的时刻
- 每行 hover 出现「打开 / 删除」，打开是在系统浏览器里打开直播间

十几个房间并发刷一次实测 **约 0.5 秒**（4 路并发，压着不被风控的线）。

几个踩过的坑，都写在代码注释里了：

| 坑 | 处理 |
|---|---|
| **B站短号刷新后会变长号**（`6` → `7734200`），同一房间被收藏两次后刷新会变成两行一模一样的 | 刷新时检测到同房间就自动合并，保留先加的那条 |
| **不在播时的开播时间是「上次开播」**，拿它当本场起点会让整张表偏掉 | 切房间时只在确认在播、且时间在 24 小时内才采用 |
| **平台会报「直播中」但给一个 16 天前的开播时间** | 状态行直接写「开播时间不可信，点进来核一下」，不再显示「开播 16 天前」误导用户 |
| **圆点类名撞上页面已有的 `.live` 徽章样式**（`padding:1px 7px` 把 8px 撑成 14px），在播行整行歪 6px | 圆点改用独立类名 `.dot` |
| 单个房间查不到（已关播 / 号写错） | 只把那一行标红，其余照常更新，不拖垮整批 |

收藏列表和这一场打了多少点**互不干扰**：前者是工具配置，后者是这一场的数据；导出 JSON 备份的时候也不会把收藏夹混进去。

---

| 格式 | 用途 |
|---|---|
| **B站评论区** | 粘到录播视频评论区，B 站自动变成可点击时间戳 |
| **纯时间点** | 每行一个 `HH:MM:SS`，喂给 biliLive-tools 或任何脚本 |
| **CSV** | 表格里挑素材、加标签、分给剪辑 |
| **JSON** | 完整备份（含开播时间与 D），换机器原样还原 |
| **ffmpeg 批量** | 直接生成切片命令，可调前后留白秒数 |
| **SRT 章节** | 导入剪映 / PotPlayer 当章节跳转 |

---

## 绿色版

**解压即用，卸载即删。**

- 只有一个 exe，不需要安装、不写注册表、不碰系统目录
- 所有数据都在 exe 旁边的 `data\` 里：

```
路灯打点器.exe
data\
  state.json      ← 你的路灯数据
  window.json     ← 窗口大小记忆
  ludeng.html     ← 从 exe 释放出来的界面
  webview\        ← WebView2 缓存
```

- 整个文件夹复制到 U 盘就能带走，插到另一台电脑接着打点
- 只有 exe 被放在 `Program Files` 这类需要管理员权限的位置时，才退回 `%LOCALAPPDATA%\LudengMarker\`

---

## 环境要求

- **Windows 10 / 11**（x64）
- **WebView2 运行时** —— Win11 和较新的 Win10 已经自带。老系统装一次 [Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)，或直接装新版 Edge 也会有

不需要装 .NET，exe 是自包含发布的。

---

## 从源码构建

需要 .NET 8 SDK。

```bash
dotnet publish LudengMarker.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=none \
  -o dist
```

产物是单个 `dist\路灯打点器.exe`（约 64 MB，体积几乎全是 .NET 运行时 + WPF）。

只想编译调试、不分发单文件：

```bash
dotnet build LudengMarker.csproj -c Release
```

图标由 `tools/make_icon.py` 生成（需要 Pillow）。注意 PIL 的 `save(format="ICO", sizes=[...])` 只会写出 16×16 一档，脚本里是手工拼的 ICO 头。

---

## 项目结构

```
ludeng/
├── LudengMarker.csproj       # net8.0-windows, WPF + WinForms
├── MainWindow.cs             # 宿主：窗口、热键注册、存盘、批量房间刷新
├── Platforms.cs              # 平台适配器：B站 / 斗鱼 / 虎牙
├── ui/ludeng.html            # 全部界面与业务逻辑（嵌入为资源）
├── app.manifest              # asInvoker + permonitorv2 DPI
├── app.ico
├── tools/make_icon.py
├── tools/cdp-multi.js        # CDP 回归：多平台 + 公式 + 导出（35 项断言）
├── tools/cdp-favs.js         # CDP 回归：常用直播间（34 项断言）
└── dist/路灯打点器.exe
```

`Platforms.cs` 与 WPF 完全解耦，日志通过 `Platforms.Logger` 委托注入，所以可以单独拿一个控制台工程引用它做接口探测，不用起界面。`Platforms.QueryManyAsync` 是常用直播间的批量刷新入口，4 路并发、保持输入顺序、单条失败不影响整批。

界面是单个 HTML，以 `EmbeddedResource` 打进 exe，运行时释放到 `data\`，再用 `SetVirtualHostNameToFolderMapping` 挂到 `https://app.ludeng.local/`。这样分发只有一个文件，同时仍然能用浏览器那一套调试。

### 跑回归测试

两套脚本都是纯 DOM 黑盒，只通过界面元素和宿主消息驱动，不碰内部函数：

```bash
# 用调试端口启动，然后跑
LUDENG_DEBUG=1 ./bin/Release/net8.0-windows/路灯打点器.exe
node tools/cdp-multi.js     # 35 项
node tools/cdp-favs.js      # 34 项（会自己重启进程、写 state.json）
```

`cdp-favs.js` 必须能改到"启动时的初始状态"，所以它直接写 `data/state.json` 并重启进程——**不能只灌 localStorage**：桌面版启动时 `window.__LUDENG_BOOT__.state`（来自 `state.json`）优先级高于 localStorage，灌了也会被覆盖，测出来是假结果。这个坑我踩过一次，早期版本的"通过"其实是假阳性。

---

## 几个设计取舍

**热键为什么用 `RegisterHotKey` 而不是轮询 `GetAsyncKeyState`**
早期版本用轮询，理由是"`RegisterHotKey` 被占用时会静默失败"。这个判断是错的：轮询有一个更严重的缺陷 —— 它**根本不知道该组合键已经被别的程序占用**，会跟对方一起响应。实测撞过一次：热键设成 `Ctrl+Alt+L`，正好是 QQ 的锁定快捷键，结果按一下把自己的 QQ 锁了。
现在改成 `RegisterHotKey` + 候选列表：注册成功就独占（只有我响应），失败就换下一个并记日志，全失败则界面上明说"全局热键不可用"。**宁可明确告诉你没有，也不要跟别的软件抢按键。**

**热键打点为什么不能弹 confirm**
热键通常在窗口最小化或压在别的窗口下面时按。`confirm()` / `alert()` 是**模态**的，会阻塞 WebView2 渲染线程，用户看不到那个框、只感觉"按了没反应"，同时整页卡死。所以热键路径走静默分支：没设开播时间就只弹一个 toast 提醒，绝不猜开播时间（猜错整张表都会偏）。

**B 站接口为什么在 C# 里请求**
浏览器里 `fetch` 会被 CORS 拦（实测带 `Origin` 头返回 403）。放在宿主里发请求既绕开限制，也不用让用户去装「允许跨域」的插件。

**为什么读 XML 而不是猜 D**
没有可靠的猜测方式。录播姬的 `start_time` 是它自己写下的真实起录时刻，是这个问题唯一的精确答案。

**`live_time` 为什么两个接口格式不一样**
`room_init` 返回 Unix 秒，未开播时是哨兵值 `-62170012800`；`get_info` 返回字符串 `"YYYY-MM-DD HH:mm:ss"`，未开播时是 `"0000-00-00 00:00:00"`。所以判断是否在播要看 `live_status`（0 未开播 / 1 直播中 / 2 轮播），不能看 `live_time`。

---

## 已知限制

- **支持 B站 / 斗鱼 / 虎牙**。抖音没有做：`webcast/room/web/enter` 在没有完整浏览器指纹（`ttwid` + 签名）时返回 HTTP 200 但 body 为 0 字节。与其塞一个随时会烂的适配器，不如老老实实让用户手填开播时间 —— 手填功能三家都通用。
- **D 是单一常量**。如果录制中途断流重连，录播姬会分段，各段的 D 不一样。当前取的是最早那段的 D —— 跨段使用请以对应段的 XML 为准。
- **ffmpeg 的 `-c copy` 只能切在关键帧上**，想要帧精确必须重编码（把 `-ss` 挪到 `-i` 之后并去掉 `-c copy`）。
- **自动拉取需要联网**；断网时手动填开播时间，其余功能完全离线可用。
- **平台数据不总是可信**：开播时间异常久远时工具会标黄警告，但最终仍要人来判断。
- **常用直播间不会自动轮询**。它只在启动时和点「刷新状态」时查一次，没有后台定时器——做成常驻轮询会让这个绿色小工具变成一个一直在发请求的进程，不值得。想盯开播用 DDTV 这类专门工具更合适。
- **收藏列表没有分组/备注**。目前按加入顺序排，房间多了以后靠主播名找。

---

## License

[MIT](LICENSE)