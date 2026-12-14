#!/usr/bin/python3
"""Isolated on-demand NAS scraper deploy controller (lmm-scraper).

Strictly separated from the core `localmediamanager` Compose project and only
runs when explicitly requested by the user from Settings UI via a bounded JSON
action file under `${TRIM_PKGVAR}/run/scraper-deploy-request.json`.
"""
import contextlib
import fcntl
import json
import os
import pathlib
import pwd
import re
import secrets
import socket
import stat
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

PROJECT = 'localmediamanager'
SCRAPER_PROJECT = 'lmm-scraper'
AMANE_CONTAINER = 'lmm-amane'
METATUBE_CONTAINER = 'lmm-metatube'
JAVINIZER_CONTAINER = 'lmm-javinizer'
AMANE_IMAGE = 'ghcr.io/sqzw-x/amane:latest'
METATUBE_IMAGE = 'ghcr.io/metatube-community/metatube-server:latest'
JAVINIZER_IMAGE = 'ghcr.io/javinizer/javinizer-go:latest'
SCRAPER_IMAGES = (AMANE_IMAGE, METATUBE_IMAGE, JAVINIZER_IMAGE)
GHCR_CN_MIRRORS = ('ghcr.nju.edu.cn', 'ghcr.m.daocloud.io')
DEFAULT_AMANE_PORT = 18086
DEFAULT_METATUBE_PORT = 8080
DEFAULT_JAVINIZER_PORT = 8765
DEFAULT_CONTAINER_RELAY_PROXY_URL = 'http://host.docker.internal:47839'
RESERVED_LMM_CORE_PORTS = frozenset({47831, 47839, 47931})
DEFAULT_JAVINIZER_TRUSTED_CIDRS = '127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,::1/128,fc00::/7,fe80::/10'
ALLOWED_ACTIONS = {'deploy', 'start', 'stop', 'restart', 'pull', 'remove', 'status'}
REQUEST_ID_RE = re.compile(r'^[0-9A-Za-z_-]{1,64}$')
PROXY_FORBIDDEN_CHARS_RE = re.compile(r'[\s"\'`$|&;<>\\\x00-\x1f\x7f]')
PORT_MAPPING_RE = re.compile(r'^\s*-\s*"?(?:\d+\.\d+\.\d+\.\d+:)?(\d+):(8000|8080|8765)"?\s*$')
DOCKER = '/usr/bin/docker'
SCRIPT = pathlib.Path(__file__).resolve()


class ScraperError(Exception):
    pass


def safe_text(value):
    text = str(value or '')
    text = re.sub(r'(?i)(authorization:\s*bearer\s+)\S+', r'\1<redacted>', text)
    text = re.sub(r'(?i)(javinizer_session=)[^;\s]+', r'\1<redacted>', text)
    return re.sub(r'(?i)(token|password|secret|authorization)[^=:\n]*[=:][^\s\n]+', r'\1=<redacted>', text)


SERVICE_CONTAINERS = (
    ('amane', AMANE_CONTAINER),
    ('metatube', METATUBE_CONTAINER),
    ('javinizer', JAVINIZER_CONTAINER),
)


def service_log_path(run_dir, service):
    return os.path.join(run_dir, f'scraper-{service}-logs.txt')


def refresh_live_service_log(run_dir, service, container):
    """Refresh the log file used by the Server's "view recent logs" action.

    The Server container has no Docker socket, so the privileged fnOS helper is
    the only process that can read `docker logs`. Refresh on status polling so
    the existing read-only API endpoint always returns current container output.
    """
    exists, _running, status = inspect_container(container)
    if not exists:
        return
    try:
        logs_res = run_docker(['logs', '--tail', '150', container], timeout=20)
        logs_text = safe_text(((logs_res.stdout or '') + (logs_res.stderr or '')).strip())
    except (OSError, subprocess.TimeoutExpired) as exc:
        logs_text = f'docker logs failed: {safe_text(exc)}'
    content = (
        f'service={service}\ncontainer={container}\n'
        f'state={safe_text(status)}\nreason=live-status\n'
        f'capturedAt={int(time.time())}\n'
        f'--- docker logs --tail 50 ---\n{logs_text}\n'
    )
    try:
        os.makedirs(run_dir, mode=0o700, exist_ok=True)
        _atomic_write(service_log_path(run_dir, service), content, mode=0o600)
    except OSError:
        pass


def capture_service_diagnostics(run_dir, service, container, reason=''):
    """Capture inspect + last 50 log lines, with secrets redacted, into run/."""
    try:
        inspect_res = run_docker(['inspect', '-f', '{{json .State}}', container], timeout=15)
        inspect_text = safe_text((inspect_res.stdout or '').strip() or (inspect_res.stderr or '').strip())
    except (OSError, subprocess.TimeoutExpired) as exc:
        inspect_text = f'docker inspect failed: {safe_text(exc)}'
    try:
        logs_res = run_docker(['logs', '--tail', '150', container], timeout=20)
        logs_text = safe_text(((logs_res.stdout or '') + (logs_res.stderr or '')).strip())
    except (OSError, subprocess.TimeoutExpired) as exc:
        logs_text = f'docker logs failed: {safe_text(exc)}'
    content = (
        f'service={service}\ncontainer={container}\n'
        f'reason={safe_text(reason)}\n'
        f'--- docker inspect .State ---\n{inspect_text}\n'
        f'--- docker logs --tail 150 ---\n{logs_text}\n'
    )
    try:
        os.makedirs(run_dir, mode=0o700, exist_ok=True)
        _atomic_write(service_log_path(run_dir, service), content, mode=0o600)
    except OSError:
        pass
    return content


def clear_service_diagnostics(run_dir):
    for service, _container in SERVICE_CONTAINERS:
        try:
            os.unlink(service_log_path(run_dir, service))
        except OSError:
            pass


def read_service_diagnostics(run_dir, service):
    try:
        return pathlib.Path(service_log_path(run_dir, service)).read_text(encoding='utf-8')
    except (FileNotFoundError, OSError):
        return ''


def wait_container_http_ready(run_dir, service, container, url, timeout):
    deadline = time.monotonic() + float(timeout)
    restart_streak = 0
    stopped_streak = 0
    while time.monotonic() < deadline:
        exists, running, status = inspect_container(container)
        if not running:
            stopped_streak += 1
            if stopped_streak >= 3:
                capture_service_diagnostics(run_dir, service, container, f'container not running: {status}')
                return False
            time.sleep(0.5)
            continue
        stopped_streak = 0
        if status.lower() == 'restarting':
            restart_streak += 1
            if restart_streak >= 3:
                capture_service_diagnostics(run_dir, service, container, 'container is restarting')
                return False
        else:
            restart_streak = 0
        if wait_http_ready(url, min(time.monotonic() + 1.5, deadline)):
            return True
        time.sleep(0.5)
    capture_service_diagnostics(run_dir, service, container, 'http readiness timeout')
    return False


def validate_port(value, default):
    if value is None or value == '':
        return default
    if isinstance(value, bool):
        raise ScraperError('端口格式无效')
    try:
        port = int(value)
    except (TypeError, ValueError):
        raise ScraperError('端口必须是整数')
    if port < 1024 or port > 65535:
        raise ScraperError('端口必须在 1024 到 65535 之间')
    return port


