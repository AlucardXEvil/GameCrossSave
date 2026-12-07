<div align="center">

<img src="Assets/logo.png" width="88" alt="GameCrossSave Logo" />

# GameCrossSave

**轻量级 Windows 多设备局域网游戏存档同步工具（台式机 / 笔记本 / Windows 掌机互传）**

单文件免安装 · 随用随开不常驻 · 覆盖前强制备份 · 本地封面同步

[下载最新版 EXE](https://github.com/AlucardXEvil/GameCrossSave/releases/latest) · [原作者 B 站主页](https://space.bilibili.com/1736447535) · [MIT 协议](LICENSE)

</div>

> [!IMPORTANT]
> **免费开源声明**：本软件基于 MIT 协议**完全免费、开源**，严禁倒卖。如果你是通过付费购买获得的，请**立即找卖家退款**！

---

## 为什么做这个工具？

> 市面上有不少「自动识别、自动刮削」的工具，但存档备份是一件严肃的事——一旦机器识别错目录或静默覆盖，损失的可能是几十小时的心血。**GameCrossSave** 刻意保留由你亲手配置路径这一步，只把设备间繁琐的复制粘贴简化为一键操作，自己配好一次就不会再出错。**比起机器，我更相信自己。**

<p align="center">
  <img src="docs/screenshots/02-main.png" width="840" alt="GameCrossSave 主界面" />
</p>

---

## 3 步快速上手

### 1. 下载并同时打开
- 去 [Releases](https://github.com/AlucardXEvil/GameCrossSave/releases/latest) 下载单文件 `GameCrossSave.exe`，分别放到需要互传的**任意两台 Windows 电脑**（台式机、笔记本或 Windows 掌机均可）的任意目录，双击即可运行（关闭窗口即彻底退出，不常驻后台）。
- 两台设备连入**同一局域网 / Wi-Fi**，首次弹出防火墙提示请允许 **专用网络** 访问，界面会自动发现对方（搜不到也可手动填 `IP:端口`），确认两台机器右上角 **配对码** 一致（默认 `195270`）。

### 2. 添加游戏（配一次就够）
- 在一台电脑点 **「+ 添加游戏」**，填好游戏名称并选择本地存档文件夹（默认自动转为 `%LOCALAPPDATA%` 等通用路径）；可选填进程名（游戏运行时禁止覆盖）及本地/剪贴板 `Ctrl+V` 封面图。
- 在另一台电脑点 **「从对方导入游戏配置」** 或卡片上的 **「配对 / 合并到本机」** 即可同步配置与封面（若两台机器盘符不同，可按引导直接点 **「设置本机路径」** 选好对应文件夹，并通过匹配校验）。

<p align="center">
  <img src="docs/screenshots/03-add-game.png" width="760" alt="添加游戏与封面设置" />
</p>

### 3. 一键同步 & 随时还原
- 列表会自动标出 **本机较新 →**、**← 对方较新**、**已一致** 或 **冲突**。
- 点右上角 **「一键同步较新存档」** 自动完成单向同步（遇到两边都改过的 **冲突** 会自动跳过，等你手动选择保留哪边）；点 **「一键同步封面」** 可同步封面且对方界面自动刷新。
- **任何覆盖前都会先打包备份**到同级 `backups/` 目录，点 **「备份管理」** 随时一键回滚。

<p align="center">
  <img src="docs/screenshots/04-backups.png" width="760" alt="历史备份与还原" />
</p>

---

## 更多实用特性

- **搜索、筛选与差异直览**：主界面自动把需要同步/冲突的游戏置顶，支持关键字搜索；对比时点 **「看差异」** 可逐文件查看大小、修改时间及差异。
- **混放目录白名单与自定义备份目录**：添加游戏可选填「仅同步匹配文件」（如 `*.sav`），与游戏本体混放也不误删 EXE/资源；可在「设置」自定义备份目录，手动备份时可附带备注，并在右上角 **「同步记录」** 查看最近 50 次操作。
- **跨设备不同名配对与路径校验**：若两台电脑离线分别添加了不同名字的同一款游戏，或盘符路径不同，点 **「配对 / 合并到本机」** 即可对两边存档文件名进行体检校验后安全关联，重命名后也不断连。

## 常见问题

- **搜不到另一台设备？** 检查是否在同一路由器下（未开 AP 隔离）且防火墙已放行；也可直接输入对方顶部的 `IP:端口` 手动添加。
- **两台电脑存档路径或游戏名不一样怎么办？** 点对方卡片的 **「配对 / 合并到本机」**，可选择本机对应目录或合并到本机已有游戏，系统会检查两边文件名确认匹配后再绑定。
- **备份存在哪？** 默认保存在 `GameCrossSave.exe` 同级 `backups/` 文件夹（可在「设置」里自定义目录，单游戏默认保留最近 30 份 `.zip`）。

---

<details>
<summary>开发者：从源码构建 & 命令行参数</summary>

需要安装 **.NET 9.0 SDK**（Windows）：

```powershell
# 开发编译
dotnet build

# 发布单文件自包含 EXE
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```

可选启动参数：
- `--data-dir <路径>`：指定配置与备份存放目录
- `--port <端口>` / `--udp-port <端口>`：自定义 HTTP（默认 `19527`）或广播端口（默认 `19528`）
- `--browser` / `--no-browser`：改用系统默认浏览器打开，关闭标签页约 3 秒后自动退出
- `--headless`：无窗口模式运行

</details>

---

开源协议：[MIT License](LICENSE) · 原作者：[https://space.bilibili.com/1736447535](https://space.bilibili.com/1736447535)
