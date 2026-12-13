# Local Media Manager · 通用 NAS / Docker Compose 部署说明

本目录提供不依赖飞牛（fnOS）应用中心、适用于任意支持 Docker Compose 的 NAS / Linux 主机（**群晖 Container Manager、绿联、威联通、Unraid、飞牛 Docker** 等）的标准部署方案。

> [!TIP]
> 如果你使用的是 **飞牛 fnOS**，优先推荐使用官方 FPK 安装包，可直接在应用内一键授权目录和一键部署刮削器；通用用户流程与常见问题详见 [📖 安装与使用完整指南（网页版）](https://xiaoxuan19911030-commits.github.io/LocalMediaManager/guide.html)（或 [Markdown 版](../../docs/USER_GUIDE.md)）。

---

## 1. 目录规划建议

先在 NAS 上创建持久化目录并确认你的媒体目录路径，例如：

- **数据目录**：`/volume1/docker/lmm/data`（保存数据库、配置、默认海报与截图）
- **证书目录**：`/volume1/docker/lmm/tls`（保存 Remote Edge 20 年局域网 HTTPS 证书）
- **媒体目录**：`/volume1/movies`（可同时挂载多个，容器内统一放到 `/media-roots/<名称>` 下）

---

## 2. 修改并启动 `docker-compose.yml`

将 [deploy/docker/docker-compose.yml](docker-compose.yml) 复制到你的 NAS 上（或配合 `.env` 变量），按需修改挂载路径：

```yaml
volumes:
  - /volume1/docker/lmm/data:/data
  - /volume1/docker/lmm/tls:/certs
  - /volume1/movies:/media-roots/movies
  - /volume2/videos:/media-roots/videos
```

然后启动：

```bash
docker compose up -d
```

- 容器启动时会自动识别 `/media-roots/` 下的所有一级目录。
- 打开软件内的 **「媒体库 → 新建媒体库 → 选择文件夹」** 即可直接浏览 `/media-roots/movies`、`/media-roots/videos` 等目录。
- 容器镜像已内置 Debian/glibc + FFmpeg，开箱即用。

---

## 3. 访问与桌面端连接方式

1. **Web 浏览器**：打开 `http://<NAS_IP>:8088`（端口可用环境变量 `LMM_WEB_PORT` 修改）。网页版与 Windows 单机模式**无需安装证书**。
2. **Windows 桌面端连接 NAS**（仅此方式需要信任一次证书，每台 NAS 都会独立自动生成 20 年私有根证书，无需手工签发也不共用私钥）：
   - 打开桌面端 **「设置 → 数据服务器」**，选择 `Docker / NAS Server`，填写 `https://<NAS_IP>:47931`；
   - **首次连接**：点击旁边的 **「下载 NAS 证书」**（或浏览器打开 `https://<NAS_IP>:47931/ca.crt` 放行首次提示），下载 `lmm-local-ca.crt`；
   - 在 Windows 上双击 `lmm-local-ca.crt` → **安装证书** → **将所有的证书都放入下列存储** → 选择 **受信任的根证书颁发机构** → 完成；
   - 回到桌面端点击 **「测试连接」** 并保存即可（装一次 20 年有效，后续升级或更换局域网 IP 均无需重装）。
   - > 建议通过浏览器访问 `/ca.crt` 下载，而不是直接从 `tls` 文件夹拷出——首次访问 `/ca.crt` 时服务端会自动把你 NAS 当前的局域网 IP 签入服务器证书。

> [!WARNING]
> Remote Edge 已内置 `LAN_ONLY` 访问控制，仅允许来自局域网/私网的请求，请勿直接将其端口映射到公网。

---

## 4. 可选：独立部署 Amane + MetaTube + Javinizer-Go 刮削器

1. 启动 LMM 后打开 **「设置 → 插件中心」**，点击 **「下载 docker-compose.yml」**（或 **「一键复制 Compose 模板」**）。
2. 在 NAS Docker Compose 新建独立项目 **`lmm-scraper`**（与 LMM 主项目分离）并启动。默认端口：**Amane `18086`、MetaTube `8080`、Javinizer-Go `8765`**。
3. 等待几秒后查看 `<项目路径>/scraper-data/amane-data/token` 获取 Amane Token；Javinizer 如未自动生成 Token，可在容器终端执行 `javinizer token create` 获取。回到插件中心填入 Amane / MetaTube / Javinizer-Go 地址与 Token 并保存。

---

## 5. 镜像版本、离线导入与源码构建

- **默认拉取**：直接执行 `docker compose up -d`，会从 GHCR 拉取同一版本标签的三个镜像：**`localmediamanager-server`、`localmediamanager-web`、`localmediamanager-remote-edge`**。版本由 `LMM_VERSION` 控制，默认 `3.5.6`；如需固定版本，可在 `.env` 中设置 `LMM_VERSION=3.5.6`。
- **升级**：先备份 `data/` 与 `tls/`，再执行 `docker compose pull` 和 `docker compose up -d`。
- **离线环境（或无法拉取 GHCR 时）**：发行版附带的 `localmediamanager-images-<版本>.tar` 主要面向飞牛 fnOS FPK，**仅包含 `server`、`gateway`、`remote-edge` 三个镜像，不包含 `localmediamanager-web`**。通用 NAS 离线部署时，可先用 `docker-compose.build.yml` 构建 web 镜像，或单独导入/拉取 `localmediamanager-web` 后再启动。
- **从源码本地构建**：
  1. 构建前端：`pnpm build:web`
  2. 构建 FFmpeg 基础运行层：`pwsh -NoProfile -File tools\build-lmm-runtime.ps1`
  3. 使用构建覆盖文件启动：`docker compose -f deploy/docker/docker-compose.yml -f deploy/docker/docker-compose.build.yml up -d --build`