def validate_proxy_url(raw):
    text = str(raw or '').strip()
    if not text:
        return ''
    if PROXY_FORBIDDEN_CHARS_RE.search(text):
        raise ScraperError('代理地址包含非法空白或特殊字符')
    parsed = urllib.parse.urlsplit(text)
    scheme = parsed.scheme.lower()
    if scheme not in ('http', 'https'):
        raise ScraperError('代理地址仅支持 http:// 或 https://（不支持 socks5://）')
    if not parsed.hostname:
        raise ScraperError('代理地址缺少有效主机名')
    return text


def validate_request(payload):
    if not isinstance(payload, dict):
        raise ScraperError('请求格式无效')
    action = str(payload.get('action') or '').strip().lower()
    if action not in ALLOWED_ACTIONS:
        raise ScraperError('不支持的操作类型')
    request_id = str(payload.get('requestId') or '').strip()
    if not request_id:
        request_id = uuid.uuid4().hex
    elif not REQUEST_ID_RE.match(request_id):
        raise ScraperError('请求编号格式无效')
    amane_port = validate_port(payload.get('amanePort'), DEFAULT_AMANE_PORT)
    meta_tube_port = validate_port(payload.get('metaTubePort'), DEFAULT_METATUBE_PORT)
    javinizer_port = validate_port(payload.get('javinizerPort'), DEFAULT_JAVINIZER_PORT)
    if len({amane_port, meta_tube_port, javinizer_port}) != 3:
        raise ScraperError('Amane、MetaTube 与 Javinizer 不能使用相同端口')
    proxy_url = validate_proxy_url(payload.get('proxyUrl'))
    return {
        'action': action,
        'requestId': request_id,
        'amanePort': amane_port,
        'metaTubePort': meta_tube_port,
        'javinizerPort': javinizer_port,
        'proxyUrl': proxy_url,
    }


def build_javinizer_allowed_origins(javinizer_port=DEFAULT_JAVINIZER_PORT, host_lan_ip=''):
    port = int(javinizer_port)
    origins = [
        f'http://localhost:{port}',
        f'http://127.0.0.1:{port}',
        f'http://host.docker.internal:{port}',
        'http://localhost:8765',
        'http://127.0.0.1:8765',
    ]
    lan = str(host_lan_ip or '').strip()
    if lan:
        origins.append(f'http://{lan}:{port}')
    deduped = []
    for item in origins:
        if item not in deduped:
            deduped.append(item)
    return ','.join(deduped)


def render_scraper_compose(
    amane_port=DEFAULT_AMANE_PORT,
    meta_tube_port=DEFAULT_METATUBE_PORT,
    javinizer_port=DEFAULT_JAVINIZER_PORT,
    host_lan_ip='',
):
    allowed_origins = build_javinizer_allowed_origins(javinizer_port, host_lan_ip)
    return (
        f'name: {SCRAPER_PROJECT}\n\n'
        'services:\n'
        '  amane:\n'
        f'    image: {AMANE_IMAGE}\n'
        f'    container_name: {AMANE_CONTAINER}\n'
        '    restart: unless-stopped\n'
        '    labels:\n'
        '      lmm.managed: "true"\n'
        '    ports:\n'
        f'      - "{int(amane_port)}:8000"\n'
        '    environment:\n'
        '      AMANE_DATA_DIR: /data\n'
        '      AMANE_LOG_DIR: /data/logs\n'
        '      HTTP_PROXY: ${SCRAPER_PROXY:-}\n'
        '      HTTPS_PROXY: ${SCRAPER_PROXY:-}\n'
        '      ALL_PROXY: ${SCRAPER_PROXY:-}\n'
        '      http_proxy: ${SCRAPER_PROXY:-}\n'
        '      https_proxy: ${SCRAPER_PROXY:-}\n'
        '      NO_PROXY: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      no_proxy: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      TZ: Asia/Shanghai\n'
        '    extra_hosts:\n'
        '      - "host.docker.internal:host-gateway"\n'
        '    volumes:\n'
        '      - "./amane-data:/data"\n'
        '    healthcheck:\n'
        "      test: [\"CMD\", \"python\", \"-c\", \"import urllib.request; urllib.request.urlopen('http://127.0.0.1:8000/api/health', timeout=3)\"]\n"
        '      interval: 15s\n'
        '      timeout: 5s\n'
        '      retries: 6\n'
        '      start_period: 20s\n\n'
        '  metatube:\n'
        f'    image: {METATUBE_IMAGE}\n'
        f'    container_name: {METATUBE_CONTAINER}\n'
        '    restart: unless-stopped\n'
        '    labels:\n'
        '      lmm.managed: "true"\n'
        '    command: ["-dsn", "/config/metatube.db", "-db-auto-migrate"]\n'
        '    ports:\n'
        f'      - "{int(meta_tube_port)}:8080"\n'
        '    environment:\n'
        '      PORT: "8080"\n'
        '      HTTP_PROXY: ${SCRAPER_PROXY:-}\n'
        '      HTTPS_PROXY: ${SCRAPER_PROXY:-}\n'
        '      ALL_PROXY: ${SCRAPER_PROXY:-}\n'
        '      http_proxy: ${SCRAPER_PROXY:-}\n'
        '      https_proxy: ${SCRAPER_PROXY:-}\n'
        '      NO_PROXY: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      no_proxy: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      TZ: Asia/Shanghai\n'
        '    extra_hosts:\n'
        '      - "host.docker.internal:host-gateway"\n'
        '    volumes:\n'
        '      - "./metatube-data:/config"\n'
        '    healthcheck:\n'
        '      test: ["CMD-SHELL", "wget -qO- http://127.0.0.1:8080/ >/dev/null || exit 1"]\n'
        '      interval: 15s\n'
        '      timeout: 5s\n'
        '      retries: 6\n'
        '      start_period: 20s\n\n'
        '  javinizer:\n'
        f'    image: {JAVINIZER_IMAGE}\n'
        f'    container_name: {JAVINIZER_CONTAINER}\n'
        '    restart: unless-stopped\n'
        '    labels:\n'
        '      lmm.managed: "true"\n'
        '    ports:\n'
        f'      - "{int(javinizer_port)}:8765"\n'
        '    environment:\n'
        '      JAVINIZER_HOME: /javinizer\n'
        '      JAVINIZER_CONFIG: /javinizer/config.yaml\n'
        '      JAVINIZER_DB: /javinizer/javinizer.db\n'
        '      JAVINIZER_LOG_DIR: /javinizer/logs\n'
        '      JAVINIZER_TEMP_DIR: /javinizer/temp\n'
        f'      JAVINIZER_SETUP_TRUSTED_CIDRS: "{DEFAULT_JAVINIZER_TRUSTED_CIDRS}"\n'
        f'      JAVINIZER_INIT_ALLOWED_ORIGINS: "{allowed_origins}"\n'
        '      HTTP_PROXY: ${SCRAPER_PROXY:-}\n'
        '      HTTPS_PROXY: ${SCRAPER_PROXY:-}\n'
        '      ALL_PROXY: ${SCRAPER_PROXY:-}\n'
        '      http_proxy: ${SCRAPER_PROXY:-}\n'
        '      https_proxy: ${SCRAPER_PROXY:-}\n'
        '      NO_PROXY: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      no_proxy: localhost,127.0.0.1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,host.docker.internal\n'
        '      TZ: Asia/Shanghai\n'
        '    extra_hosts:\n'
        '      - "host.docker.internal:host-gateway"\n'
        '    volumes:\n'
        '      - "./javinizer-data:/javinizer"\n'
        '    healthcheck:\n'
        '      test: ["CMD-SHELL", "wget -qO- http://127.0.0.1:8765/health >/dev/null || exit 1"]\n'
        '      interval: 15s\n'
        '      timeout: 5s\n'
        '      retries: 10\n'
        '      start_period: 60s\n'
    )


