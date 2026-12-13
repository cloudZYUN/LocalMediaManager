<p align="center">
  <img src="assets/brand/lmm-logo-light.svg" width="540" alt="Local Media Manager">
</p>

<h3 align="center">本地优先 · 跨端同步 · 开箱即用的私人影片与多媒体管理平台</h3>

<p align="center">
  <a href="https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases"><img alt="Release" src="https://img.shields.io/github/v/release/xiaoxuan19911030-commits/LocalMediaManager?include_prereleases&style=flat-square&color=2563eb"></a>
  <a href="https://github.com/xiaoxuan19911030-commits/LocalMediaManager/actions/workflows/ci.yml"><img alt="CI" src="https://img.shields.io/github/actions/workflow/status/xiaoxuan19911030-commits/LocalMediaManager/ci.yml?branch=main&style=flat-square&label=CI"></a>
  <img alt="Platform" src="https://img.shields.io/badge/平台-Windows%20%7C%20飞牛%20fnOS%20%7C%20Docker-0ea5e9?style=flat-square">
  <a href="https://xiaoxuan19911030-commits.github.io/LocalMediaManager/guide.html"><img alt="User Guide" src="https://img.shields.io/badge/新手指南-详细图文教程-10b981?style=flat-square"></a>
  <a href="LICENSE"><img alt="GPL-3.0-only" src="https://img.shields.io/badge/license-GPL--3.0--only-7c3aed?style=flat-square"></a>
</p>

<p align="center">
  <a href="https://xiaoxuan19911030-commits.github.io/LocalMediaManager/">🌐 项目主页</a> ·
  <a href="#一30-秒看懂选择哪种方式">安装方式对比</a> ·
  <a href="#二三端快速开始">快速开始</a> ·
  <a href="https://xiaoxuan19911030-commits.github.io/LocalMediaManager/guide.html">📖 完整使用与配置指南</a> ·
  <a href="deploy/docker/README.md">🐳 通用 Docker 部署说明</a> ·
  <a href="#四安全设计与开发构建">本地构建与架构</a>
</p>

---

## 核心特性

**Local Media Manager（LMM）** 采用统一的 **.NET 8 核心服务 + React 19 / Material UI 前端 + SQLite** 架构，无论单机使用还是家庭 NAS 多端联动，都能获得完全一致的功能与数据体验：

