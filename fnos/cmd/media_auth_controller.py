#!/usr/bin/python3
"""Native fnOS media reconciliation. No caller-supplied commands or Compose.

Keep this file and its template in root-owned cmd/, outside app/target (which
the existing Gateway mounts writable). Docker receives the trusted document
on stdin, never the application-writable copy published for fnOS.
"""
import contextlib
import fcntl
import hashlib
import http.client
import json
import os
import pathlib
import sqlite3
import pwd
import re
import signal
import socket
import stat
import subprocess
import sys
import time
import traceback
import uuid

PROJECT = 'localmediamanager'
SERVER = 'localmediamanager-server'
GATEWAY = 'localmediamanager-gateway-proxy'
DEFAULT_CONTROL = '/run/localmediamanager-media-auth'
CONTROL = os.environ.get('LMM_CONTROL_DIR', DEFAULT_CONTROL)
API_SOCKET = '/var/run/trim_open_gateway_apiscope.socket'
POLL_SECONDS = 60
STATUS_AUTH_POLL_SECONDS = 30
DOCKER = '/usr/bin/docker'
# Exit code for refusals that protect user data (wrong /data source, changed
# non-media mounts). Lifecycle callbacks fail only on this code; every other
# controller failure is transient and deferred to the worker/status retry.
DATA_SAFETY_EXIT = 65
DATA_SAFETY_ERRORS = {'persistent-data-mount-mismatch', 'non-media-mount-change-refused'}
SCRIPT = pathlib.Path(__file__).resolve()


class SyncError(Exception):
    pass


AUTH_CACHE_NAME = 'fnos-authorized-media-paths'
LEGACY_AUTH_CACHE_NAME = 'fnos-authorized-media-path'
AUTH_QUERY_STATUS_NAME = 'fnos-auth-query-status.json'
MEDIA_CONTAINER_ROOT = '/media-roots'
MEDIA_STORAGE_CONTAINER_ROOT = '/media-storage'
BACKUP_STORAGE_CONTAINER_ROOT = '/backup-storage'
MEDIA_AUTH_CHANGE_MARKER = 'media-auth-change'
STORAGE_SETTINGS_CHANGE_MARKER = 'storage-settings-change'
STORAGE_SETTING_KEYS = {
    'media': 'mediaStorage.rootPath',
    'backup': 'dataBackup.backupDirectory',
}

STAGE = 'INIT'
LOG_STAGES = True
LOG_PATH = os.path.join(os.environ.get('TRIM_PKGVAR', '/var/packages/localmediamanager'), 'run', 'fnos-upgrade-diagnostic.log')
MAX_DIAGNOSTIC_LOG_BYTES = 5 * 1024 * 1024
MAX_DIAGNOSTIC_ENTRY_BYTES = 16 * 1024

def append_diagnostic_line(message):
    payload = (message + '\n').encode('utf-8', errors='replace')
    if len(payload) > MAX_DIAGNOSTIC_ENTRY_BYTES:
        payload = payload[:MAX_DIAGNOSTIC_ENTRY_BYTES - 16].decode('utf-8', errors='ignore').encode('utf-8') + b'...[truncated]\n'
    try:
        os.makedirs(os.path.dirname(LOG_PATH), mode=0o755, exist_ok=True)
        flags = os.O_RDWR | os.O_CREAT | os.O_APPEND | os.O_NOFOLLOW
        lock_fd = os.open(LOG_PATH + '.lock', flags, 0o600)
        try:
            fcntl.flock(lock_fd, fcntl.LOCK_EX)
            log_fd = os.open(LOG_PATH, flags, 0o600)
            try:
                size = os.fstat(log_fd).st_size
                if size + len(payload) > MAX_DIAGNOSTIC_LOG_BYTES:
                    # Preserve only a bounded tail when an older version left a huge log.
                    os.lseek(log_fd, max(0, size - MAX_DIAGNOSTIC_LOG_BYTES), os.SEEK_SET)
                    tail = os.read(log_fd, MAX_DIAGNOSTIC_LOG_BYTES)
                    backup_fd = os.open(LOG_PATH + '.1', os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
                    try:
                        with os.fdopen(backup_fd, 'wb', closefd=False) as backup:
                            backup.write(tail)
                    finally:
                        os.close(backup_fd)
                    os.ftruncate(log_fd, 0)
                os.write(log_fd, payload)
            finally:
                os.close(log_fd)
        finally:
            fcntl.flock(lock_fd, fcntl.LOCK_UN)
            os.close(lock_fd)
    except OSError:
        pass

def stage(name):
    global STAGE
    STAGE = name
    if not LOG_STAGES:
        return
    append_diagnostic_line('%s stage=%s' % (time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()), name))
def safe_text(value):
    text = value or ''
    return re.sub(r'(?i)(token|password|secret|authorization)[^=:\n]*[=:][^\s\n]+', r'\1=<redacted>', text)
def diagnostic(message):
    append_diagnostic_line(safe_text(message))


def configure_control():
    """Select a writable state directory without assuming lifecycle is root."""
    global CONTROL
    if os.geteuid() == 0 or CONTROL != DEFAULT_CONTROL:
        return
    pkgvar = os.environ.get('TRIM_PKGVAR', '')
    if not pkgvar or not os.path.isabs(pkgvar) or '..' in pathlib.PurePath(pkgvar).parts:
        raise SyncError('missing-package-runtime-directory')
    pkgvar = os.path.realpath(pkgvar)
    if pkgvar == '/':
        raise SyncError('unsafe-package-runtime-directory')
    CONTROL = os.path.join(pkgvar, 'run', 'media-auth-control')
    os.environ['LMM_CONTROL_DIR'] = CONTROL


def trusted_file(path):
    path = pathlib.Path(path)
    try:
        package_uid = pwd.getpwnam(PROJECT).pw_uid
    except KeyError:
        package_uid = None
    for item in (path, *path.parents):
        info = item.lstat()
        owner_allowed = info.st_uid == 0 or (package_uid is not None and info.st_uid == package_uid)
        if stat.S_ISLNK(info.st_mode) or not owner_allowed or info.st_mode & 0o022:
            raise SyncError('untrusted-native-code')
    if not path.is_file():
        raise SyncError('missing-native-code')
    return path.read_text(encoding='utf-8')


def open_directory_component(part, fd):
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    try:
        return os.open(part, flags, dir_fd=fd)
    except PermissionError:
        # fnOS storage roots such as /vol1 may deny read-open while still
        # allowing safe path traversal. O_PATH keeps O_NOFOLLOW and does not
        # grant any additional filesystem permission.
        path_flags = getattr(os, 'O_PATH', 0)
        if not path_flags:
            raise
        return os.open(part, path_flags | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)


@contextlib.contextmanager
def directory(path, create=False):
    """Walk directory fds without following links, including writable parents."""
    if not os.path.isabs(path) or '..' in pathlib.PurePath(path).parts:
        raise SyncError('invalid-runtime-directory')
    fd = os.open('/', os.O_RDONLY | os.O_DIRECTORY)
    try:
        for part in pathlib.PurePath(path).parts[1:]:
            if create:
                try:
                    os.mkdir(part, 0o755, dir_fd=fd)
                except FileExistsError:
                    pass
            next_fd = open_directory_component(part, fd)
            os.close(fd)
            fd = next_fd
        yield fd
    finally:
        os.close(fd)