def render_scraper_env(proxy_url=''):
    validated = validate_proxy_url(proxy_url)
    return f'SCRAPER_PROXY={validated}\n'


def read_configured_proxy(env_path):
    try:
        text = pathlib.Path(env_path).read_text(encoding='utf-8')
    except (FileNotFoundError, OSError):
        return ''
    for line in text.splitlines():
        trimmed = line.strip()
        if trimmed.startswith('SCRAPER_PROXY='):
            return trimmed.split('=', 1)[1].strip().strip('"').strip("'")
    return ''


def read_ports_from_compose(compose_path):
    amane_port = DEFAULT_AMANE_PORT
    meta_tube_port = DEFAULT_METATUBE_PORT
    javinizer_port = DEFAULT_JAVINIZER_PORT
    try:
        text = pathlib.Path(compose_path).read_text(encoding='utf-8')
    except (FileNotFoundError, OSError):
        return amane_port, meta_tube_port, javinizer_port
    for line in text.splitlines():
        match = PORT_MAPPING_RE.match(line)
        if not match:
            continue
        host_port = int(match.group(1))
        target_port = match.group(2)
        if target_port == '8000':
            amane_port = host_port
        elif target_port == '8080':
            meta_tube_port = host_port
        elif target_port == '8765':
            javinizer_port = host_port
    return amane_port, meta_tube_port, javinizer_port


def read_container_mapped_port(container, internal_port):
    """Return host TCP port currently published by a managed container, or None."""
    try:
        res = run_docker(['port', container, f'{int(internal_port)}/tcp'], timeout=10)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if res.returncode != 0:
        return None
    for line in (res.stdout or '').splitlines():
        text = line.strip()
        if not text:
            continue
        match = re.search(r':(\d+)$', text)
        if match:
            port = int(match.group(1))
            if 1024 <= port <= 65535:
                return port
    return None


def is_host_port_occupied(port):
    """Check whether another process is actively listening on host TCP port."""
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        if os.name == 'posix':
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind(('0.0.0.0', int(port)))
        return False
    except OSError:
        return True
    finally:
        sock.close()


def resolve_available_scraper_ports(amane_port, meta_tube_port, javinizer_port):
    """Auto-shift any requested scraper host port occupied by non-managed services."""
    owned_ports = set()
    for container, internal_port in (
        (AMANE_CONTAINER, 8000),
        (METATUBE_CONTAINER, 8080),
        (JAVINIZER_CONTAINER, 8765),
    ):
        mapped = read_container_mapped_port(container, internal_port)
        if mapped is not None:
            owned_ports.add(mapped)

    assigned = set()
    switches = []
    resolved = []

    def can_use(port):
        if port < 1024 or port > 65535:
            return False
        if port in assigned or port in RESERVED_LMM_CORE_PORTS:
            return False
        if port in owned_ports:
            return True
        return not is_host_port_occupied(port)

    for label, requested in (
        ('Amane', int(amane_port)),
        ('MetaTube', int(meta_tube_port)),
        ('Javinizer', int(javinizer_port)),
    ):
        if can_use(requested):
            chosen = requested
        else:
            chosen = None
            for offset in range(1, 61):
                candidate = requested + offset
                if can_use(candidate):
                    chosen = candidate
                    switches.append(f'{label} {requested}→{chosen}')
                    break
            if chosen is None:
                upper = min(65535, requested + 60)
                raise ScraperError(
                    f'{label} 端口 {requested} 已被宿主机其他服务占用，且附近端口（{requested + 1}～{upper}）均不可用，'
                    '请在插件中心手动修改同步容器端口后重试。'
                )
        assigned.add(chosen)
        resolved.append(chosen)

    return resolved[0], resolved[1], resolved[2], switches


def trusted_file(path):
    target = pathlib.Path(path)
    try:
        package_uid = pwd.getpwnam(PROJECT).pw_uid
    except KeyError:
        package_uid = None
    for item in (target, *target.parents):
        info = item.lstat()
        owner_allowed = info.st_uid == 0 or (package_uid is not None and info.st_uid == package_uid)
        if stat.S_ISLNK(info.st_mode) or not owner_allowed or info.st_mode & 0o022:
            raise ScraperError('受保护脚本权限校验未通过')
    if not target.is_file():
        raise ScraperError('缺少控制器脚本文件')


def rewrite_ghcr_mirror(image: str, mirror_host: str) -> str | None:
    trimmed = (image or '').strip()
    if not trimmed.startswith('ghcr.io/'):
        return None
    suffix = trimmed[len('ghcr.io/'):]
    host = (mirror_host or '').strip().rstrip('/')
    if not suffix or not host:
        return None
    return f'{host}/{suffix}'


def pull_image_with_mirror_fallback(image: str, stack_dir: str, report_progress=None) -> str:
    official_res = run_docker(['pull', image], cwd=stack_dir, timeout=600)
    if official_res.returncode == 0:
        return 'ghcr.io'
    for mirror in GHCR_CN_MIRRORS:
        mirror_ref = rewrite_ghcr_mirror(image, mirror)
        if not mirror_ref:
            continue
        if report_progress is not None:
            report_progress('pulling-images', f'直连 ghcr.io 失败，正在尝试国内镜像 {mirror} 拉取 {image}…')
        mirror_res = run_docker(['pull', mirror_ref], cwd=stack_dir, timeout=600)
        if mirror_res.returncode != 0:
            continue
        tag_res = run_docker(['tag', mirror_ref, image], cwd=stack_dir, timeout=30)
        if tag_res.returncode != 0:
            raise ScraperError(format_docker_failure(f'镜像重命名 tag 失败（{image}）', tag_res))
        run_docker(['rmi', mirror_ref], cwd=stack_dir, timeout=30)
        return mirror
    raise ScraperError(format_docker_failure(
        f'拉取同步镜像失败（已尝试 ghcr.io 及国内镜像 {" / ".join(GHCR_CN_MIRRORS)}）',
        official_res,
    ))


def _atomic_write(path, content, mode=0o644):
    parent = os.path.dirname(path)
    os.makedirs(parent, mode=0o755, exist_ok=True)
    tmp = f'{path}.tmp-{uuid.uuid4().hex}'
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, mode)
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp, path)
    finally:
        try:
            os.unlink(tmp)
        except FileNotFoundError:
            pass


def read_compose_info(compose_path):
    try:
        text = pathlib.Path(compose_path).read_text(encoding='utf-8')
    except (FileNotFoundError, OSError):
        return set(), False
    services = set()
    in_services = False
    for line in text.splitlines():
        stripped = line.strip()
        if not stripped or stripped.startswith('#'):
            continue
        if line == 'services:':
            in_services = True
            continue
        if in_services:
            if not line.startswith(' '):
                in_services = False
                continue
            match = re.match(r'^  ([A-Za-z0-9_-]+):\s*(?:#.*)?$', line)
            if match:
                services.add(match.group(1).lower())
    return services, (
        'JAVINIZER_SETUP_TRUSTED_CIDRS' in text
        and 'JAVINIZER_INIT_ALLOWED_ORIGINS' in text
        and 'no_proxy:' in text
    )


