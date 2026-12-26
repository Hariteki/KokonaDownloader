# 海兔下载器

一个 Windows 下载工具：在网页里点下载，它会自动接手，用多线程把文件下得更快；BT 种子、磁力链接也能下。

**当前版本**：客户端 1.1.16 · 浏览器扩展 2.5.4  
**系统要求**：Windows 10（内部版本 19041）及以上，64 位

![主界面](screenshot/main.png)

## 能做什么

- **浏览器下载自动接管**：网页里点下载直接交给海兔，自动带上登录信息和浏览器信息，需要登录才能下的文件也能下。不想接管的网站可以在弹窗里点「不要接管本网站下载」，或者右键选「浏览器下载」只放行一次。
- **多线程分段下载**：HTTP / HTTPS / FTP 同时开多条连接下，速度更快；断了能接着下，续传前还会检查文件有没有变化，不会下坏。
- **BT / 磁力下载**：内置 aria2，支持做种；任务卡片上的小方块一格一格显示分片下到哪了。
- **扩展自己会连**：客户端开着，浏览器扩展自动就接上了，不用复制粘贴密钥。
- **界面顺手**：筛选、搜索、暂停 / 继续、单独限速都支持；自带多套主题配色和磨砂透明；有小进度窗、系统托盘和下载完成通知。

## 界面截图

| BT 下载（方块看分片进度） | 设置 |
|:---:|:---:|
| ![BT 下载](screenshot/bt.png) | ![设置](screenshot/settings.png) |

| 独立进度小窗 | 扩展弹窗 | 扩展设置 |
|:---:|:---:|:---:|
| ![进度小窗](screenshot/progress.png) | ![扩展弹窗](screenshot/extension-popup.png) | ![扩展设置](screenshot/extension-options.png) |

## 怎么用

1. 双击 `KokonaDownloader.exe` 运行客户端（第一次启动要解压文件，等几秒就好）。
2. 装浏览器扩展：Edge 打开 `edge://extensions`（Chrome 用 `chrome://extensions`）→ 打开「开发人员模式」→「加载解压缩的扩展」→ 选 `extension-v2` 文件夹。
3. 点浏览器工具栏上的海兔图标，看到「已连接」就配好了；之后在网页里点下载就会自动交给海兔。

> 更新扩展文件后，记得在扩展管理页点一次「重新加载」。

## 自己构建

需要 .NET 8 SDK（项目里带了一份本地 SDK，在 `tools/dotnet/`）。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1   # 客户端 + 扩展
node tools\pack_singlefile.mjs                         # 单文件 exe → dist\KokonaSingleFile
node tools\pack_extension.mjs                           # 扩展 zip → dist\
```

## 开源协议

桌面客户端与浏览器扩展使用 MIT 协议。内置的 aria2c（`vendor/aria2/aria2c.exe`）按 GPL v2 协议提供，海兔只通过本地接口调用它。