def atomic(path, content, mode=0o644):
    parent, name = os.path.split(path)
    with directory(parent, create=True) as fd:
        temporary = '.media-auth-' + uuid.uuid4().hex
        handle = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, mode, dir_fd=fd)
        try:
            with os.fdopen(handle, 'w', encoding='utf-8') as stream:
                stream.write(content)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, name, src_dir_fd=fd, dst_dir_fd=fd)
            os.fsync(fd)
        finally:
            try:
                os.unlink(temporary, dir_fd=fd)
            except FileNotFoundError:
                pass


def atomic_if_changed(path, content, mode=0o644):
    parent, name = os.path.split(path)
    try:
        with directory(parent, create=False) as fd:
            existing_fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW, dir_fd=fd)
            with os.fdopen(existing_fd, 'r', encoding='utf-8') as stream:
                if stream.read() == content:
                    return False
    except (FileNotFoundError, OSError, UnicodeDecodeError):
        pass
    atomic(path, content, mode)
    return True


def remove(path):
    with directory(os.path.dirname(path)) as fd:
        try:
            os.unlink(os.path.basename(path), dir_fd=fd)
        except FileNotFoundError:
            pass


@contextlib.contextmanager
def lock(name, timeout=90):
    fd = os.open(CONTROL + '/' + name, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        deadline = time.monotonic() + timeout
        while True:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                if time.monotonic() >= deadline:
                    raise SyncError('synchronizer-busy')
                time.sleep(0.1)
        yield
    finally:
        os.close(fd)


def unix_request(path, url, method='GET', body=None, token=None):
    connection = http.client.HTTPConnection('localhost', timeout=5)
    connection.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    connection.sock.settimeout(5)
    try:
        connection.sock.connect(path)
        headers = {'Content-Type': 'application/json'}
        if token:
            headers['Authorization'] = 'Bearer ' + token
        connection.request(method, url, body=body, headers=headers)
        response = connection.getresponse()
        data = response.read(1024 * 1024 + 1)
        if len(data) > 1024 * 1024:
            raise SyncError('response-too-large')
        return response.status, data
    finally:
        connection.close()


def parse_paths(status, data):
    try:
        value = json.loads(data)
        paths = value['data']['paths']
        if status != 200 or type(value['code']) is not int or value['code'] != 0 or not isinstance(paths, list):
            raise ValueError()
        for path in paths:
            if not isinstance(path, str) or not path.startswith('/') or path == '/' or ':' in path or os.path.normpath(path) != path or any(ord(c) < 32 or ord(c) == 127 for c in path):
                raise SyncError('invalid-authorized-path')
        return sorted(set(paths))
    except (ValueError, KeyError, TypeError):
        raise SyncError('official-authorization-query-failed') from None


def query():
    token = os.environ.get('TRIM_API_TOKEN', '')
    cache_root = os.environ.get('TRIM_PKGVAR', '')
    cache = os.path.join(cache_root, 'run', AUTH_CACHE_NAME) if cache_root else ''

    def write_query_status(ok, reason='', http_status=0, api_code=None):
        status_path = os.path.join(cache_root, 'run', AUTH_QUERY_STATUS_NAME) if cache_root else ''
        if not status_path:
            return
        payload = json.dumps({'ok': bool(ok), 'reason': str(reason or ''), 'http': int(http_status or 0),
                              'apiCode': api_code, 'time': int(time.time())}, separators=(',', ':')) + '\n'
        try:
            # 0o644: the Server container runs as APP_UID=1654 while this
            # controller often runs as root, so the status must remain readable
            # across container identities. It never contains a token or path.
            atomic_if_changed(status_path, payload, 0o644)
        except OSError:
            pass

    def read_cache():
        if not cache:
            return []
        try:
            value = pathlib.Path(cache).read_text(encoding='utf-8').splitlines()
        except (FileNotFoundError, IndexError, OSError):
            try:
                value = pathlib.Path(os.path.join(cache_root, 'run', LEGACY_AUTH_CACHE_NAME)).read_text(encoding='utf-8').splitlines()
            except (FileNotFoundError, IndexError, OSError):
                return []
        try:
            return parse_paths(200, json.dumps({'code': 0, 'data': {'paths': value}}))
        except SyncError:
            return []

    def write_cache(paths):
        if not cache:
            return
        if paths:
            atomic_if_changed(cache, ''.join(path + '\n' for path in paths), 0o600)
        else:
            remove(cache)

    def read_env_paths():
        raw = os.environ.get('TRIM_DATA_ACCESSIBLE_PATHS', '').strip()
        if not raw:
            return None
        share_paths = {p.strip() for p in os.environ.get('TRIM_DATA_SHARE_PATHS', '').split(':') if p.strip()}
        candidates = []
        for entry in raw.split(':'):
            item = entry.strip()
            if not item or item in share_paths or '/@appshare/' in item:
                continue
            candidates.append(item)
        if not candidates:
            return None
        try:
            return parse_paths(200, json.dumps({'code': 0, 'data': {'paths': candidates}}))
        except SyncError:
            return None

    if not token:
        write_query_status(False, reason='missing-cred', http_status=0, api_code=None)
        env_paths = read_env_paths()
        if env_paths:
            print('auth-query-fallback reason=missing-cred source=env-paths count=%d' % len(env_paths), file=sys.stderr)
            write_cache(env_paths)
            return env_paths
        # Lifecycle workers frequently have no short-lived API token. The
        # last successful official result remains authoritative in that case.
        print('auth-query-fallback reason=missing-cred source=cache', file=sys.stderr)
        return read_cache()

    body = json.dumps({'reqId': 'lmm-media-sync', 'req': 'trim.file.getSharedAccessibleFolders', 'appName': PROJECT, 'data': {}})
    status = None
    data = b''
    try:
        status, data = unix_request(API_SOCKET, '/api/v1/trimapp', 'POST', body, token)
        paths = parse_paths(status, data)
    except (OSError, TimeoutError, http.client.HTTPException, ValueError, SyncError) as exc:
        api_code_int = None
        if status is not None:
            try:
                payload = json.loads(data)
                if isinstance(payload, dict) and type(payload.get('code')) is int:
                    api_code_int = payload['code']
            except (ValueError, TypeError):
                pass
            api_code = 'unknown' if api_code_int is None else str(api_code_int)
            print('auth-query-fallback reason=api-error http=%s api_code=%s' % (status, api_code), file=sys.stderr)
        else:
            reason = str(exc) if isinstance(exc, SyncError) else type(exc).__name__
            print('auth-query-fallback reason=%s' % reason, file=sys.stderr)
        query_reason = 'token-expired' if (status == 401 or api_code_int == 200004) else 'api-error'
        write_query_status(False, reason=query_reason, http_status=status or 0, api_code=api_code_int)
        env_paths = read_env_paths()
        if env_paths:
            write_cache(env_paths)
            return env_paths
        cached = read_cache()
        if cached:
            return cached
        raise SyncError('authorization-query-temporary-failed') from None

    # A successful official response is the only event allowed to replace or
    # clear persisted authorization. Empty paths explicitly revoke access.
    write_cache(paths)
    write_query_status(True, reason='', http_status=200, api_code=0)
    return paths


def _container_api_token(container):
    if not container:
        return ''
    for entry in container.get('Config', {}).get('Env') or ():
        if isinstance(entry, str) and entry.startswith('TRIM_API_TOKEN='):
            return entry[len('TRIM_API_TOKEN='):].strip()
    return ''


def _expected_media_mounts(paths):
    return {MEDIA_CONTAINER_ROOT + '/' + hashlib.sha256(path.encode('utf-8')).hexdigest()[:12]: path for path in paths}


def _container_media_mounts(container):
    if not container:
        return {}
    mounts = [m for m in container.get('Mounts', ()) if m.get('Destination', '').startswith(MEDIA_CONTAINER_ROOT + '/')]
    return {m['Destination']: m['Source'] for m in mounts if m.get('Type') == 'bind' and m.get('RW')}


def _compose_source(path):
    return path.replace('$', '$$').replace("'", "''")


def _storage_source_candidate(selection, paths):
    if not selection or not selection.startswith(MEDIA_CONTAINER_ROOT + '/'):
        return None
    if any(ord(c) < 32 or ord(c) == 127 for c in selection):
        raise SyncError('invalid-storage-selection')
    parts = selection[len(MEDIA_CONTAINER_ROOT) + 1:].split('/')
    if not parts[0] or any(part in ('', '.', '..') for part in parts[1:]):
        raise SyncError('invalid-storage-selection')
    stable_id = parts[0]
    for root in paths:
        if hashlib.sha256(root.encode('utf-8')).hexdigest()[:12] != stable_id:
            continue
        source = os.path.join(root, *parts[1:]) if len(parts) > 1 else root
        return root, source
    raise SyncError('storage-path-not-authorized')


def _storage_source(selection, paths, verify_host=True):
    candidate = _storage_source_candidate(selection, paths)
    if candidate is None:
        return None
    root, source = candidate
    if not verify_host:
        return source
    real_root = os.path.realpath(root)
    real_source = os.path.realpath(source)
    if real_source != real_root and not real_source.startswith(real_root + os.sep):
        raise SyncError('invalid-storage-selection')
    if not os.path.isdir(real_source):
        raise SyncError('storage-directory-unavailable')
    return real_source


def template_service_image(template, service):
    """Return the literal image of one top-level Compose service, or ''."""
    inside = False
    for line in template.splitlines():
        if line.startswith('  ') and not line.startswith('   ') and line.rstrip().endswith(':'):
            inside = line.strip() == service + ':'
            continue
        if inside and line.startswith('    image: '):
            return line[len('    image: '):].strip()
    return ''


def render(template, paths, storage=None):
    if template.count('      # LMM_MEDIA_VOLUME') != 1 or template.count('      # LMM_STORAGE_VOLUMES') != 1:
        raise SyncError('invalid-trusted-template')
    volumes = []
    roots = []
    for path in paths:
        stable_id = hashlib.sha256(path.encode('utf-8')).hexdigest()[:12]
        target = MEDIA_CONTAINER_ROOT + '/' + stable_id
        escaped = _compose_source(path)
        volumes.append("      - type: bind\n        source: '" + escaped + "'\n        target: " + target + "\n        read_only: false\n        bind:\n          create_host_path: false")
        roots.append(target)
    mounts = json.dumps(dict(zip(paths, roots)), separators=(',', ':')).replace('$', '$$').replace("'", "''") if paths else ''
    storage = storage or {}
    storage_volumes = []
    storage_mount_map = {}
    if storage.get('media_source'):
        storage_volumes.append("      - type: bind\n        source: '" + _compose_source(storage['media_source']) + "'\n        target: " + MEDIA_STORAGE_CONTAINER_ROOT + "\n        read_only: false\n        bind:\n          create_host_path: false")
        storage_mount_map[storage['media_source']] = MEDIA_STORAGE_CONTAINER_ROOT
    if storage.get('backup_source'):
        storage_volumes.append("      - type: bind\n        source: '" + _compose_source(storage['backup_source']) + "'\n        target: " + BACKUP_STORAGE_CONTAINER_ROOT + "\n        read_only: false\n        bind:\n          create_host_path: false")
        storage_mount_map[storage['backup_source']] = BACKUP_STORAGE_CONTAINER_ROOT
    storage_mounts = json.dumps(storage_mount_map, separators=(',', ':')).replace('$', '$$').replace("'", "''") if storage_mount_map else ''
    image_root = storage.get('image_root', '/data/MediaStorage')
    backup_root = storage.get('backup_root', '/data/data/backups')
    rendered = (template.replace('      # LMM_MEDIA_VOLUME', '\n'.join(volumes))
            .replace('      # LMM_STORAGE_VOLUMES', '\n'.join(storage_volumes))
            .replace('      LMM_LIBRARY_ROOTS: ""', "      LMM_LIBRARY_ROOTS: '" + ','.join(roots) + "'")
            .replace('      LMM_FNOS_MEDIA_MOUNTS: ""', "      LMM_FNOS_MEDIA_MOUNTS: '" + mounts + "'")
            .replace('      LMM_FNOS_STORAGE_MOUNTS: ""', "      LMM_FNOS_STORAGE_MOUNTS: '" + storage_mounts + "'")
            .replace('LMM_MEDIA_AUTHORIZED: "0"', 'LMM_MEDIA_AUTHORIZED: "' + ('1' if paths else '0') + '"')
            .replace('      LMM_IMAGE_ROOT: /data/MediaStorage', '      LMM_IMAGE_ROOT: ' + image_root)
            .replace('      LMM_BACKUP_ROOT: /data/data/backups', '      LMM_BACKUP_ROOT: ' + backup_root))
    return rendered


class Controller:
    def __init__(self):
        self.app = os.path.realpath(os.environ['TRIM_APPDEST'])
        self.var = os.path.realpath(os.environ['TRIM_PKGVAR'])
        if self.app == '/' or self.var == '/' or self.app == self.var or SCRIPT.is_relative_to(self.app):
            raise SyncError('unsafe-package-layout')
        # Persistent data always lives below the fnOS-provided TRIM_PKGVAR,
        # exactly as rendered by the packaged Compose (${TRIM_PKGVAR:?}/data).
        # There is no alternate/override root: a second source of truth for
        # /data is what previously moved Servers to an unrelated directory.
        self.template = trusted_file(SCRIPT.with_name('media-auth.compose.yaml'))
        images = re.findall(r'^    image: (ghcr\.io/xiaoxuan19911030-commits/localmediamanager-server:[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9]+)?)$', self.template, re.M)
        if len(images) != 1:
            raise SyncError('invalid-release-image')
        self.image = images[0]
        gateway_image = template_service_image(self.template, GATEWAY)
        if not gateway_image:
            raise SyncError('invalid-release-gateway-image')
        # The Gateway image declared by this package (versioned LMM Gateway in
        # releases) is expected; the upstream nginx tag is still accepted for a
        # Gateway created by an older package so a media refresh during the
        # upgrade window is not refused.
        self.gateway_images = {gateway_image, 'nginx:1.27-alpine'}
        self.env = {'PATH': '/usr/sbin:/usr/bin:/sbin:/bin', 'DOCKER_HOST': 'unix:///var/run/docker.sock',
                    'DOCKER_CONFIG': CONTROL + '/docker-config', 'TRIM_APPDEST': self.app, 'TRIM_PKGVAR': self.var,
                    'LMM_CONTROL_DIR': CONTROL,
                    'TRIM_API_TOKEN': os.environ.get('TRIM_API_TOKEN', ''),
                    'TRIM_SERVICE_PORT': os.environ.get('TRIM_SERVICE_PORT', '47831')}
        if not self.env['TRIM_SERVICE_PORT'].isdigit():
            raise SyncError('invalid-service-port')

    def data_mount_allowed(self, source):
        """Accept only the physical ``${TRIM_PKGVAR}/data`` directory.

        fnOS may expose the package directory through an alias (for example a
        /var/apps or /var/packages symlink) that Docker reports verbatim.
        Compare canonical host paths so an alias is accepted while every other
        physical directory is refused.  Never switch /data automatically.
        """
        if not isinstance(source, str) or not source:
            return False
        return os.path.realpath(source) == os.path.realpath(self.var + '/data')

    def docker(self, *args, document=None, timeout=10):
        result = subprocess.run([DOCKER, *args], input=document, text=True, capture_output=True, timeout=timeout,
                                env=self.env, cwd=CONTROL)
        if result.returncode:
            diagnostic('docker-error command=%s rc=%s stderr=%s' %
                       (' '.join([DOCKER, *args]), result.returncode, safe_text(result.stderr)[-2048:]))
            # Never forward Docker stderr/config output: it can contain environment credentials.
            raise SyncError('docker-operation-failed')
        return result.stdout

    def container(self, service):
        ids = self.docker('ps', '-aq', '--filter', 'label=com.docker.compose.project=' + PROJECT,
                          '--filter', 'label=com.docker.compose.service=' + service).split()
        if not ids:
            return None
        inspected = []
        for container_id in ids:
            try:
                rows = json.loads(self.docker('inspect', container_id))
            except (TypeError, ValueError) as exc:
                raise SyncError('invalid-project-service-inspect') from exc
            if len(rows) != 1:
                raise SyncError('invalid-project-service-inspect')
            inspected.append(rows[0])
        # A previous package can leave a stale container with the same Compose
        # project/service label while the current release is being enabled.
        # Keep that container untouched and select the one using this release's
        # exact image. Multiple current-image containers remain unsafe.
        if service == SERVER:
            current = [item for item in inspected if item.get('Config', {}).get('Image') == self.image]
            if len(current) == 1:
                return current[0]
        if len(inspected) > 1:
            raise SyncError('ambiguous-project-service')
        return inspected[0]

    def _adopt_container_token(self, server):
        if not self.env.get('TRIM_API_TOKEN'):
            token = _container_api_token(server)
            if token:
                self.env['TRIM_API_TOKEN'] = token

    def _record_query_warning(self, warning):
        if not warning:
            self._last_query_warning = ''
            if os.path.isdir(CONTROL):
                try:
                    remove(CONTROL + '/last-query-warning')
                except OSError:
                    pass
            return
        if LOG_STAGES:
            diagnostic(warning)
            self._last_query_warning = warning
            return
        previous = getattr(self, '_last_query_warning', '')
        marker = CONTROL + '/last-query-warning'
        if not previous and os.path.isfile(marker):
            try:
                previous = pathlib.Path(marker).read_text(encoding='utf-8').strip()
            except OSError:
                previous = ''
        if warning != previous:
            diagnostic(warning)
            self._last_query_warning = warning
            if os.path.isdir(CONTROL):
                try:
                    atomic(marker, warning, 0o600)
                except OSError:
                    pass

    def current_paths(self):
        account = pwd.getpwnam(PROJECT)
        if account.pw_uid == 0:
            raise SyncError('package-query-user-must-not-be-root')
        # The lifecycle already runs as the package user. Re-applying uid/gid
        # and supplementary groups from a non-root parent causes Python's
        # Popen pre-exec setup to raise EPERM on fnOS; inherit that identity.
        query_env = {'PATH': self.env['PATH'], 'TRIM_API_TOKEN': self.env['TRIM_API_TOKEN'],
                     'TRIM_PKGVAR': self.var}
        if getattr(self, '_allow_env_paths', False) and os.environ.get('TRIM_DATA_ACCESSIBLE_PATHS', '').strip():
            query_env['TRIM_DATA_ACCESSIBLE_PATHS'] = os.environ['TRIM_DATA_ACCESSIBLE_PATHS']
            if os.environ.get('TRIM_DATA_SHARE_PATHS'):
                query_env['TRIM_DATA_SHARE_PATHS'] = os.environ['TRIM_DATA_SHARE_PATHS']
        result = subprocess.run(['/usr/bin/python3', '-I', str(SCRIPT), 'query'], text=True, capture_output=True,
                                timeout=10, env=query_env)
        self._record_query_warning((getattr(result, 'stderr', '') or '').strip())
        if result.returncode:
            raise SyncError('official-authorization-query-failed')
        # Validate the child result again across the privilege boundary.
        return parse_paths(200, json.dumps({'code': 0, 'data': {'paths': json.loads(result.stdout)}}))

    def filter_existing_paths(self, paths):
        """Skip authorized host paths that no longer exist on disk when running as root.

        Non-root package identities may lack traverse permissions on authorized
        shares prior to ACL application, so path filtering is restricted to root
        where ``os.path.isdir`` reflects true host directory existence.
        """
        if os.geteuid() != 0:
            return paths
        existing = []
        missing = 0
        for path in paths:
            if os.path.isdir(path):
                existing.append(path)
            else:
                missing += 1
        if missing:
            diagnostic('skipping-missing-authorized-paths count=%d remaining=%d' % (missing, len(existing)))
        return existing

    def storage_settings(self):
        database = self.var + '/data/data/LocalMediaManager.db'
        try:
            db_stat = os.stat(database)
        except OSError:
            self._storage_cache = None
            return {'media': '', 'backup': ''}
        try:
            wal_stat = os.stat(database + '-wal')
            wal_sig = (wal_stat.st_mtime_ns, wal_stat.st_size)
        except OSError:
            wal_sig = None
        cache_key = (database, db_stat.st_mtime_ns, db_stat.st_size, wal_sig)
        cached = getattr(self, '_storage_cache', None)
        if cached and cached[0] == cache_key:
            return dict(cached[1])
        values = {'media': '', 'backup': ''}
        try:
            connection = sqlite3.connect('file:' + database + '?mode=ro', uri=True, timeout=3)
            try:
                rows = connection.execute("SELECT Key, ValueJson FROM AppSettings WHERE Key IN (?, ?)",
                                          tuple(STORAGE_SETTING_KEYS.values())).fetchall()
            finally:
                connection.close()
            by_key = {key: value for key, value in rows}
            for name, key in STORAGE_SETTING_KEYS.items():
                raw = by_key.get(key)
                if raw:
                    value = json.loads(raw)
                    if not isinstance(value, str):
                        raise SyncError('invalid-storage-setting')
                    values[name] = value.strip()
            self._storage_cache = (cache_key, dict(values))
            return values
        except SyncError:
            raise
        except (OSError, sqlite3.Error, ValueError, TypeError) as exc:
            raise SyncError('storage-settings-unavailable') from exc

    @contextlib.contextmanager
    def _reconcile_lock(self, timeout=30):
        lock_path = os.path.join(self.var, 'run', 'reconcile.lock')
        os.makedirs(os.path.dirname(lock_path), mode=0o755, exist_ok=True)
        fd = os.open(lock_path, os.O_RDONLY | os.O_CREAT | os.O_NOFOLLOW, 0o644)
        try:
            deadline = time.monotonic() + timeout
            while True:
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    break
                except BlockingIOError:
                    if time.monotonic() >= deadline:
                        raise SyncError('synchronizer-busy')
                    time.sleep(0.1)
            yield
        finally:
            try:
                fcntl.flock(fd, fcntl.LOCK_UN)
            except OSError:
                pass
            os.close(fd)

    def _clear_pending_marker(self, name):
        marker = os.path.join(self.var, 'run', name)
        try:
            os.unlink(marker)
        except FileNotFoundError:
            pass
        except OSError:
            pass

    def _clear_pending_storage_marker(self):
        self._clear_pending_marker(STORAGE_SETTINGS_CHANGE_MARKER)

    def _clear_pending_auth_marker(self):
        self._clear_pending_marker(MEDIA_AUTH_CHANGE_MARKER)

    def storage_mounts(self, paths, verify_host=True):
        settings = self.storage_settings()
        media_source = _storage_source(settings['media'], paths, verify_host=verify_host)
        backup_source = _storage_source(settings['backup'], paths, verify_host=verify_host)
        return {
            'media_source': media_source,
            'backup_source': backup_source,
            'image_root': MEDIA_STORAGE_CONTAINER_ROOT if media_source else '/data/MediaStorage',
            'backup_root': BACKUP_STORAGE_CONTAINER_ROOT if backup_source else '/data/data/backups',
        }

    def matches(self, container, paths, storage=None):
        storage = storage or {'media_source': None, 'backup_source': None,
                              'image_root': '/data/MediaStorage',
                              'backup_root': '/data/data/backups'}
        env = container['Config']['Env']
        expected = _expected_media_mounts(paths)
        actual = _container_media_mounts(container)
        custom_mounts = {target: source for target, source in (
            (MEDIA_STORAGE_CONTAINER_ROOT, storage.get('media_source')),
            (BACKUP_STORAGE_CONTAINER_ROOT, storage.get('backup_source')),
        ) if source}
        actual_custom = {m['Destination']: m['Source'] for m in container['Mounts']
                         if m['Destination'] in (MEDIA_STORAGE_CONTAINER_ROOT, BACKUP_STORAGE_CONTAINER_ROOT)
                         and m['Type'] == 'bind' and m['RW']}
        correct = actual == expected and actual_custom == custom_mounts
        roots = ','.join(expected)
        mapping = json.dumps({path: target for target, path in expected.items()}, separators=(',', ':')) if paths else ''
        storage_mapping = json.dumps({source: target for target, source in custom_mounts.items()}, separators=(',', ':')) if custom_mounts else ''
        return (correct and ('LMM_MEDIA_AUTHORIZED=' + ('1' if paths else '0')) in env
                and ('LMM_LIBRARY_ROOTS=' + roots) in env and ('LMM_FNOS_MEDIA_MOUNTS=' + mapping) in env
                and ('LMM_FNOS_STORAGE_MOUNTS=' + storage_mapping) in env
                and ('LMM_IMAGE_ROOT=' + storage.get('image_root', '/data/MediaStorage')) in env
                and ('LMM_BACKUP_ROOT=' + storage.get('backup_root', '/data/data/backups')) in env)

    def status(self, state):
        if self.sync_state() == state:
            return
        atomic(self.var + '/run/fnos-media-sync-status.json', json.dumps({'state': state, 'time': int(time.time())}) + '\n')

    def sync_state(self):
        try:
            value = json.loads(pathlib.Path(self.var + '/run/fnos-media-sync-status.json').read_text(encoding='utf-8'))
            return value.get('state', '') if isinstance(value, dict) else ''
        except (FileNotFoundError, OSError, ValueError):
            return ''

    def consume_staged(self):
        """Consume a callback-staged Compose exactly from a privileged poll."""
        try:
            with lock('privileged-reconcile.lock', timeout=0):
                staged_states = {'staged-docker-unavailable', 'staged-awaiting-platform-start'}
                if self.sync_state() not in staged_states:
                    return False
                # A package callback can stage a new authorization document
                # after its Server container has disappeared.  The privileged
                # status poll must leave that handoff staged until fnOS has
                # started or recreated the Server; bootstrapping a project
                # from a read-only status poll races the platform lifecycle
                # and makes the staged state impossible to observe.
                try:
                    server = self.container(SERVER)
                except (OSError, subprocess.TimeoutExpired, PermissionError):
                    self.status('staged-docker-unavailable')
                    return False
                if not server or not server.get('State', {}).get('Running'):
                    self.status('staged-awaiting-platform-start')
                    return False
                diagnostic('privileged-reconcile=consume-staged')
                stage('PRIVILEGED_RECONCILE')
                self.status('privileged-reconciling')
                try:
                    self.reconcile(lock_timeout=0)
                except SyncError as exc:
                    if str(exc) == 'synchronizer-busy':
                        self.status('staged-awaiting-platform-start')
                        return False
                    self.status('synchronization-failed-privileged-reconcile')
                    raise
                except Exception:
                    self.status('synchronization-failed-privileged-reconcile')
                    raise
                current = self.sync_state()
                if current in staged_states:
                    diagnostic('privileged-reconcile=deferred-target-unavailable state=' + current)
                    return False
                return True
        except SyncError as exc:
            if str(exc) == 'synchronizer-busy':
                return False
            raise

    def compose_args(self):
        return ('compose', '--env-file', '/dev/null', '-p', PROJECT, '--project-directory', self.app + '/docker', '-f', '-')

    def protect_existing_mounts(self, server, document):
        config = json.loads(self.docker(*self.compose_args(), 'config', '--format', 'json', document=document))
        # Bind sources are compared by physical path: fnOS may hand Compose an
        # alias of TRIM_PKGVAR/TRIM_APPDEST while this controller renders the
        # canonical path.  Any real change of a non-media mount is refused.
        def canonical(kind, source):
            return os.path.realpath(source) if kind == 'bind' and source else source
        expected = {v['target']: (v['type'], canonical(v['type'], v.get('source')), bool(v.get('read_only', False)))
                    for v in config['services'][SERVER].get('volumes', [])
                    if not v['target'].startswith(MEDIA_CONTAINER_ROOT + '/')
                    and v['target'] not in (MEDIA_STORAGE_CONTAINER_ROOT, BACKUP_STORAGE_CONTAINER_ROOT)}
        actual = {v['Destination']: (v['Type'], canonical(v['Type'], v.get('Source')), not v['RW'])
                  for v in server['Mounts']
                  if not v['Destination'].startswith(MEDIA_CONTAINER_ROOT + '/')
                  and v['Destination'] not in (MEDIA_STORAGE_CONTAINER_ROOT, BACKUP_STORAGE_CONTAINER_ROOT)
                  and v['Type'] != 'tmpfs'}
        if expected != actual:
            raise SyncError('non-media-mount-change-refused')

    def reconcile(self, allowed=lambda: True, steady_poll=False, lock_timeout=30, allow_env_paths=False):
        with self._reconcile_lock(timeout=lock_timeout):
            self._reconcile_unlocked(allowed=allowed, steady_poll=steady_poll, allow_env_paths=allow_env_paths)

    def _reconcile_unlocked(self, allowed=lambda: True, steady_poll=False, allow_env_paths=False):
        stage('LOAD_CONTEXT')
        # fnOS App Center owns the project: it creates, starts and recreates
        # every service from the packaged Compose. This controller only keeps
        # the Server's media mounts in line with the persisted authorization.
        # It never bootstraps the project, never recreates other services and
        # never adopts or removes containers it did not create.
        docker_unavailable = False
        try:
            server = self.container(SERVER)
        except (OSError, subprocess.TimeoutExpired):
            server, docker_unavailable = None, True
        except SyncError as exc:
            if str(exc) != 'docker-operation-failed':
                raise
            server, docker_unavailable = None, True
        own_running = bool(server and server['State']['Running'] and server['Config']['Image'] == self.image)
        # Validate the persistent data mount of any existing Server container
        # (current or previous release). /data is never switched here.
        if server:
            data = [m for m in server['Mounts'] if m['Destination'] == '/data']
            if len(data) != 1 or not self.data_mount_allowed(data[0]['Source']) or data[0]['Type'] != 'bind':
                raise SyncError('persistent-data-mount-mismatch')
            self._adopt_container_token(server)
        query_error = False
        prev_allow_env = getattr(self, '_allow_env_paths', False)
        self._allow_env_paths = bool(allow_env_paths)
        try:
            stage('RESOLVE_AUTH')
            paths = self.current_paths()
        except (SyncError, subprocess.TimeoutExpired, ValueError):
            paths, query_error = [], True
        finally:
            self._allow_env_paths = prev_allow_env
        if query_error:
            # Never replace active container mounts or compose definitions with empty
            # mounts when the authorization query transiently fails or times out.
            diagnostic('authorization-query-failed=preserving-existing-mounts')
            self.status('authorization-query-failed')
            return
        stage('RESOLVE_PATHS')
        paths = self.filter_existing_paths(paths)
        pending_storage_change = os.path.exists(os.path.join(self.var, 'run', STORAGE_SETTINGS_CHANGE_MARKER))
        pending_auth_change = os.path.exists(os.path.join(self.var, 'run', MEDIA_AUTH_CHANGE_MARKER))
        if (steady_poll and own_running and allowed()
                and self.sync_state() == 'synchronized'
                and not pending_storage_change
                and not pending_auth_change):
            try:
                candidate_storage = self.storage_mounts(paths, verify_host=False)
            except SyncError:
                candidate_storage = None
            if candidate_storage is not None and self.matches(server, paths, candidate_storage):
                document = render(self.template, paths, candidate_storage)
                stage('PREPARE_COMPOSE')
                stage('COMPOSE_CONFIG')
                atomic_if_changed(self.app + '/docker/docker-compose.yaml', document)
                self.status('synchronized')
                return
        storage = self.storage_mounts(paths, verify_host=True)
        document = render(self.template, paths, storage)
        stage('PREPARE_COMPOSE')
        if server and own_running and not self.matches(server, paths, storage):
            self.protect_existing_mounts(server, document)
        stage('COMPOSE_CONFIG')
        # Publish the rendered document where App Center reads the project
        # (resource path "docker"), skipping disk writes/fsync when unchanged
        # so idle NAS drives can spin down.
        atomic_if_changed(self.app + '/docker/docker-compose.yaml', document)
        # Authorization persistence belongs exclusively to query(). Keeping
        # Compose reconciliation read-only with respect to that state ensures
        # only an explicit successful empty official response can clear it.
        if not own_running or not allowed():
            # The platform has not (re)started the current Server yet, or
            # Docker is not reachable from this identity. Leave a staged
            # handoff for the running worker / privileged status poll.
            self.status('staged-docker-unavailable' if docker_unavailable else 'staged-awaiting-platform-start')
            return
        if self.matches(server, paths, storage):
            if pending_storage_change:
                self._clear_pending_storage_marker()
            if pending_auth_change:
                self._clear_pending_auth_marker()
            self.status('synchronized')
            return
        gateway = self.container(GATEWAY)
        if gateway and gateway['Config']['Image'] not in self.gateway_images:
            raise SyncError('unexpected-gateway-image')
        if not allowed():
            return
        stage('DOCKER_ACTION')
        self.status('synchronizing')
        # Compose can keep an existing container when only the rendered bind
        # source/RO flag changed.  Force recreation is deliberately limited to
        # this fixed Server service and is reached only after matches() proved
        # the running container differs from the desired media state.
        self.docker(*self.compose_args(), 'up', '-d', '--force-recreate', '--no-deps', '--no-build', '--pull', 'never', SERVER, document=document, timeout=90)
        if not allowed():
            return
        stage('HEALTH_CHECK')
        updated = self.container(SERVER)
        if not updated or not self.matches(updated, paths, storage):
            raise SyncError('actual-media-mount-mismatch')
        ready = False
        for _ in range(90):
            if not allowed():
                return
            try:
                self.docker('exec', updated['Id'], 'curl', '--max-time', '2', '--fail', '--silent', 'http://127.0.0.1:47831/health', timeout=4)
                ready = True
                break
            except SyncError:
                time.sleep(0.5)
        if not ready:
            raise SyncError('server-health-failed')
        if gateway and gateway['State']['Running']:
            if not allowed():
                return
            # Recreate the fixed Gateway after Server is healthy.  A HUP keeps
            # stale upstream/socket state after Docker assigns the recreated
            # Server a new container IP; force-recreate is still scoped to the
            # expected nginx service and never touches Edge or volumes.
            stage('GATEWAY_RECREATE')
            self.docker(*self.compose_args(), 'up', '-d', '--force-recreate', '--no-deps', '--no-build', '--pull', 'never', GATEWAY, document=document, timeout=90)
            for attempt in range(30):
                if not allowed():
                    return
                try:
                    refreshed = self.container(GATEWAY)
                    if (refreshed and refreshed['State']['Running'] and
                            unix_request(self.app + '/app.sock', '/app/localmediamanager/health')[0] == 200):
                        break
                except (OSError, http.client.HTTPException):
                    pass
                if attempt == 29:
                    raise SyncError('gateway-reconnect-failed')
                time.sleep(0.5)
        if pending_storage_change:
            self._clear_pending_storage_marker()
        if pending_auth_change:
            self._clear_pending_auth_marker()
        self.status('synchronized')


def server_running(controller):
    """Read-only: is any current-project Server container running?"""
    ids = controller.docker('ps', '-q', '--filter', 'label=com.docker.compose.project=' + PROJECT,
                            '--filter', 'label=com.docker.compose.service=' + SERVER,
                            '--filter', 'status=running').split()
    return bool(ids)


def generation():
    try:
        return pathlib.Path(CONTROL + '/enabled').read_text()
    except FileNotFoundError:
        return ''


def worker_image():
    try:
        return pathlib.Path(CONTROL + '/worker-image').read_text(encoding='utf-8').strip()
    except (FileNotFoundError, OSError):
        return ''


def release_template_matches(controller):
    """Return False when the packaged Compose template on disk declares a different release image."""
    template_path = SCRIPT.with_name('media-auth.compose.yaml')
    if not template_path.is_file():
        return True
    try:
        disk_image = template_service_image(trusted_file(template_path), SERVER)
    except (OSError, SyncError):
        return True
    return (not disk_image) or (disk_image == controller.image)


def worker_running():
    lock_path = CONTROL + '/worker.lock'
    try:
        fd = os.open(lock_path, os.O_RDONLY | os.O_NOFOLLOW)
    except (FileNotFoundError, OSError):
        return False
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        fcntl.flock(fd, fcntl.LOCK_UN)
        return False
    except BlockingIOError:
        return True
    finally:
        os.close(fd)


def request_worker_wake():
    atomic(CONTROL + '/wake', uuid.uuid4().hex, 0o600)


def consume_worker_wake():
    wake_path = CONTROL + '/wake'
    if not os.path.exists(wake_path):
        return False
    remove(wake_path)
    return True


def promote_storage_change(controller):
    """Turn the server-side settings marker into the exact staged handoff."""
    marker = os.path.join(os.environ.get('TRIM_PKGVAR', '/var/packages/localmediamanager'),
                          'run', 'storage-settings-change')
    if os.geteuid() != 0 or not os.path.exists(marker):
        return False
    try:
        os.unlink(marker)
    except FileNotFoundError:
        return False
    controller.status('staged-awaiting-platform-start')
    diagnostic('storage-settings-change=staged')
    return True


def promote_auth_change(controller):
    """Detect authorization drift in root status polls when synchronized."""
    if os.geteuid() != 0:
        return False
    pkgvar = os.environ.get('TRIM_PKGVAR', '/var/packages/localmediamanager')
    auth_marker = os.path.join(pkgvar, 'run', MEDIA_AUTH_CHANGE_MARKER)
    forced_wake = os.path.exists(auth_marker)
    state = controller.sync_state()
    if state != 'synchronized' and not (forced_wake and state.startswith('synchronization-failed-')):
        return False
    check_marker = CONTROL + '/last-status-auth-check'
    now = time.time()
    if not forced_wake:
        try:
            last_checked = float(pathlib.Path(check_marker).read_text(encoding='utf-8').strip())
            if 0 <= now - last_checked < STATUS_AUTH_POLL_SECONDS:
                return False
        except (FileNotFoundError, OSError, ValueError):
            pass
    try:
        with controller._reconcile_lock(timeout=0):
            state = controller.sync_state()
            if state != 'synchronized' and not (forced_wake and state.startswith('synchronization-failed-')):
                return False
            atomic(check_marker, '%.3f' % now, 0o600)
            try:
                server = controller.container(SERVER)
            except (OSError, subprocess.TimeoutExpired, SyncError):
                return False
            if (not server or not server.get('State', {}).get('Running')
                    or server.get('Config', {}).get('Image') != controller.image):
                return False
            controller._adopt_container_token(server)
            try:
                paths = controller.filter_existing_paths(controller.current_paths())
            except (SyncError, subprocess.TimeoutExpired, ValueError):
                return False
            if forced_wake:
                try:
                    os.unlink(auth_marker)
                except (FileNotFoundError, OSError):
                    pass
            actual_mounts = _container_media_mounts(server)
            expected_mounts = _expected_media_mounts(paths)
            query_warning = getattr(controller, '_last_query_warning', '') or ''
            if forced_wake and ('http=401' in query_warning or 'api_code=200004' in query_warning or 'missing-cred' in query_warning):
                woken_worker = False
                if worker_running():
                    request_worker_wake()
                    woken_worker = True
                diagnostic('auth-paths-change=token-unavailable forced=1 woke_worker=%d' % (1 if woken_worker else 0))
            if state == 'synchronized' and actual_mounts == expected_mounts:
                return False
            controller.status('staged-awaiting-platform-start')
            diagnostic('auth-paths-change=staged forced=%s actual=%d desired=%d' % (
                int(forced_wake), len(actual_mounts), len(expected_mounts)))
            return True
    except SyncError as exc:
        if str(exc) == 'synchronizer-busy':
            return False
        raise


def dispatch_scraper_deploy(pkgvar):
    """Non-blocking launch of optional root scraper deploy helper on explicit UI request."""
    if os.geteuid() != 0:
        return False
    run_dir = os.path.join(pkgvar, 'run')
    req_path = os.path.join(run_dir, 'scraper-deploy-request.json')
    if not os.path.exists(req_path):
        return False
    helper = SCRIPT.parent / 'scraper_deploy_controller.py'
    if not helper.is_file():
        return False
    trusted_file(helper)
    lock_path = os.path.join(run_dir, 'scraper-deploy.lock')
    try:
        fd = os.open(lock_path, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    except OSError:
        return False
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            fcntl.flock(fd, fcntl.LOCK_UN)
        except BlockingIOError:
            return False
    finally:
        os.close(fd)
    env = {k: v for k, v in os.environ.items()
           if k in {'PATH', 'TRIM_PKGVAR', 'TRIM_APPDEST', 'DOCKER_HOST', 'HOME'}}
    env['TRIM_PKGVAR'] = pkgvar
    try:
        os.makedirs(run_dir, mode=0o700, exist_ok=True)
        log_fd = os.open(os.path.join(run_dir, 'scraper-deploy-helper.log'),
                         os.O_WRONLY | os.O_CREAT | os.O_APPEND | os.O_NOFOLLOW, 0o600)
    except OSError:
        return False
    try:
        subprocess.Popen(['/usr/bin/python3', '-I', str(helper), 'process'], env=env, cwd='/',
                         stdin=subprocess.DEVNULL, stdout=log_fd, stderr=log_fd,
                         start_new_session=True, close_fds=True)
    except OSError:
        return False
    finally:
        os.close(log_fd)
    return True


def run(mode):
    global LOG_STAGES
    # status and daemon are polled continuously; their normal output must not
    # grow the persistent upgrade log. Failure paths still record diagnostics.
    LOG_STAGES = mode in {'refresh', 'start', 'stop'}
    stage('INIT')
    if mode == 'query':
        stage('RESOLVE_AUTH')
        print(json.dumps(query()))
        return 0
    configure_control()
    trusted_file(SCRIPT)
    os.makedirs(CONTROL, mode=0o700, exist_ok=True)
    info = os.lstat(CONTROL)
    expected_owner = 0 if os.geteuid() == 0 else os.geteuid()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != expected_owner or stat.S_IMODE(info.st_mode) != 0o700:
        raise SyncError('unsafe-control-directory')
    if LOG_STAGES:
        diagnostic('identity=euid=%s control=%s' % (os.geteuid(), CONTROL))
    controller = Controller()
    if mode == 'status':
        # fnOS status polling must stay read-only.  A status request must not
        # consume staged authorization or run the media API query: either can
        # fail transiently and make App Center hide an otherwise healthy app.
        # The package-user lifecycle and the root status consumer intentionally
        # use different protected runtime directories.  A package-user status
        # poll therefore cannot observe the root marker reliably; treating a
        # missing marker as stopped makes fnOS hide an otherwise healthy app.
        # Root status remains the authoritative Docker-backed check and the
        # only caller allowed to consume a staged authorization handoff.
        if os.geteuid() != 0:
            return 0
        # Locked baseline exception: a root status poll is the only reliable
        # consumer of an exact staged media-authorization handoff (the
        # callback may run before App Center starts the new Server). That
        # consumer only recreates the Server/Gateway for media mounts (never
        # the project, never images). Its outcome must never change what
        # status reports, so any failure is recorded and ignored here.
        try:
            promote_storage_change(controller)
            promote_auth_change(controller)
            controller.consume_staged()
        except Exception:
            diagnostic('status-staged-consume-failed stage=%s traceback=\n%s' % (STAGE, traceback.format_exc()))
        try:
            dispatch_scraper_deploy(controller.var)
        except Exception:
            diagnostic('status-scraper-dispatch-failed traceback=\n%s' % traceback.format_exc())
        return 0 if server_running(controller) else 3
    if mode == 'daemon':
        current = os.environ.pop('LMM_MEDIA_GENERATION')
        stop_requested = False

        def _handle_stop(_signum, _frame):
            nonlocal stop_requested
            stop_requested = True

        for sig in (signal.SIGTERM, signal.SIGINT):
            try:
                signal.signal(sig, _handle_stop)
            except (OSError, ValueError):
                pass
        with lock('worker.lock'):
            poll_index = 0
            pending_wake = False
            while not stop_requested and generation() == current:
                if not release_template_matches(controller):
                    diagnostic('daemon-exiting-release-changed')
                    return 0
                woken = consume_worker_wake() or pending_wake
                pending_wake = False
                try:
                    controller.reconcile(lambda: not stop_requested and generation() == current,
                                         steady_poll=(poll_index > 0 and not woken))
                except Exception:
                    diagnostic('stage=%s traceback=\n%s' % (STAGE, traceback.format_exc()))
                    # An update failure is terminal for this worker. No automatic
                    # rollback or retry loop that repeatedly recreates containers.
                    controller.status('synchronization-failed-restart-required')
                    return 1
                poll_index += 1
                for _ in range(POLL_SECONDS):
                    if stop_requested or generation() != current:
                        return 0
                    if os.geteuid() == 0:
                        try:
                            dispatch_scraper_deploy(controller.var)
                        except Exception:
                            pass
                    if (os.path.exists(CONTROL + '/wake')
                            or os.path.exists(os.path.join(controller.var, 'run', MEDIA_AUTH_CHANGE_MARKER))
                            or os.path.exists(os.path.join(controller.var, 'run', STORAGE_SETTINGS_CHANGE_MARKER))):
                        pending_wake = True
                        break
                    time.sleep(1.0)
        return 0
    with lock('lifecycle.lock'):
        active = bool(generation())
        same_release = worker_image() == controller.image
        if mode in {'start', 'refresh'} and not controller.env.get('TRIM_API_TOKEN') and active and worker_running() and same_release:
            if mode == 'refresh' and os.environ.get('TRIM_DATA_ACCESSIBLE_PATHS', '').strip():
                controller.reconcile(lambda: not os.path.exists(CONTROL + '/stopped'), allow_env_paths=True)
            request_worker_wake()
            diagnostic('worker-preserved-and-woken mode=%s' % mode)
            return 0
        remove(CONTROL + '/enabled')
        with lock('worker.lock'):
            if mode == 'stop':
                remove(CONTROL + '/wake')
                remove(CONTROL + '/worker-image')
                atomic(CONTROL + '/stopped', '1', 0o600)
                return 0
            if mode == 'start' or active:
                remove(CONTROL + '/stopped')
                remove(CONTROL + '/wake')
                if not controller.env.get('TRIM_API_TOKEN'):
                    try:
                        controller._adopt_container_token(controller.container(SERVER))
                    except (OSError, subprocess.TimeoutExpired, SyncError):
                        pass
                if mode == 'refresh' and os.environ.get('TRIM_DATA_ACCESSIBLE_PATHS', '').strip():
                    controller.reconcile(lambda: not os.path.exists(CONTROL + '/stopped'), allow_env_paths=True)
                current = uuid.uuid4().hex
                atomic(CONTROL + '/enabled', current, 0o600)
                atomic(CONTROL + '/worker-image', controller.image, 0o600)
                env = dict(controller.env, LMM_MEDIA_GENERATION=current)
                subprocess.Popen(['/usr/bin/python3', '-I', str(SCRIPT), 'daemon'], env=env, cwd='/',
                                 stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                 start_new_session=True, close_fds=True)
            elif mode == 'refresh':
                controller.reconcile(lambda: not os.path.exists(CONTROL + '/stopped'), allow_env_paths=True)
            else:
                raise SyncError('invalid-lifecycle-action')
    return 0


if __name__ == '__main__':
    try:
        if len(sys.argv) != 2 or sys.argv[1] not in {'start', 'stop', 'status', 'refresh', 'daemon', 'query'}:
            raise SyncError('invalid-lifecycle-action')
        sys.exit(run(sys.argv[1]))
    except Exception as exc:
        # Codes only: exception details may include API tokens or personal paths.
        diagnostic('LMM-UPGRADE-FAILED stage=%s rc=1 exception=%s\n%s' % (STAGE, str(exc), traceback.format_exc()))
        print(str(exc) if isinstance(exc, SyncError) else 'media-synchronization-failed', file=sys.stderr)
        if len(sys.argv) == 2 and sys.argv[1] == 'status':
            sys.exit(3)
        sys.exit(DATA_SAFETY_EXIT if str(exc) in DATA_SAFETY_ERRORS else 1)