def _sync_named_token_file(run_dir, handoff_name, token_path):
    handoff_path = os.path.join(run_dir, handoff_name)
    try:
        raw = pathlib.Path(token_path).read_text(encoding='utf-8').strip()
    except (FileNotFoundError, OSError):
        raw = ''
    if raw:
        _atomic_write(handoff_path, raw + '\n', mode=0o600)
        return True
    try:
        os.unlink(handoff_path)
    except FileNotFoundError:
        pass
    except OSError:
        pass
    return False


def _sync_token_file(run_dir, token_path):
    return _sync_named_token_file(run_dir, 'scraper-amane-token', token_path)


def _usable_ipv4(candidate):
    if not candidate or ':' in candidate:
        return False
    parts = candidate.split('.')
    if len(parts) != 4:
        return False
    try:
        octets = [int(p) for p in parts]
    except ValueError:
        return False
    if any(o < 0 or o > 255 for o in octets):
        return False
    a, b, _, _ = octets
    if a == 0 or a == 127:
        return False
    if a == 169 and b == 254:
        return False
    # Reject Clash/proxy fake-ip TUN ranges (198.18.0.0/15) and CGNAT (100.64.0.0/10)
    if a == 198 and b in (18, 19):
        return False
    if a == 100 and 64 <= b <= 127:
        return False
    # Reject default docker0 bridge (172.17.0.0/16) and standard Docker bridge subnets
    if a == 172 and b == 17:
        return False
    return True


def _lan_priority(ip):
    if ip.startswith('192.168.'):
        return 0
    if ip.startswith('10.'):
        return 1
    if ip.startswith('172.'):
        return 2
    return 3


def detect_host_lan_ip():
    candidates = []
    for target in (('192.0.2.1', 80), ('10.255.255.255', 1)):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.settimeout(0.5)
            sock.connect(target)
            ip = sock.getsockname()[0]
            if _usable_ipv4(ip) and ip not in candidates:
                candidates.append(ip)
        except OSError:
            pass
        finally:
            sock.close()
    try:
        out = subprocess.run(['hostname', '-I'], capture_output=True, text=True, timeout=3)
        if out.returncode == 0:
            for item in out.stdout.split():
                ip = item.strip()
                if _usable_ipv4(ip) and ip not in candidates:
                    candidates.append(ip)
    except (OSError, subprocess.TimeoutExpired):
        pass
    if not candidates:
        return ''
    candidates.sort(key=_lan_priority)
    return candidates[0]


def run_docker(args, cwd=None, timeout=30):
    env = {k: v for k, v in os.environ.items() if k in {'PATH', 'DOCKER_HOST', 'HOME'}}
    env.setdefault('PATH', '/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin')
    return subprocess.run(
        [DOCKER, *args],
        cwd=cwd,
        env=env,
        capture_output=True,
        text=True,
        timeout=timeout,
    )


def format_docker_failure(prefix, result):
    raw = (result.stderr or '').strip() or (result.stdout or '').strip()
    cleaned = safe_text(raw)
    lower = cleaned.lower()
    if 'is already in use by container' in lower or 'conflict. the container name' in lower:
        return f'{prefix}：宿主机已存在同名容器（lmm-amane、lmm-metatube 或 lmm-javinizer），请先在飞牛 Docker 删除旧的手动同名容器后再试。'
    if 'address already in use' in lower or 'port is already allocated' in lower:
        return f'{prefix}：目标端口已被其他容器或服务占用，请更换 Amane、MetaTube 或 Javinizer 端口后重试。'
    if 'no such image' in lower or 'manifest unknown' in lower or 'pull access denied' in lower or 'repository does not exist' in lower:
        return f'{prefix}：缺少刮削服务 Docker 镜像（如 ghcr.io/javinizer/javinizer-go:latest），请点击「更新镜像」在线拉取，或在飞牛 Docker「本地镜像」导入后重试。'
    if 'timeout' in lower or 'i/o timeout' in lower or 'tls' in lower or 'connection refused' in lower:
        return f'{prefix}：连接 ghcr.io 拉取镜像超时，请检查 NAS 网络或在飞牛 Docker「本地镜像」导入刮削镜像后重试。'
    clipped = cleaned[:320]
    if not clipped:
        return f'{prefix}（退出码 {result.returncode}）'
    return f'{prefix}：{clipped}'


def wait_http_ready(url, deadline):
    """Poll a local loopback HTTP endpoint until listening (any HTTP status < 500)."""
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    while time.monotonic() < deadline:
        try:
            with opener.open(url, timeout=2.0) as resp:
                if resp.status < 500:
                    return True
        except urllib.error.HTTPError as err:
            if err.code < 500:
                return True
        except Exception:
            pass
        time.sleep(0.5)
    return False


def inspect_image_exists(image_name):
    try:
        res = run_docker(['image', 'inspect', image_name], timeout=8)
        return res.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


def _http_json_request(method, url, payload=None, headers=None, timeout=6.0):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    body = None if payload is None else json.dumps(payload).encode('utf-8')
    req_headers = {'Accept': 'application/json'}
    if body is not None:
        req_headers['Content-Type'] = 'application/json'
    if headers:
        req_headers.update(headers)
    req = urllib.request.Request(url, data=body, headers=req_headers, method=method)
    try:
        with opener.open(req, timeout=timeout) as resp:
            raw = resp.read().decode('utf-8', errors='replace')
            parsed = json.loads(raw) if raw.strip() else {}
            return resp.status, resp.headers, parsed if isinstance(parsed, dict) else {}
    except urllib.error.HTTPError as err:
        raw = ''
        try:
            raw = err.read().decode('utf-8', errors='replace')
        except Exception:
            pass
        try:
            parsed = json.loads(raw) if raw.strip() else {}
        except Exception:
            parsed = {}
        return err.code, err.headers, parsed if isinstance(parsed, dict) else {}


def _extract_session_id(headers, body_dict):
    sid = str(body_dict.get('session_id') or body_dict.get('sessionId') or '').strip()
    if sid:
        return sid
    if headers is not None:
        for cookie_hdr in headers.get_all('Set-Cookie') or []:
            match = re.search(r'javinizer_session=([^;\s]+)', cookie_hdr)
            if match:
                return match.group(1).strip()
    return ''


def _verify_javinizer_token(jav_port, candidate):
    tok = (candidate or '').strip()
    if not tok or any(ch.isspace() for ch in tok):
        return False
    try:
        status, _, _ = _http_json_request(
            'GET',
            f'http://127.0.0.1:{int(jav_port)}/api/v1/movies?limit=1',
            headers={'Authorization': f'Bearer {tok}'},
            timeout=5.0,
        )
        return 200 <= status < 300
    except Exception:
        return False


def _create_token_via_session(jav_port, session_id):
    if not session_id:
        return ''
    try:
        status, _, data = _http_json_request(
            'POST',
            f'http://127.0.0.1:{int(jav_port)}/api/v1/tokens',
            payload={'name': 'lmm-auto'},
            headers={
                'Origin': f'http://127.0.0.1:{int(jav_port)}',
                'X-Session-ID': session_id,
                'Cookie': f'javinizer_session={session_id}',
            },
            timeout=8.0,
        )
        if 200 <= status < 300:
            tok = str(data.get('token') or '').strip()
            if len(tok) >= 12 and not any(ch.isspace() for ch in tok):
                return tok
    except Exception:
        pass
    return ''