| 模块 | 能力亮点 |
|---|---|
| 🎬 **多类型媒体库** | 支持 **标准影片库**（识别番号自动刮削；「自动归档影片」默认关闭，**不移动原片**，资源按 Emby / Jellyfin / Kodi / 飞牛影视规范命名）、**普通媒体库**（散片 / 自拍直接平铺）与 **文件夹媒体库**（按主题 / 人物目录折叠为电视剧式合集卡，支持分季筛选与自定义封面）。 |
| 🏷️ **身份不丢失** | 跨库唯一的影片身份（`Movie` + 多 `MediaFile` 副本）：**重命名、换目录、跨库总扫描**均可自动重链指纹，**评分、收藏、标签、演员与播放记录完整保留**；演员页提供沉浸式卡片与收藏，支持全库合并重复演员，合并结果在重新同步 / NFO 导入时不会复活并严格防短昵称、共享别名误绑。 |
| 🔎 **灵活刮削生态** | 内置直连 **JavBus**（支持镜像测速），并支持应用内一键部署独立刮削容器：**飞牛 NAS** 为 [Amane](https://github.com/sqzw-x/amane) + [MetaTube](https://github.com/metatube-community/metatube-sdk-go) + [Javinizer-Go](https://github.com/javinizer/javinizer-go)（`lmm-scraper` 项目），**Windows 本机**为 Amane + MetaTube（不捆绑主程序、自动回填地址与 Token）。 |
| 🖼️ **截图、GIF 与查重** | 支持 **FFmpeg 智能截图池、预览图与动态 GIF 封面**；悬浮播放器可一键截取 **3 / 5 / 8 秒 720p 高清 GIF** 并加入详情页图库；重复影片支持**番号 / 路径 / Hash 规则查重 + 画面视觉查重**；可选本地 **ONNX / YuNet** 人物识别。 |
| 🤖 **AI 智能助手（可选）** | 侧边栏可配置 **OpenAI / Gemini 兼容 API**，支持思考程度、Token 用量与耗时统计；用于生僻番号两轮深度补全（短番号防电商误抓）、标题 / 简介纯中文翻译、AI 辅助缩短命名、高置信度重复演员复核与演员简介 / 别名补全。不配置 API 时不会上传任何内容。 |
| 📱 **桌面 + 网页 + 手机** | Windows 自带安装包双击即用；也可连接家中 NAS，支持 **局域网 20 年私有 CA 信任**与 **一键呼出本机 PotPlayer / VLC / 迅雷影音直推播放**；手机浏览器 / 飞牛 App 自动适配移动端视图。 |
| 🛡️ **数据安全优先** | 校验和迁移 `SchemaMigrations`；删除、清理与整理统一先 **Preview 预览 → 二次确认**（自动归档任务带 SHA-256 校验、可回滚）；用户手工评分、标签、锁定图片与 NFO 优先级始终高于自动同步。 |

---

## 一、30 秒看懂选择哪种方式

| 运行方案 | 适合人群 | 优势与特点 | 获取文档 |
|---|---|---|---|
| **1. Windows 独立桌面端** | 影片存在电脑本地 / 移动硬盘 | 自包含 `.NET 8`，双击安装包即用；支持软件内**一键下载 FFmpeg**、**一键部署本机 Docker 刮削器** | [点击查看](#-1-windows-独立桌面端推荐电脑单机用户) |
| **2. 飞牛 fnOS 原生应用（FPK）** | 使用飞牛 NAS（x86_64） | 与应用中心深度集成；支持**官方「应用设置 → 可访问的文件」授权（约 10～15 秒，可刷新检测）**与**一键部署独立 NAS 刮削器** | [点击查看](#-2-飞牛-fnos-原生应用推荐飞牛-nas-用户) |
| **3. 通用 NAS Docker Compose** | 群晖 / 绿联 / 威联通 / Unraid / Linux | 标准 `docker-compose.yml` 开箱即跑，已内置 FFmpeg，同时提供网页端 + 桌面远程连接接口 | [Docker 说明](deploy/docker/README.md) |

> [!TIP]
> 已经有了 NAS 端？你随时可以在 Windows 桌面端切换成 **「Docker / NAS Server」** 模式，直接享受桌面端流畅界面与本地播放器硬件解码体验，详情请看 [📖 完整使用指南](https://xiaoxuan19911030-commits.github.io/LocalMediaManager/guide.html)。

---

## 二、三端快速开始

### 1. Windows 独立桌面端（推荐电脑单机用户）

1. 下载安装包 `Local Media Manager_<版本>_x64-setup.exe` 并安装（如弹出 SmartScreen 提示，点击 **「更多信息 → 仍要运行」** 即可）。
2. 打开即可直接新建媒体库、扫描入库并调用系统默认或自定义播放器观看。
3. **按需一键增强（均可在软件 `设置 → 插件中心` 内部完成）**：
   - **FFmpeg 自动截图 / GIF**：未安装时默认自动关闭（不影响扫描与刮削），在设置页点 **「一键下载并配置 FFmpeg」** 即可。
   - **Amane + MetaTube 外部刮削器**：独立运行在 LMM 安装目录之外（不要放进软件目录或 `plugins`）。本机装好 Docker Desktop 后，直接在插件中心点 **「一键安装并接入」**，软件会自动启动容器（默认端口 `18086` / `8080`）并回填地址与 Token；Javinizer-Go 可按使用指南中的模板手动部署后接入。纯桌面本地模式下若 Docker Desktop 未启动，首页会显示提示与 **「一键启动 Docker」** 按钮。

### 2. 飞牛 fnOS 原生应用（推荐飞牛 NAS 用户）

> [!IMPORTANT]
> 请严格按照 **「先导镜像 → 再装 FPK」** 顺序操作（安装包不强制依赖外网拉镜像）：

1. 打开飞牛 **「Docker → 本地镜像 → 添加/导入镜像」**，导入 `localmediamanager-images-<版本>.tar`（包含 `server`、`remote-edge`、`gateway` 三个镜像）。
2. 打开飞牛 **「应用中心 → 手动安装」**，上传 `localmediamanager-<版本>.fpk` 安装。
3. 打开应用后，在首页引导或「媒体库」弹窗点击 **「授权媒体目录」**，软件会打开飞牛官方 **「应用设置 → 可访问的文件」**；添加或勾选你的**顶层媒体根文件夹**并点击 **「保存」**，等待约 **10～15 秒**后回到软件点击 **「刷新目录」**（通常会自动检测到），**无需手动重启应用**，此后该目录下新增子文件夹无需再授权。
4. 需要增强刮削时，打开 **「设置 → 插件中心」** 点击 **「一键部署并接入 NAS 同步服务」**，即可自动创建完全独立的 `lmm-scraper` Docker 项目（Amane + MetaTube + Javinizer-Go）并回填连接。

### 3. 通用 NAS / 标准 Docker Compose 部署

- 编排文件位于 [deploy/docker/docker-compose.yml](deploy/docker/docker-compose.yml)，完整步骤见 [deploy/docker/README.md](deploy/docker/README.md)。
- 挂载数据目录 `/data`、TLS 证书目录 `/certs` 及任意多个媒体目录 `/media-roots/<名称>` 后执行 `docker compose up -d`：
  - **网页访问**：`http://<NAS_IP>:8088`
  - **桌面端连接**：`https://<NAS_IP>:47931`（首次需在软件内下载安装一次 20 年有效期的 `lmm-local-ca.crt` 根证书）

---

## 三、架构概览

```mermaid
flowchart LR
    UI["Windows 桌面端 (Tauri 2)\n网页浏览器 / 飞牛手机 App"]
    Edge["Gateway Proxy / Remote Edge\n(同源注入或 20 年私有 CA LAN HTTPS)"]
    Server["LocalMediaManager Server (.NET 8)\n扫描 / 刮削 / 搜索 / NFO / AI / FFmpeg"]
    DB[("SQLite 主库 + 配置库\n/data")]
    Media[("已授权媒体目录\n/media-roots")]
    Scraper["独立可选刮削服务 (lmm-scraper)\nAmane · MetaTube · Javinizer-Go · 代理"]
    AI["可选 AI 服务\nOpenAI / Gemini 兼容"]

    UI -->|桌面直连或 HTTPS| Edge
    Edge --> Server
    Server --> DB
    Server --> Media
    Server -.按需 HTTP 调用.-> Scraper
    Server -.仅配置后按需调用.-> AI
```

---

## 四、安全设计与开发构建

### 核心数据保护原则

- **Schema 升级可追溯**：数据库结构仅通过递增编号并校验和验证的 SQLite Migration 变更。
- **危险操作前必先预览**：删片、清理重复文件、清理缺失记录和批量文件重命名统一提供 `Preview` 与确认弹窗。
- **隔离的外部刮削与容器边界**：[Amane](https://github.com/sqzw-x/amane) / [MetaTube](https://github.com/metatube-community/metatube-sdk-go) / [Javinizer-Go](https://github.com/javinizer/javinizer-go) 作为独立服务运行，不与 LMM 核心存储或容器生命周期混同；即使刮削器离线，已入库影片的浏览、播放和整理依然完全正常。

### 本地源码构建与测试

```powershell
# 安装前端依赖
pnpm install --frozen-lockfile

# 类型检查与测试
pnpm build:web
dotnet test backend/LocalMediaManager.Bridge.Tests/LocalMediaManager.Bridge.Tests.csproj -c Release
dotnet test remote-edge/LocalMediaManager.RemoteEdge.Tests/LocalMediaManager.RemoteEdge.Tests.csproj -c Release
cargo test --manifest-path src-tauri/Cargo.toml --lib

# 构建 Windows 自包含桌面端安装包
pnpm bridge:publish
pnpm migration:publish
pnpm tauri:build

# 构建固定 FFmpeg 运行层与 Docker 镜像
pwsh -NoProfile -File tools\build-lmm-runtime.ps1
docker compose -f deploy/docker/docker-compose.yml -f deploy/docker/docker-compose.build.yml build
```

---

## 文档导航

| 文档 | 内容说明 |
|---|---|
| [🌐 项目主页](https://xiaoxuan19911030-commits.github.io/LocalMediaManager/) · [📖 完整使用指南（网页版）](https://xiaoxuan19911030-commits.github.io/LocalMediaManager/guide.html) | 面向普通用户的全流程说明（含刮削、目录授权、备份恢复与常见问题，另有 [Markdown 版](docs/USER_GUIDE.md)） |
| [🐳 通用 Docker 部署说明](deploy/docker/README.md) | 群晖 / 绿联 / 威联通 / Unraid 等通用 NAS Docker 部署细节 |
| [🤝 贡献指南](CONTRIBUTING.md) · [安全策略](SECURITY.md) | 贡献流程与漏洞反馈规范 |

## 开源协议

本项目基于 [GPL-3.0-only](LICENSE) 协议开源。第三方组件与致谢声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
