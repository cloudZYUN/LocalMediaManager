# Local Media Manager 安装与使用完整指南

> 零基础保姆级指南 · 支持 **Windows 独立桌面端** · **飞牛 fnOS** · **通用 NAS Docker Compose**

---

## 目录导航

- [快速选型：我该装哪一版？](#快速选型我该装哪一版)
- [一、安装与首次启动](#一安装与首次启动)
  - [1. Windows 纯电脑单机版](#1-windows-纯电脑单机版)
  - [2. 飞牛 fnOS 原生版（FPK）](#2-飞牛-fnos-原生版fpk)
  - [3. 通用 NAS（群晖 / 绿联 / 威联通 / Unraid Docker）](#3-通用-nas群晖--绿联--威联通--unraid-docker)
- [二、Windows 桌面端连接 NAS（可选，体验更爽）](#二windows-桌面端连接-nas可选体验更爽)
- [三、建库选型与首次扫描](#三建库选型与首次扫描)
- [四、网络代理、刮削器与 FFmpeg 配置（一键傻瓜化）](#四网络代理刮削器与-ffmpeg-配置一键傻瓜化)
  - [1. 网络代理怎么填？](#1-网络代理怎么填)
  - [2. 内置 JavBus 与演员资料源](#2-内置-javbus-与演员资料源)
  - [3. 一键部署 Amane + MetaTube + Javinizer-Go 刮削器（Windows & NAS）](#3-一键部署-amane--metatube-刮削器windows--nas)
  - [4. FFmpeg 自动截图与 GIF](#4-ffmpeg-自动截图与-gif)
- [AI 智能助手（可选）](#ai-智能助手可选)
- [五、安全备份与卸载重装恢复说明（重要）](#五安全备份与卸载重装恢复说明重要)
- [六、常见问题速查（FAQ）](#六常见问题速查faq)

---

## 快速选型：我该装哪一版？

```text
你的影片平时放在哪里？
├─ 放在电脑硬盘 / 移动硬盘 ──────────▶ 装【Windows 纯电脑单机版】（双击安装包直接用）
└─ 放在家里 NAS（飞牛 / 群晖等） ───▶ NAS 上装【飞牛 FPK 或 Docker Compose】
                                       └─ 想在电脑上用本地播放器极速硬解？
                                          再装一个【Windows 桌面端】连上 NAS 即可！
```

---

## 一、安装与首次启动

### 1. Windows 纯电脑单机版

1. 运行 `Local Media Manager_<版本>_x64-setup.exe` 安装。
   > [!NOTE]
   > 软件已内置 `.NET 8` 运行环境，无需额外配置 .NET。如果 Windows 弹出 SmartScreen 保护拦截，点 **「更多信息 → 仍要运行」** 即可。
2. 首次启动会自动初始化数据目录（`%LOCALAPPDATA%\local.media.manager\数据`）；以后有新版本时**直接覆盖安装新版 `.exe`**，影片资料、评分、标签与设置都会自动保留。
3. **如遇双击无反应或提示缺少 DLL（正常 Win11 一般不需要）**：
   - 安装 **Visual C++ 2015–2022 运行库（x64）**：[`vc_redist.x64.exe`](https://aka.ms/vs/17/release/vc_redist.x64.exe)（[微软官方说明](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist)）
   - 精简版/老版本 Win10 若缺桌面网页内核，安装 **Edge WebView2 Runtime**：[微软下载页](https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/)

---

### 2. 飞牛 fnOS 原生版（FPK）

> [!IMPORTANT]
> **必须严格按「先导镜像 → 再装 FPK」两步操作**（本安装包不强制依赖从外网拉镜像）：

1. **导入离线镜像包**：
   - 打开飞牛 **「Docker → 本地镜像 → 添加/导入镜像」**，选择 `localmediamanager-images-<版本>.tar`。
   - 导入完成后，确认列表中出现同版本的 `localmediamanager-server`、`localmediamanager-gateway`、`localmediamanager-remote-edge` 三个镜像。
2. **安装 FPK 应用**：
   - 打开飞牛 **「应用中心 → 手动安装」**，上传并安装 `localmediamanager-<版本>.fpk`。
3. **应用内授权媒体目录（v3.5.6 官方应用设置流程，无需手动重启）**：
   - 打开「本地媒体管理器」，在首页欢迎向导或 **「媒体库 → 新建媒体库 → 授权媒体目录」** 中点击 **「授权媒体目录」**。
   - 软件会自动打开飞牛官方 **「应用设置 → 可访问的文件」**；在这里添加或勾选你的**顶层媒体根文件夹**（例如整个影视总目录或对应存储空间根目录），然后点击 **「保存」**。
   - 等待约 **10～15 秒**，回到软件点击 **「刷新目录」**（通常会自动检测并刷新列表）。**无需停用/启动应用，也无需手动重启**；此后该根目录下新增子文件夹会直接可见。

---

### 3. 通用 NAS（群晖 / 绿联 / 威联通 / Unraid Docker）

1. 复制仓库中的 [deploy/docker/docker-compose.yml](../deploy/docker/docker-compose.yml)，按你 NAS 的真实路径修改挂载：
   ```yaml
   volumes:
     - /volume1/docker/lmm/data:/data         # 数据与数据库目录
     - /volume1/docker/lmm/tls:/certs         # 局域网 HTTPS 证书目录
     - /volume1/movies:/media-roots/movies    # 媒体目录 1（可挂多个）
     - /volume2/videos:/media-roots/videos    # 媒体目录 2
   ```
2. 执行 `docker compose up -d`（默认从 GHCR 拉取 `server` / `web` / `remote-edge` 三个同版本镜像；离线环境请注意 fnOS 的 `localmediamanager-images-<版本>.tar` 只含 `server` / `gateway` / `remote-edge`，通用 NAS 还需自行构建或导入 `localmediamanager-web`，详见 [Docker 说明](../deploy/docker/README.md)）。
3. 启动后，浏览器打开 **`http://<NAS_IP>:8088`** 即可使用；容器内已自带 FFmpeg。

---

## 二、Windows 桌面端连接 NAS（可选，体验更爽）

如果你想在电脑上直接浏览 NAS 媒体库、一键调用本机 **PotPlayer / VLC / 迅雷影音** 硬解流畅播 NAS 原片：

1. 在电脑端打开 **「设置 → 数据服务器」**，运行模式选 **`Docker / NAS Server`**，服务器地址填写：**`https://<NAS_IP>:47931`**。
2. **首次安装信任证书（仅需一次，有效期 20 年）**：
   - 点击旁边的 **「下载 NAS 证书」**（或浏览器访问 `https://<NAS_IP>:47931/ca.crt`，点高级继续下载 `lmm-local-ca.crt`）。
   - 双击下载好的 `lmm-local-ca.crt` → 点击 **「安装证书」** → 选择 **「将所有的证书都放入下列存储」** → 点击浏览选择 **「受信任的根证书颁发机构」** → 一路确定完成。
3. 回到设置页点击 **「测试连接」并保存** 即可。
   > [!TIP]
   > - 只在浏览器使用网页版或飞牛 App、或者只在纯电脑单机使用时，**不需要安装任何证书**。
   > - 装完一次根证书后有效期 20 年，后续软件升级或路由器换局域网 IP 都不用重装证书。

---

## 三、建库选型与首次扫描

打开 **「媒体库 → 新建媒体库」**，根据文件夹里存放的内容选择最合适的类型：

| 媒体库类型 | 最适合放什么视频？ | 效果与特点 |
|---|---|---|
| **标准影片库** | 有规范番号的电影（如日韩番号、FC2 等） | 自动识别番号，在线刮削标题、简介、海报、背景图、演员与 NFO；支持按番号自动去重、智能整理重命名与资料补全。 |
| **普通媒体库** | 无番号单部散片、自拍、主播 / 网红录像 | 不联网刮削，直接平铺展示在影片墙；支持 FFmpeg 自动截图池、手选电影封面或缩略图，支持标签、收藏与评分。 |
| **文件夹媒体库** | 按人物、主题或系列分文件夹打包的合集 | 按顶层子文件夹折叠成「合集卡」；点进去支持按子目录分季浏览、整套重命名、批量打标、一键换合集封面。 |

> [!IMPORTANT]
> **标准影片库默认不移动原片。** 新建标准库时 **「自动归档影片」开关默认关闭**，原视频始终留在原文件夹，适合做种、只读盘或老硬盘。同步生成的资源按 **Emby / Jellyfin / Kodi / 飞牛影视** 兼容规范命名：
>
> - `poster.jpg`（海报）、`thumb.jpg`（缩略图）、`fanart.jpg`（背景图）
> - `<番号>-wallcrop.jpg`（影片墙裁切图）
> - `extrafanart/`（剧照、预览图、截图与 GIF）
> - `<原片名>.nfo`（与原视频同名）
> - 外挂字幕与原片同目录存放
>
> 关闭「自动归档影片」时，媒体库卡片右上角 **「更多 → 整理文件」** 只会就地规范资源命名，**不会移动原片**。开启后，「更多 → 整理文件」才会把影片移入 `<library>/<code>/`（即 `<媒体库>/<番号>/`），任务在后台执行、带 **SHA-256 校验**，并支持回滚。

### 播放器 GIF、查重与演员

- **悬浮播放器 GIF**：播放时点工具栏的 **GIF** 按钮，即可从当前位置一键截取 **3 秒 / 5 秒 / 8 秒**（另可选 10 秒）**720p 高清 GIF**，生成后自动加入影片详情页图库。
- **重复影片**：在 **「数据问题处理 → 重复影片」** 中支持**规则查重**（番号 / 路径 / Hash）与**视觉查重**（无番号或画质对比）；可先并排对比画面，再预览确认清理。
- **演员**：演员页提供沉浸式演员卡与收藏；支持**全库合并重复演员**。合并后的演员在重新同步或 NFO 导入时**不会重新创建**，并对短昵称、共享别名严格防误绑。
- **来源类型怎么选**：电脑插本地硬盘 / NAS 本地磁盘选 **「本地」**；挂载的 SMB / NFS 网盘或移动网络盘务必选 **「远程挂载」**（断网或未挂载时会自动标离线并跳过清理，防误删入库记录）。
- **开始入库**：建库保存后，直接点媒体库页面右上角的 **「增量扫描」**（支持多库一次总扫描，跨库移动文件也能保留原有评分与标签）。

---

## 四、网络代理、刮削器与 FFmpeg 配置（一键傻瓜化）

> [!TIP]
> 在 **「设置 → 插件中心」** 改完任何选项后，记得点右下角 **「保存设置」**，可点 **「检测全部来源」** 确认连通性。

### 1. 网络代理怎么填？（v3.6.5 全自动探测 + 47839 统一中继）

| 使用场景 | 推荐设置方式 | 注意事项 |
|---|---|---|
| **默认开箱（推荐，无需手填）** | 保持默认 **「自动（推荐）」**，软件自动按 **① 直连 → ② 系统/环境代理 → ③ 备用代理 → ④ 自动查找本机/宿主机运行中的代理端口（34 个常用端口 + Windows 监听端口兜底）** 顺序择优并自动填入，可随时点 **「自动检测网络」** 刷新 | 本机、局域网与国内主流网盘默认直连；若直连与本机代理均不通，状态栏会显橙色 **「未检测到代理」** 提醒开启代理软件 |
| **同步容器统一中继（47839 端口）** | 设置页只保留唯一「外网刮削与更新代理」，一键部署的 Amane / MetaTube / Javinizer 容器默认通过内建代理中继（`http://host.docker.internal:47839`）联网 | 修改或自动发现代理后**容器立刻热生效**，无需在代理软件开启局域网共享，也无需删容器重建；旧容器点一次「启动容器」即自动升级 `.env` |
| **代理在局域网另一台设备上** | 在代理所在设备开启 **「允许局域网连接（Allow LAN）」**；在 LMM「备用 / 自动发现代理地址」填入 **`http://<代理设备局域网IP>:<HTTP端口>`**（裸写 `IP:端口` 会自动补全 `http://`） | 只填 `http://` 或 `https://`，**不支持 `socks5://`** |

---

### 2. 内置 JavBus 与演员资料源（不部署插件也能用）

- **JavBus**：不部署任何 Docker 刮削插件也能开箱即用。软件已内置直连与**镜像测速**，默认开启；如果主域名连不上，点开设置里的 **「批量测通镜像池」** 一键测速并切换到最快的可用域名；遇到验证提示按页面说明粘贴 Cookie 即可。不想用某个外部插件时，直接在插件中心关闭对应开关并保存即可跳过。
- **演员资料源**：内置 **Wikipedia JP（日文维基百科）** 现已默认作为兜底来源开启（排在 Amane / MetaTube 之后，可在插件中心单独开关），支持解析三围、身高、罩杯、血型、出道与旧艺名；批量补全支持括号复合名拆词、Amane 同名重复条目择优，并自动跳过男优、网页脏词、素人描述与 30 天内无新资料条目；「演员 → 更多 → 清理空演员」还提供默认不勾选的「同时清理已识别男优」「同时清理网页脏词演员」安全选项（仅删演员与关联，绝不动影片）。

---

### 3. 一键部署 Amane + MetaTube + Javinizer-Go 刮削器（Windows & NAS）

> Windows 桌面端与飞牛 NAS 一键部署均支持同时创建 **Amane + MetaTube + Javinizer-Go** 三个独立容器（统一放入独立的 `lmm-scraper` 项目），自动检测并顺延被占用的宿主机端口、自动经 `47839` 统一中继联网并回填地址与 Token。

**Amane**（多源增强刮削与演员 / 高画质图补全）、**MetaTube**（高速备用刮削后端）与 **Javinizer-Go**（多站聚合：元数据、演员、封面与预览图）均作为独立容器运行，**不要放进 LMM 安装目录或 `plugins` 文件夹**——LMM 升级或卸载不会丢失它们的配置和数据，平时不用也能按需启停。默认端口：**Amane `18086`、MetaTube `8080`、Javinizer-Go `8765`**。

> [!NOTE]
> **关于新版本升级**：LMM 主程序内的「检查更新」只检查 LMM 本身的发布版本（Windows 桌面本地模式支持「一键更新」：沿用代理下载官方安装包 → 校验 SHA-256 → 自动覆盖安装）；一键部署的 Amane（`ghcr.io/sqzw-x/amane:latest`）、MetaTube（`ghcr.io/metatube-community/metatube-server:latest`）与 Javinizer-Go（`ghcr.io/javinizer/javinizer-go:latest`）均跟踪 `:latest` 最新标签，可在 LMM 一键卡片里点击 **「更新镜像」** 拉新。

#### 场景 A：Windows 纯电脑端（Docker Desktop 最傻瓜化）
1. 在电脑上安装并启动 [**Docker Desktop**](https://www.docker.com/products/docker-desktop/)。
   - 如果本机已部署过刮削服务、但 Docker Desktop 没启动，**纯桌面本地模式首页会显示提示条和「一键启动 Docker」按钮**，点一下软件会自动启动并等待 Docker 就绪；也可在插件中心点 **「一键启动 Docker Desktop」**。
2. 打开 LMM **「设置 → 插件中心 → 本机同步服务部署」**：
   - 默认端口为 Amane `18086`、MetaTube `8080`、Javinizer-Go `8765`；若本机端口被占用或落在系统保留段内会自动顺延并回填。
   - 无需单独填写容器代理——三个容器默认接入内建统一中继 `http://host.docker.internal:47839`，自动跟随上方「外网刮削与更新代理」热生效。
   - 点击 **「一键安装并接入」**，稍候片刻软件会自动创建容器、初始化并读取 Amane / Javinizer Token 并等待接口就绪，回填 `http://127.0.0.1:<端口>/` 与 Token 并自动保存接入。
   - 后续随时可在同一张卡片里点击 **启动 / 停止 / 重启 / 更新镜像 / 移除容器**（或导入 `.tar` 离线镜像）。

#### 场景 B：飞牛 fnOS NAS 端（全新一键部署！）
1. 在网页端（或已连上 NAS 的 Windows 桌面端）打开 **「设置 → 插件中心 → 一键部署 NAS 同步服务（Amane + MetaTube + Javinizer）」**。
2. 默认端口为 Amane `18086`、MetaTube `8080`、Javinizer-Go `8765`（如宿主机端口被其他服务占用，部署或启动时会自动顺延到相邻可用端口并回填）；容器代理自动走统一中继 `http://host.docker.internal:47839`，无需重复填写。
3. 点击 **「一键部署并接入 NAS 同步服务」**：
   - 后台会在 NAS 独立创建名为 **`lmm-scraper`** 的 Docker Compose 项目（注意：如果你之前自己建过同名容器 `lmm-amane` / `lmm-metatube` / `lmm-javinizer`，请先删除旧同名容器以免冲突）；
   - 等接口就绪后**自动获取你的 NAS 局域网 IP 与 Amane / Javinizer API Token**，回填 `http://<NAS_IP>:18086/`、`http://<NAS_IP>:8080/`、`http://<NAS_IP>:8765/` 与 Token 并保存。

#### 场景 C：群晖 / 威联通 / 绿联等通用 NAS 手动 Compose 部署
1. 通用 Docker NAS 在「设置 → 插件中心」可点 **「下载 docker-compose.yml」**（或展开下方完整 YAML 手动新建），在 NAS Docker Compose 新建独立项目 **`lmm-scraper`** 并启动。
2. 启动几秒后，到项目目录下的 **`<项目路径>/scraper-data/amane-data/token`** 查看生成的一串 Token（若改过数据目录前缀 `<自定义>`，路径为 `<项目路径>/<自定义>/amane-data/token`）；Javinizer 如未自动生成 Token，可在容器终端执行 `javinizer token create` 获取。
3. 回到 LMM 插件中心展开「Amane 增强同步」「MetaTube 同步服务」和「Javinizer-Go 同步服务」，填入 `http://<NAS_IP>:18086/`、Amane Token、`http://<NAS_IP>:8080/`、`http://<NAS_IP>:8765/` 与 Javinizer Token，点 **「测试同步」** 并保存。

<details>
<summary>手动 Docker Compose YAML 参考模板（与软件默认生成内容一致，推荐项目名：<code>lmm-scraper</code>）</summary>

以下模板对应默认端口、未启用容器代理。如果你在插件中心填写了代理，请直接重新下载/复制模板，不要只手工加一行。

```yaml
name: lmm-scraper

services:
  amane:
    image: ghcr.io/sqzw-x/amane:latest
    container_name: lmm-amane
    restart: unless-stopped
    ports:
      - "18086:8000"
    environment:
      AMANE_DATA_DIR: /data
      AMANE_LOG_DIR: /data/logs
    volumes:
      - ./scraper-data/amane-data:/data

  metatube:
    image: ghcr.io/metatube-community/metatube-server:latest
    container_name: lmm-metatube
    restart: unless-stopped
    command: ["-dsn", "/config/metatube.db", "-db-auto-migrate"]
    ports:
      - "8080:8080"
    environment:
      PORT: "8080"
    volumes:
      - ./scraper-data/metatube-data:/config

  javinizer:
    image: ghcr.io/javinizer/javinizer-go:latest
    container_name: lmm-javinizer
    restart: unless-stopped
    ports:
      - "8765:8765"
    environment:
      JAVINIZER_HOME: /javinizer
      JAVINIZER_CONFIG: /javinizer/config.yaml
      JAVINIZER_DB: /javinizer/javinizer.db
      JAVINIZER_LOG_DIR: /javinizer/logs
      JAVINIZER_TEMP_DIR: /javinizer/temp
      JAVINIZER_SETUP_TRUSTED_CIDRS: "127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"
    volumes:
      - ./scraper-data/javinizer-data:/javinizer
```

> 如需手工添加容器代理，请同时补齐 `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY`、`http_proxy`、`https_proxy`、`NO_PROXY`、`no_proxy` 七个变量；`NO_PROXY` / `no_proxy` 建议包含 `localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal`。

</details>

---

### 4. FFmpeg 自动截图与 GIF

- **NAS Docker / 飞牛版**：镜像已内置 FFmpeg，开箱即用。
- **Windows 纯电脑单机版**：未配置时默认关闭（不影响扫描与刮削）。在 **「设置 → 插件中心 → FFmpeg 截图工具」** 直接点击 **「一键下载并配置 FFmpeg」**（自动按当前设置代理下载官方构建并启用）即可生成截图池、预览图和动态 GIF 封面。

---

## AI 智能助手（可选）

侧边栏 **「AI 智能助手」** 是可选增强模块，默认关闭。**不配置 API 时，扫描、刮削、整理、播放等全部本地功能照常使用，软件不会上传任何内容。**

### 1. 配置 OpenAI / Gemini 兼容 API

1. 打开侧边栏 **「AI 智能助手」**，点击 **「配置 AI 服务」**。
2. 填写 **Base URL**、**API Key** 与 **模型名称**；支持 OpenAI / Gemini 兼容接口、OpenAI 兼容中转站及本地网关，协议可选 **Chat Completions**（推荐）或 **Responses API**。
3. **「思考程度」** 可选智能按任务分级（推荐）、始终低 / 中 / 高推理，或不覆盖模型默认。点 **「测试连接」** 通过后，开启服务并保存。
4. 页面会显示**今日 / 累计 Token 用量、输入 / 输出 / 思考 Token、平均耗时 / 总耗时、缓存命中、失败次数与按功能分布**，可随时重置统计。

### 2. 能做什么

- **生僻番号两轮深度补全**：公开检索未补齐时进行第二轮 AI 深挖；对 1～2 位字母的短番号增加影视语境与电商页面拦截，避免把商品页误当影片资料。
- **纯中文翻译**：将外语标题与简介翻译为中文，原外语片名保留到「原片名」字段，不覆盖手工编辑。
- **AI 辅助缩短命名**：为过长片名生成更简洁的中文展示名，保存前仍可预览。
- **高置信度重复演员复核**：对规则查重拿不准的演员分组给出 AI 建议，确认后再合并。
- **演员简介 / 别名补全**：补全演员生平简介与别名，减少手工录入。
- **缺失资料补全**：问题中心的 AI 补全**默认勾选缺失项**；已有外文片名需要翻译时不会默认勾选，批量补全也会忽略历史遗留的空锁，不会覆盖非空手工锁。

> [!NOTE]
> 所有 AI 能力均为可选。只有在你配置 API 并主动发起对应任务时，软件才会把必要的文本或图片发送到你填写的 API 地址；超时、拒绝或解析失败会自动回退到原有本地 / 公开检索流程，不会覆盖手工编辑或锁定图片。

---

## 五、安全备份与卸载重装恢复说明（重要）

很多朋友会问：**“如果我要测试重装或迁移到新设备，只备份软件里的数据库够不够？”**

请先看清楚不同文件的存放位置与作用：

| 数据内容 | 存放位置 / 获取方式 | 是否包含在软件 `.zip` 备份里？ | 丢了有什么影响？ |
|---|---|---|---|
| **数据库 & 软件设置**<br>（影片记录、评分、收藏、标签、播放历史、插件/重命名配置） | 软件内「设置 → 数据与备份 → 创建备份」导出 `.zip`；<br>或位于 `data/LocalMediaManager.db` & `config/` | ✅ **包含** | 丢失全部媒体库、评分、收藏与分类记录 |
| **MediaStorage 图片资源**<br>（已下载海报、封面、演员头像、FFmpeg 截图、GIF） | 位于应用 `data/MediaStorage/`（或你在「设置 → 媒体资源」自定义的独立目录） | ❌ **不包含**（体积通常很大） | 只恢复 `.zip` 后片卡仍在，但封面图需要重新刮削或重新截图 |
| **NAS 20 年私有 CA 证书**<br>（Windows 桌面端信任的 NAS TLS 凭据） | 位于 NAS 应用数据外的 `tls/` 目录 | ❌ **不包含** | 重建 `tls/` 后，Windows 桌面端需重新下载安装一次新证书 |

### 100% 原样无损还原方法

- **飞牛 fnOS 卸载/迁移还原前**：
  1. 先在飞牛应用中心 **停用**「本地媒体管理器」（确保数据库缓存彻底写入磁盘）。
  2. 将 `data/`（含数据库和默认的 `MediaStorage`；如已改到独立目录则该独立目录不受卸载影响）与 `tls/` **整份复制到你自己的安全共享文件夹**。
  3. 还原时：先**停用**应用 → 把备份好的 `data/` 与 `tls/` 原样拷回覆盖（若新安装实例曾提前启动过一次，顺手删掉应用运行目录下的 `run/data-identity` 文件，让服务端自动认领恢复回来的原有数据身份）→ 授权回**和之前完全相同的顶层媒体目录** → **启动**应用。所有影片、评分、海报截图和桌面端信任证书都会 **100% 原样恢复**！
- **Windows 纯电脑版想零风险测试全新空库**：
  - 无需真卸载：先彻底退出软件 → 把 `%LOCALAPPDATA%\local.media.manager\数据` **改名**成 `数据_备份` → 打开软件就是全新的空环境；测完退出删掉临时新文件夹，再把 `数据_备份` 改回 `数据` 即可秒级恢复。
- *(注意：如果你在软件内使用了「上传备份 → 创建恢复计划」还原 `.zip`，重新启动一次本地媒体管理器才会完成替换。)*

---

## 六、常见问题速查（FAQ）

1. **飞牛安装 FPK 提示失败 / `No such image`？**
   > 请先去飞牛 **「Docker → 本地镜像」** 导入与该 FPK **版本号完全一致** 的 `localmediamanager-images-<版本>.tar`，确认 `server`、`remote-edge`、`gateway` 三个镜像都存在后再安装 FPK。
2. **飞牛授权媒体文件夹后还是看不到，要重启应用吗？**
   > **无需手动重启应用。** 在软件内点击 **「授权媒体目录」**，会打开飞牛官方 **「应用设置 → 可访问的文件」**；添加或勾选你的**顶层媒体根文件夹**并点击 **「保存」**，等待约 **10～15 秒**后回到软件点击 **「刷新目录」**（通常会自动检测到）。如果目录仍未出现，可再点一次「刷新目录」；不要通过停用/启动应用来解决。
3. **扫描完成后有影片没有海报或信息？**
   > 确认建库类型选的是 **「标准影片库」**（普通媒体库和文件夹媒体库按设计不联网刮削），同时确认 **「设置 → 媒体资源 → 扫描后自动同步」** 已打开，且「设置 → 插件中心」中对应数据源或代理已配置并测试通过。
4. **外网刮削超时、图片裂开？**
   > 先打开「设置 → 插件中心 → 外网刮削与更新代理」，点 **「自动检测网络」** 查看 4 步探测结果：若状态显示橙色 **「未检测到代理」**，请先在本机或 NAS 启动代理软件（Clash / v2rayN 等）后再测；若代理运行在局域网另一台设备上，请打开代理软件的 **「允许局域网连接」** 并在「备用代理地址」填写 `http://<局域网IP>:<HTTP端口>`（不支持 `socks5://`）。
5. **Windows 桌面端连接 NAS 报 SSL / 证书不信任？**
   > 按 [第二节](#二windows-桌面端连接-nas可选体验更爽) 下载 `lmm-local-ca.crt`，并务必装入 Windows 的 **「受信任的根证书颁发机构」**（装在「个人」或「当前用户自动选择」里可能会无效）。
6. **Amane / Javinizer 启动了，不知道 Token 在哪里找？**
   > 如果在 Windows 或飞牛 NAS 上使用软件内的**一键部署**，系统会自动读取并填入保存，完全不需要手动找 Token；如果是在通用 NAS 上手工用 Compose 启动，Amane Token 在项目目录下的 `scraper-data/amane-data/token` 文件中，Javinizer Token 可在容器终端执行 `javinizer token create` 获取。