def _create_token_via_cli(db_path):
    args = ['exec']
    try:
        if db_path and os.path.exists(db_path):
            st = os.stat(db_path)
            args.extend(['-u', f'{st.st_uid}:{st.st_gid}'])
    except OSError:
        pass
    args.extend([JAVINIZER_CONTAINER, 'javinizer', 'token', 'create', '--name', 'lmm-auto', '--json'])
    try:
        res = run_docker(args, timeout=20)
    except (OSError, subprocess.TimeoutExpired):
        return ''
    if res.returncode != 0:
        return ''
    raw = (res.stdout or '').strip()
    if not raw:
        return ''
    try:
        parsed = json.loads(raw)
        if isinstance(parsed, dict):
            tok = str(parsed.get('token') or '').strip()
            if len(tok) >= 12 and not any(ch.isspace() for ch in tok):
                return tok
    except Exception:
        pass
    return ''


def _read_saved_creds(creds_path):
    try:
        lines = pathlib.Path(creds_path).read_text(encoding='utf-8').splitlines()
    except (FileNotFoundError, OSError):
        return '', ''
    username = ''
    password = ''
    for line in lines:
        if line.startswith('username='):
            username = line.split('=', 1)[1].strip()
        elif line.startswith('password='):
            password = line.split('=', 1)[1].strip()
    return username, password


def ensure_javinizer_auth_and_token(run_dir, stack_dir, jav_port):
    jav_dir = os.path.join(stack_dir, 'javinizer-data')
    token_path = os.path.join(jav_dir, 'lmm-api-token')
    creds_path = os.path.join(jav_dir, 'lmm-admin-credentials.txt')
    db_path = os.path.join(jav_dir, 'javinizer.db')
    cred_json_path = os.path.join(jav_dir, 'auth.credentials.json')

    existing_token_ok = _sync_named_token_file(run_dir, 'scraper-javinizer-token', token_path)
    initialized = os.path.isfile(cred_json_path)

    base = f'http://127.0.0.1:{int(jav_port)}'
    session_id = ''
    last_error = ''
    auth_status_ok = False
    for attempt in range(6):
        try:
            status, _, auth_data = _http_json_request('GET', f'{base}/api/v1/auth/status', timeout=5.0)
            if status == 200 and 'initialized' in auth_data:
                initialized = bool(auth_data.get('initialized'))
                auth_status_ok = True
                break
            last_error = f'/api/v1/auth/status returned HTTP {status}'
            if status in (0, 502, 503, 504) and attempt < 5:
                time.sleep(1.5)
                continue
            break
        except Exception as exc:
            last_error = f'/api/v1/auth/status error: {safe_text(exc)}'
            if attempt < 5:
                time.sleep(1.5)
                continue
            break
    if not auth_status_ok:
        capture_service_diagnostics(run_dir, 'javinizer', JAVINIZER_CONTAINER, last_error or 'auth status unavailable')
        return initialized or existing_token_ok, existing_token_ok

    if not initialized:
        password = f'Lmm9!{secrets.token_urlsafe(18)}'
        try:
            setup_status, setup_headers, setup_data = _http_json_request(
                'POST',
                f'{base}/api/v1/auth/setup',
                payload={'username': 'admin', 'password': password},
                headers={'Origin': base},
                timeout=8.0,
            )
            if setup_status == 200:
                _atomic_write(creds_path, f'username=admin\npassword={password}\n', mode=0o600)
                initialized = True
                session_id = _extract_session_id(setup_headers, setup_data)
            elif setup_status == 409:
                initialized = True
            else:
                last_error = f'/api/v1/auth/setup returned HTTP {setup_status}: {safe_text(setup_data.get("error") or setup_data.get("message") or "")}'
        except Exception as exc:
            last_error = f'/api/v1/auth/setup error: {safe_text(exc)}'

    if not initialized:
        capture_service_diagnostics(run_dir, 'javinizer', JAVINIZER_CONTAINER, last_error or 'javinizer setup did not complete')
        return False, existing_token_ok

    if existing_token_ok:
        try:
            saved_tok = pathlib.Path(token_path).read_text(encoding='utf-8').strip()
            if _verify_javinizer_token(jav_port, saved_tok):
                return True, True
        except (FileNotFoundError, OSError):
            pass

    if not session_id and os.path.isfile(creds_path):
        username, password = _read_saved_creds(creds_path)
        if username and password:
            try:
                login_status, login_headers, login_data = _http_json_request(
                    'POST',
                    f'{base}/api/v1/auth/login',
                    payload={'username': username, 'password': password},
                    headers={'Origin': base},
                    timeout=8.0,
                )
                if login_status == 200:
                    session_id = _extract_session_id(login_headers, login_data)
            except Exception:
                pass

    created_tok = _create_token_via_session(jav_port, session_id)
    if not created_tok:
        created_tok = _create_token_via_cli(db_path)

    if created_tok:
        _atomic_write(token_path, created_tok + '\n', mode=0o600)
        _sync_named_token_file(run_dir, 'scraper-javinizer-token', token_path)
        return True, True

    synced = _sync_named_token_file(run_dir, 'scraper-javinizer-token', token_path)
    if not synced:
        capture_service_diagnostics(
            run_dir,
            'javinizer',
            JAVINIZER_CONTAINER,
            last_error or 'unable to create Javinizer API token via session or CLI',
        )
    return True, synced


def inspect_container(name):
    try:
        res = run_docker(['inspect', '-f', '{{.State.Running}}|{{.State.Status}}', name], timeout=10)
    except (OSError, subprocess.TimeoutExpired):
        return False, False, '未创建'
    if res.returncode != 0:
        return False, False, '未创建'
    raw = (res.stdout or '').strip()
    if not raw:
        return False, False, '未创建'
    parts = raw.split('|', 1)
    running = parts[0].strip().lower() == 'true'
    status = parts[1].strip() if len(parts) > 1 and parts[1].strip() else ('running' if running else 'exited')
    return True, running, status


def inspect_state(pkgvar, state='idle', stage='idle', message='', error='', action='', request_id=''):
    pkgvar = os.path.realpath(pkgvar)
    stack_dir = os.path.join(pkgvar, 'scraper')
    run_dir = os.path.join(pkgvar, 'run')
    compose_path = os.path.join(stack_dir, 'docker-compose.yml')
    env_path = os.path.join(stack_dir, '.env')
    token_path = os.path.join(stack_dir, 'amane-data', 'token')

    docker_available = False
    docker_version = ''
    try:
        ver = run_docker(['--version'], timeout=5)
        if ver.returncode == 0:
            docker_version = (ver.stdout or '').strip()
            info = run_docker(['info', '--format', '{{.ServerVersion}}'], timeout=8)
            docker_available = info.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        docker_available = False

    amane_exists, amane_running, amane_status = inspect_container(AMANE_CONTAINER) if docker_available else (False, False, '未知')
    meta_exists, meta_running, meta_status = inspect_container(METATUBE_CONTAINER) if docker_available else (False, False, '未知')
    jav_exists, jav_running, jav_status = inspect_container(JAVINIZER_CONTAINER) if docker_available else (False, False, '未知')
    amane_img_exists = inspect_image_exists(AMANE_IMAGE) if docker_available else False
    meta_img_exists = inspect_image_exists(METATUBE_IMAGE) if docker_available else False
    jav_img_exists = inspect_image_exists(JAVINIZER_IMAGE) if docker_available else False
    compose_exists = os.path.isfile(compose_path)
    compose_services, has_trusted_cidrs = read_compose_info(compose_path) if compose_exists else (set(), False)
    amane_port, meta_port, jav_port = read_ports_from_compose(compose_path)
    token_ready = _sync_token_file(run_dir, token_path)
    jav_token_path = os.path.join(stack_dir, 'javinizer-data', 'lmm-api-token')
    jav_cred_path = os.path.join(stack_dir, 'javinizer-data', 'auth.credentials.json')
    jav_token_ready = _sync_named_token_file(run_dir, 'scraper-javinizer-token', jav_token_path)
    jav_initialized = os.path.isfile(jav_cred_path) or jav_token_ready
    service_diagnostics = {
        service: read_service_diagnostics(run_dir, service)
        for service, _container in SERVICE_CONTAINERS
    }
    javinizer_error = ''
    if not jav_exists:
        javinizer_error = 'Javinizer 容器尚未创建。'
    elif not jav_running:
        javinizer_error = f'Javinizer 容器状态为 {jav_status}，请启动后重试。'
    elif not jav_token_ready:
        javinizer_error = 'Javinizer 容器运行中，首次初始化/Token 生成尚未完成。'
    if (not jav_exists or not jav_running or not jav_token_ready) and service_diagnostics.get('javinizer'):
        for diagnostic_line in service_diagnostics['javinizer'].splitlines():
            if diagnostic_line.startswith('reason='):
                reason = diagnostic_line.split('=', 1)[1].strip()
                if reason:
                    javinizer_error = (javinizer_error + ' ' if javinizer_error else '') + reason
                break
    lan_ip = detect_host_lan_ip()

    missing_images = []
    if docker_available:
        if not amane_img_exists:
            missing_images.append('Amane')
        if not meta_img_exists:
            missing_images.append('MetaTube')
        if not jav_img_exists:
            missing_images.append('Javinizer')

    missing_services = []
    if compose_exists:
        if 'amane' not in compose_services:
            missing_services.append('Amane')
        if 'metatube' not in compose_services:
            missing_services.append('MetaTube')
        if 'javinizer' not in compose_services:
            missing_services.append('Javinizer')
    compose_outdated = compose_exists and (bool(missing_services) or not has_trusted_cidrs)

    missing_containers = []
    if docker_available:
        if not amane_exists:
            missing_containers.append('Amane')
        if not meta_exists:
            missing_containers.append('MetaTube')
        if not jav_exists:
            missing_containers.append('Javinizer')

    if not message:
        if not docker_available:
            message = '无法访问 NAS Docker 引擎，请确认飞牛 Docker 服务正在运行。'
        elif amane_running and meta_running and jav_running:
            if token_ready and jav_token_ready:
                message = 'Amane、MetaTube 与 Javinizer 容器均在运行中，Token 已就绪。'
            elif not token_ready and not jav_token_ready:
                message = '容器已运行，等待 Amane 与 Javinizer 初始化 Token。'
            elif not token_ready:
                message = '容器已运行，等待 Amane 生成 Token。'
            else:
                message = '容器已运行，Javinizer 尚未自动生成 API Token，可点击「补齐并重新部署」自动配置。'
        elif compose_exists and (missing_images or missing_services or missing_containers):
            gaps = []
            if missing_images:
                gaps.append(f'缺少镜像：{"、".join(missing_images)}')
            if missing_services:
                gaps.append(f'旧配置缺少服务：{"、".join(missing_services)}')
            elif missing_containers:
                gaps.append(f'未创建容器：{"、".join(missing_containers)}')
            message = f'检测到{"；".join(gaps)}，请点击「补齐并重新部署」或「更新镜像」。'
        elif amane_running or meta_running or jav_running:
            message = '部分 NAS 同步服务容器正在运行。'
        elif compose_exists:
            message = '已生成独立同步项目 lmm-scraper，可点击一键启动或重新部署。'
        else:
            message = '可直接点击「一键部署并接入 NAS 同步服务」自动安装 Amane、MetaTube 与 Javinizer-Go。'

    return {
        'supported': True,
        'projectName': SCRAPER_PROJECT,
        'stackDir': stack_dir,
        'composeExists': compose_exists,
        'dockerAvailable': docker_available,
        'dockerVersion': docker_version,
        'state': state,
        'stage': stage,
        'action': action,
        'requestId': request_id,
        'hostLanIp': lan_ip,
        'amanePort': amane_port,
        'metaTubePort': meta_port,
        'javinizerPort': jav_port,
        'amaneExists': amane_exists,
        'amaneRunning': amane_running,
        'amaneStatus': amane_status,
        'amaneTokenReady': token_ready,
        'metaTubeExists': meta_exists,
        'metaTubeRunning': meta_running,
        'metaTubeStatus': meta_status,
        'javinizerExists': jav_exists,
        'javinizerRunning': jav_running,
        'javinizerStatus': jav_status,
        'amaneImageExists': amane_img_exists,
        'metaTubeImageExists': meta_img_exists,
        'javinizerImageExists': jav_img_exists,
        'composeOutdated': compose_outdated,
        'missingImages': missing_images,
        'missingServices': missing_services,
        'javinizerInitialized': jav_initialized,
        'javinizerTokenReady': jav_token_ready,
        'javinizerError': javinizer_error,
        'serviceDiagnostics': service_diagnostics,
        'configuredProxy': read_configured_proxy(env_path),
        'message': message,
        'error': safe_text(error),
        'updatedAt': int(time.time()),
    }


def _read_status_file(run_dir):
    try:
        with open(os.path.join(run_dir, 'scraper-deploy-status.json'), 'r', encoding='utf-8') as handle:
            value = json.load(handle)
        return value if isinstance(value, dict) else None
    except (OSError, ValueError):
        return None


def _last_failure_snapshot(status_obj):
    return {
        'state': status_obj.get('state', 'failed'),
        'stage': status_obj.get('stage', ''),
        'message': status_obj.get('message', ''),
        'error': status_obj.get('error', ''),
        'action': status_obj.get('action', ''),
        'requestId': status_obj.get('requestId', ''),
        'updatedAt': status_obj.get('updatedAt', int(time.time())),
        'serviceDiagnostics': status_obj.get('serviceDiagnostics', {}),
    }


def write_status(pkgvar, status_obj):
    run_dir = os.path.join(os.path.realpath(pkgvar), 'run')
    previous = _read_status_file(run_dir)
    if status_obj.get('state') == 'failed':
        status_obj['lastFailure'] = _last_failure_snapshot(status_obj)
    elif previous and isinstance(previous.get('lastFailure'), dict):
        # A later successful retry must not erase the first failure evidence.
        status_obj['lastFailure'] = previous['lastFailure']
    _atomic_write(os.path.join(run_dir, 'scraper-deploy-status.json'), json.dumps(status_obj, ensure_ascii=False, indent=2) + '\n', mode=0o644)


@contextlib.contextmanager
def scraper_lock(run_dir):
    os.makedirs(run_dir, mode=0o755, exist_ok=True)
    lock_path = os.path.join(run_dir, 'scraper-deploy.lock')
    fd = os.open(lock_path, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ScraperError('另一个刮削部署任务正在执行，请稍候。')
        yield
    finally:
        try:
            fcntl.flock(fd, fcntl.LOCK_UN)
        finally:
            os.close(fd)


def process_request(pkgvar):
    pkgvar = os.path.realpath(pkgvar)
    run_dir = os.path.join(pkgvar, 'run')
    req_path = os.path.join(run_dir, 'scraper-deploy-request.json')
    if not os.path.exists(req_path):
        return 0

    try:
        lock_cm = scraper_lock(run_dir)
        lock_cm.__enter__()
    except ScraperError:
        return 0

    req = {
        'action': 'status',
        'requestId': '',
        'amanePort': DEFAULT_AMANE_PORT,
        'metaTubePort': DEFAULT_METATUBE_PORT,
        'javinizerPort': DEFAULT_JAVINIZER_PORT,
        'proxyUrl': '',
    }
    try:
        try:
            request_age = time.time() - os.path.getmtime(req_path)
        except OSError:
            request_age = 0
        if request_age > 300:
            try:
                os.unlink(req_path)
            except OSError:
                pass
            write_status(pkgvar, inspect_state(
                pkgvar,
                state='failed',
                stage='request-expired',
                message='排队中的刮削部署请求已过期',
                error='排队请求超过 5 分钟未执行，已丢弃；请重新点击部署。',
                action='deploy',
            ))
            return 1
        try:
            raw_text = pathlib.Path(req_path).read_text(encoding='utf-8')
        except FileNotFoundError:
            return 0
        req = validate_request(json.loads(raw_text))
        action = req['action']
        req_id = req['requestId']

        if action == 'status':
            try:
                os.unlink(req_path)
            except FileNotFoundError:
                pass
            for service, container in SERVICE_CONTAINERS:
                refresh_live_service_log(run_dir, service, container)
            previous = _read_status_file(run_dir)
            preserved_action = action
            preserved_req_id = req_id
            if (
                previous
                and previous.get('state') == 'succeeded'
                and previous.get('action') in ('deploy', 'pull', 'start')
                and previous.get('requestId')
            ):
                preserved_action = previous['action']
                preserved_req_id = previous['requestId']
            st = inspect_state(
                pkgvar,
                state='succeeded',
                stage='status-refreshed',
                action=preserved_action,
                request_id=preserved_req_id,
            )
            write_status(pkgvar, st)
            return 0

        # Persist active running status before unlinking request.json so UI polls never race back to an older completed status.
        write_status(pkgvar, inspect_state(
            pkgvar,
            state='running',
            stage='checking-docker',
            message='正在检查 NAS Docker 服务环境…',
            action=action,
            request_id=req_id,
        ))
        try:
            os.unlink(req_path)
        except FileNotFoundError:
            pass

        stack_dir = os.path.join(pkgvar, 'scraper')
        compose_path = os.path.join(stack_dir, 'docker-compose.yml')
        env_path = os.path.join(stack_dir, '.env')
        token_path = os.path.join(stack_dir, 'amane-data', 'token')

        def report_progress(stage_name, msg):
            st = inspect_state(pkgvar, state='running', stage=stage_name, message=msg, action=action, request_id=req_id)
            write_status(pkgvar, st)

        info_res = run_docker(['info', '--format', '{{.ServerVersion}}'], timeout=10)
        if info_res.returncode != 0:
            raise ScraperError(format_docker_failure('Docker 引擎未就绪', info_res))
        compose_ver = run_docker(['compose', 'version'], timeout=10)
        if compose_ver.returncode != 0:
            raise ScraperError('NAS 当前 Docker 缺少 Compose v2 支持。')

        compose_args = ['compose', '-p', SCRAPER_PROJECT, '-f', compose_path]

        if action in ('deploy', 'pull'):
            report_progress('writing-config', '正在检测可用端口并生成独立同步项目配置（lmm-scraper）…')
            amane_port, meta_port, jav_port, port_switches = resolve_available_scraper_ports(
                req['amanePort'], req['metaTubePort'], req['javinizerPort']
            )
            req['amanePort'] = amane_port
            req['metaTubePort'] = meta_port
            req['javinizerPort'] = jav_port
            os.makedirs(os.path.join(stack_dir, 'amane-data'), mode=0o755, exist_ok=True)
            os.makedirs(os.path.join(stack_dir, 'metatube-data'), mode=0o755, exist_ok=True)
            os.makedirs(os.path.join(stack_dir, 'javinizer-data'), mode=0o755, exist_ok=True)
            _atomic_write(
                compose_path,
                render_scraper_compose(amane_port, meta_port, jav_port, detect_host_lan_ip()),
                mode=0o644,
            )
            _atomic_write(env_path, render_scraper_env(req['proxyUrl']), mode=0o600)

            if action == 'pull':
                report_progress('pulling-images', '正在拉取最新 Amane、MetaTube 与 Javinizer 镜像（若 ghcr.io 不通将自动切换国内镜像，约需 1～3 分钟）…')
                for img in SCRAPER_IMAGES:
                    pull_image_with_mirror_fallback(img, stack_dir, report_progress=report_progress)
            else:
                missing_imgs = [img for img in SCRAPER_IMAGES if not inspect_image_exists(img)]
                if missing_imgs:
                    report_progress('pulling-images', f'检测到缺少 {len(missing_imgs)} 个镜像，正在拉取（若 ghcr.io 不通将自动切换国内镜像）…')
                    for img in missing_imgs:
                        pull_image_with_mirror_fallback(img, stack_dir, report_progress=report_progress)

            report_progress('starting-containers', '正在启动独立同步容器（首次启动会自动拉取镜像，请耐心等待）…')
            up_res = run_docker([*compose_args, 'up', '-d', '--force-recreate'], cwd=stack_dir, timeout=600)
            if up_res.returncode != 0:
                raise ScraperError(format_docker_failure('创建并启动 NAS 同步容器失败', up_res))

            report_progress('waiting-token', '容器已启动，正在等待 Amane 初始化 API Token…')
            deadline = time.monotonic() + 25.0
            while time.monotonic() < deadline:
                if _sync_token_file(run_dir, token_path):
                    break
                time.sleep(0.5)

            report_progress('waiting-ready', '正在等待 Amane、MetaTube 与 Javinizer HTTP 接口就绪（Javinizer 首次启动最多等待 75 秒）…')
            amane_ready = wait_container_http_ready(
                run_dir, 'amane', AMANE_CONTAINER,
                f'http://127.0.0.1:{req["amanePort"]}/api/health', 30)
            meta_ready = wait_container_http_ready(
                run_dir, 'metatube', METATUBE_CONTAINER,
                f'http://127.0.0.1:{req["metaTubePort"]}/', 30)
            jav_ready = wait_container_http_ready(
                run_dir, 'javinizer', JAVINIZER_CONTAINER,
                f'http://127.0.0.1:{req["javinizerPort"]}/health', 75)
            if not amane_ready or not meta_ready or not jav_ready:
                failed_services = []
                if not amane_ready:
                    failed_services.append('Amane')
                if not meta_ready:
                    failed_services.append('MetaTube')
                if not jav_ready:
                    failed_services.append('Javinizer')
                raise ScraperError(
                    f'服务探活失败：{"、".join(failed_services)} 未在等待窗口内就绪；已抓取容器状态与最近 50 行日志。')

            jav_token_ok = False
            report_progress('initializing-javinizer', '正在自动初始化 Javinizer 并生成 API Token…')
            _, jav_token_ok = ensure_javinizer_auth_and_token(run_dir, stack_dir, req['javinizerPort'])
            if not jav_token_ok:
                raise ScraperError('Javinizer 首次初始化或 API Token 生成失败；请查看服务诊断与容器日志。')

            token_ok = _sync_token_file(run_dir, token_path)
            switch_note = f'（检测到端口占用，已自动顺延：{"、".join(port_switches)}）' if port_switches else ''
            done_msg = (
                f'已在 NAS 独立部署并启动 Amane、MetaTube 与 Javinizer，Token 与接口均已就绪，将自动回填保存。{switch_note}'
                if token_ok and jav_token_ok and amane_ready and meta_ready and jav_ready
                else f'容器已启动并读取到 Amane/Javinizer 令牌，服务仍在最后预热（若首次测通失败，稍候几秒再试即可）。{switch_note}'
                if token_ok and jav_token_ok
                else f'容器已启动（Amane 或 Javinizer Token 仍在初始化中，可数秒后点「刷新状态」或「同步地址与 Token」）。{switch_note}'
                if (token_ok or jav_token_ok)
                else f'容器已启动，正在初始化 API Token，请数秒后点击「刷新状态」。{switch_note}'
            )
            final_st = inspect_state(
                pkgvar,
                state='succeeded',
                stage='completed',
                message=done_msg,
                action=action,
                request_id=req_id,
            )
            write_status(pkgvar, final_st)
            return 0

        if not os.path.isfile(compose_path):
            raise ScraperError('尚未部署独立同步项目 lmm-scraper，请先点击「一键部署并接入 NAS 同步服务」。')

        if action == 'start':
            ap, mp, jp = read_ports_from_compose(compose_path)
            ap, mp, jp, port_switches = resolve_available_scraper_ports(ap, mp, jp)
            os.makedirs(os.path.join(stack_dir, 'amane-data'), mode=0o755, exist_ok=True)
            os.makedirs(os.path.join(stack_dir, 'metatube-data'), mode=0o755, exist_ok=True)
            os.makedirs(os.path.join(stack_dir, 'javinizer-data'), mode=0o755, exist_ok=True)
            # Always refresh the generated project and .env from the single template.
            # This adds Javinizer-Go healthchecks/labels and upgrades legacy .env
            # SCRAPER_PROXY to the unified host relay (http://host.docker.internal:47839).
            report_progress('writing-config', '正在刷新同步服务配置（含统一代理中继与健康检查）…')
            _atomic_write(
                compose_path,
                render_scraper_compose(ap, mp, jp, detect_host_lan_ip()),
                mode=0o644,
            )
            target_proxy = req.get('proxyUrl') or DEFAULT_CONTAINER_RELAY_PROXY_URL
            _atomic_write(env_path, render_scraper_env(target_proxy), mode=0o600)
            report_progress('starting-containers', '正在启动 NAS 同步容器…')
            res = run_docker([*compose_args, 'up', '-d', '--force-recreate'], cwd=stack_dir, timeout=600)
            if res.returncode != 0:
                raise ScraperError(format_docker_failure('启动同步容器失败', res))
            amane_ready = wait_container_http_ready(
                run_dir, 'amane', AMANE_CONTAINER,
                f'http://127.0.0.1:{ap}/api/health', 30)
            meta_ready = wait_container_http_ready(
                run_dir, 'metatube', METATUBE_CONTAINER,
                f'http://127.0.0.1:{mp}/', 30)
            jav_started_ready = wait_container_http_ready(
                run_dir, 'javinizer', JAVINIZER_CONTAINER,
                f'http://127.0.0.1:{jp}/health', 75)
            if not amane_ready or not meta_ready or not jav_started_ready:
                failed_services = []
                if not amane_ready:
                    failed_services.append('Amane')
                if not meta_ready:
                    failed_services.append('MetaTube')
                if not jav_started_ready:
                    failed_services.append('Javinizer')
                raise ScraperError(
                    f'服务探活失败：{"、".join(failed_services)} 未在等待窗口内就绪；已抓取容器状态与最近 50 行日志。')
            report_progress('initializing-javinizer', '正在自动检查并生成 Javinizer API Token…')
            _, jav_token_ok = ensure_javinizer_auth_and_token(run_dir, stack_dir, jp)
            if not jav_token_ok:
                raise ScraperError('Javinizer 首次初始化或 API Token 生成失败；请查看服务诊断与容器日志。')
            switch_note = f'（检测到端口占用，已自动顺延：{"、".join(port_switches)}）' if port_switches else ''
            msg = f'已启动 Amane、MetaTube 与 Javinizer 容器，接口探活与 Token 就绪。{switch_note}'
        elif action == 'stop':
            report_progress('stopping-containers', '正在停止 NAS 同步容器…')
            res = run_docker([*compose_args, 'stop'], cwd=stack_dir, timeout=60)
            if res.returncode != 0:
                raise ScraperError(format_docker_failure('停止同步容器失败', res))
            msg = '已停止 Amane、MetaTube 与 Javinizer 容器（数据目录已保留）。'
        elif action == 'restart':
            ap, mp, jp = read_ports_from_compose(compose_path)
            report_progress('restarting-containers', '正在重启 NAS 同步容器…')
            res = run_docker([*compose_args, 'restart'], cwd=stack_dir, timeout=90)
            if res.returncode != 0:
                raise ScraperError(format_docker_failure('重启同步容器失败', res))
            if wait_container_http_ready(run_dir, 'javinizer', JAVINIZER_CONTAINER, f'http://127.0.0.1:{jp}/health', 45):
                ensure_javinizer_auth_and_token(run_dir, stack_dir, jp)
            msg = '已重启 Amane、MetaTube 与 Javinizer 容器。'
        elif action == 'remove':
            report_progress('removing-containers', '正在移除 NAS 同步容器…')
            res = run_docker([*compose_args, 'down'], cwd=stack_dir, timeout=90)
            if res.returncode != 0:
                raise ScraperError(format_docker_failure('移除同步容器失败', res))
            msg = '已移除 NAS 同步容器 lmm-amane、lmm-metatube 与 lmm-javinizer（数据目录已保留）。'
        else:
            raise ScraperError('不支持的操作类型')

        write_status(pkgvar, inspect_state(pkgvar, state='succeeded', stage='completed', message=msg, action=action, request_id=req_id))
        return 0
    except Exception as exc:
        err_msg = str(exc) if isinstance(exc, ScraperError) else f'执行异常：{safe_text(exc)}'
        for service, container in SERVICE_CONTAINERS:
            capture_service_diagnostics(run_dir, service, container, err_msg)
        fail_st = inspect_state(
            pkgvar,
            state='failed',
            stage='failed',
            message='NAS 刮削器操作未完成',
            error=err_msg,
            action=req.get('action', ''),
            request_id=req.get('requestId', ''),
        )
        write_status(pkgvar, fail_st)
        return 1
    finally:
        lock_cm.__exit__(None, None, None)


def main():
    if os.geteuid() != 0:
        print('root-privileges-required', file=sys.stderr)
        return 1
    trusted_file(SCRIPT)
    pkgvar = os.environ.get('TRIM_PKGVAR', '/var/packages/localmediamanager')
    mode = sys.argv[1] if len(sys.argv) > 1 else 'process'
    if mode == 'process':
        return process_request(pkgvar)
    if mode == 'status':
        run_dir = os.path.join(pkgvar, 'run')
        for service, container in SERVICE_CONTAINERS:
            refresh_live_service_log(run_dir, service, container)
        st = inspect_state(pkgvar, state='succeeded', stage='status-refreshed', action='status')
        write_status(pkgvar, st)
        return 0
    print('invalid-action', file=sys.stderr)
    return 1


if __name__ == '__main__':
    sys.exit(main())
