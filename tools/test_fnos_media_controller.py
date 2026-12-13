"""Linux native controller tests. Docker/API are mocked here; live Docker
ordering and proxy recovery are covered by the separate Compose experiment.
"""
import copy
import importlib.util
import io
import json
import os
import re
import sqlite3
import stat
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('media_controller', ROOT / 'fnos/cmd/media_auth_controller.py')
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)
TEMPLATE = (ROOT / 'fnos/cmd/media-auth.compose.yaml').read_text()


class DiagnosticLogRetentionTests(unittest.TestCase):
    def test_diagnostic_log_and_backup_remain_bounded(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / 'fnos-upgrade-diagnostic.log'
            path.write_bytes(b'legacy\n' * 1000)
            with patch.object(m, 'LOG_PATH', str(path)), \
                    patch.object(m, 'MAX_DIAGNOSTIC_LOG_BYTES', 256), \
                    patch.object(m, 'MAX_DIAGNOSTIC_ENTRY_BYTES', 80), \
                    patch.object(m, 'LOG_STAGES', True):
                for number in range(20):
                    m.diagnostic('entry-%02d %s' % (number, 'x' * 100))
                m.stage('COMPLETE')
            self.assertLessEqual(path.stat().st_size, 256)
            self.assertLessEqual(Path(str(path) + '.1').stat().st_size, 256)
            self.assertIn(b'stage=COMPLETE', path.read_bytes())


class FakeController(m.Controller):
    def __init__(self, root):
        self.app, self.var = str(root / 'app'), str(root / 'state')
        self.template = TEMPLATE
        self.image = re.search(r'    image: (ghcr.io/[^\n]+/localmediamanager-server:[0-9.]+)', TEMPLATE).group(1)
        self.gateway_images = {m.template_service_image(TEMPLATE, m.GATEWAY), 'nginx:1.27-alpine'}
        self.env = {'PATH': '/usr/bin:/bin', 'TRIM_API_TOKEN': 'test-token-never-persist'}
        self.paths, self.operations, self.states = [], [], []
        self.server = {'Id': 'server-old', 'State': {'Running': True}, 'Mounts': [
            {'Type': 'bind', 'Source': self.var + '/data', 'Destination': '/data', 'RW': True}],
            'Config': {'Image': self.image, 'Env': ['LMM_MEDIA_AUTHORIZED=0', 'LMM_LIBRARY_ROOTS=', 'LMM_FNOS_MEDIA_MOUNTS=', 'LMM_FNOS_STORAGE_MOUNTS=', 'LMM_IMAGE_ROOT=/data/MediaStorage', 'LMM_BACKUP_ROOT=/data/data/backups']}}
        self.gateway = {'Id': 'gateway-fixed', 'State': {'Running': True}, 'Config': {'Image': 'nginx:1.27-alpine'}}

    def current_paths(self):
        return self.paths

    def filter_existing_paths(self, paths):
        return paths

    def container(self, service):
        return copy.deepcopy(self.server if service == m.SERVER else self.gateway)

    def docker(self, *args, document=None, timeout=35):
        if args[0] == 'compose' and 'config' in args:
            return json.dumps({'services': {m.SERVER: {'volumes': [
                {'type': v['Type'], 'source': v['Source'], 'target': v['Destination'], 'read_only': not v['RW']}
                for v in self.server['Mounts']
                if not v['Destination'].startswith(m.MEDIA_CONTAINER_ROOT + '/')
                and v['Destination'] not in (m.MEDIA_STORAGE_CONTAINER_ROOT, m.BACKUP_STORAGE_CONTAINER_ROOT)]}}})
        self.operations.append((args, document))
        if args[0] == 'compose' and m.GATEWAY in args:
            self.gateway['Id'] = 'gateway-updated'
        elif args[0] == 'compose':
            if self.server is None:
                self.server = {'Id': 'server-created', 'State': {'Running': True}, 'Mounts': [
                    {'Type': 'bind', 'Source': self.var + '/data', 'Destination': '/data', 'RW': True}],
                    'Config': {'Image': self.image, 'Env': ['LMM_FNOS_STORAGE_MOUNTS=', 'LMM_IMAGE_ROOT=/data/MediaStorage', 'LMM_BACKUP_ROOT=/data/data/backups']}}
            self.server['Id'] = 'server-updated'
            self.server['State']['Running'] = True
            self.server['Mounts'] = [
                v for v in self.server['Mounts']
                if not v['Destination'].startswith(m.MEDIA_CONTAINER_ROOT + '/')
                and v['Destination'] not in (m.MEDIA_STORAGE_CONTAINER_ROOT, m.BACKUP_STORAGE_CONTAINER_ROOT)
            ]
            roots = []
            mapping = {}
            filtered_paths = self.filter_existing_paths(self.paths)
            for path in filtered_paths:
                target = m.MEDIA_CONTAINER_ROOT + '/' + m.hashlib.sha256(path.encode()).hexdigest()[:12]
                roots.append(target)
                mapping[path] = target
                self.server['Mounts'].append({'Type': 'bind', 'Source': path, 'Destination': target, 'RW': True})
            image_root = '/data/MediaStorage'
            backup_root = '/data/data/backups'
            storage_mapping = {}
            if document:
                for custom_target in (m.MEDIA_STORAGE_CONTAINER_ROOT, m.BACKUP_STORAGE_CONTAINER_ROOT):
                    match = re.search(
                        r"      - type: bind\n        source: '([^\n]*)'\n        target: " + re.escape(custom_target) + r"\n",
                        document,
                    )
                    if match:
                        unescaped = match.group(1).replace("''", "'").replace('$$', '$')
                        self.server['Mounts'].append({'Type': 'bind', 'Source': unescaped, 'Destination': custom_target, 'RW': True})
                        storage_mapping[unescaped] = custom_target
                image_match = re.search(r'^      LMM_IMAGE_ROOT: ([^\n]+)$', document, re.M)
                backup_match = re.search(r'^      LMM_BACKUP_ROOT: ([^\n]+)$', document, re.M)
                if image_match:
                    image_root = image_match.group(1).strip()
                if backup_match:
                    backup_root = backup_match.group(1).strip()
            self.server['Config']['Env'] = ['LMM_MEDIA_AUTHORIZED=' + ('1' if filtered_paths else '0'),
                                            'LMM_LIBRARY_ROOTS=' + ','.join(roots),
                                            'LMM_FNOS_MEDIA_MOUNTS=' + (json.dumps(mapping, separators=(',', ':')) if mapping else ''),
                                            'LMM_FNOS_STORAGE_MOUNTS=' + (json.dumps(storage_mapping, separators=(',', ':')) if storage_mapping else ''),
                                            'LMM_IMAGE_ROOT=' + image_root,
                                            'LMM_BACKUP_ROOT=' + backup_root]
        return ''

    def status(self, state):
        self.states.append(state)
        m.atomic(self.var + '/run/fnos-media-sync-status.json', json.dumps({'state': state}) + '\n')


class ControllerTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.c = FakeController(self.root)
        self.http = patch.object(m, 'unix_request', return_value=(200, b'ok'))
        self.http.start()

    def tearDown(self):
        self.http.stop()
        self.temp.cleanup()

    def response(self, paths):
        return json.dumps({'code': 0, 'data': {'paths': paths}})

    def test_parse_authorized_empty_and_multiple(self):
        self.assertEqual(m.parse_paths(200, self.response(['/media-root'])), ['/media-root'])
        self.assertEqual(m.parse_paths(200, self.response([])), [])
        self.assertEqual(m.parse_paths(200, self.response(['/two', '/one'])), ['/one', '/two'])

    def test_trusted_template_matches_release_template(self):
        # Single source: the trusted native template is a byte-identical copy
        # of the packaged Compose that fnOS App Center itself runs.
        self.assertEqual(TEMPLATE, (ROOT / 'fnos/app/docker/docker-compose.yaml').read_text())
        self.assertFalse((ROOT / 'fnos/app/docker/docker-compose.media-template.yaml').exists())
        self.assertEqual(TEMPLATE.count('      # LMM_MEDIA_VOLUME\n'), 1)
        self.assertEqual(TEMPLATE.count('      # LMM_STORAGE_VOLUMES\n'), 1)

    def test_all_runtime_images_pull_only_when_missing(self):
        files = [
            ROOT / 'fnos/app/docker/docker-compose.yaml',
            ROOT / 'fnos/cmd/media-auth.compose.yaml',
        ]
        # Core services only: Amane, MetaTube and the scraper proxy are
        # deployed independently and are not part of the LMM package.
        expected_services = {
            'localmediamanager-server',
            'localmediamanager-gateway-proxy',
            'localmediamanager-remote-edge',
        }
        for path in files:
            text = path.read_text()
            blocks = re.findall(
                r'(?ms)^  ([A-Za-z0-9_-]+):\s*\n(.*?)(?=^  [A-Za-z0-9_-]+:\s*$|^networks:\s*$|\Z)',
                text,
            )
            image_blocks = {
                name: body for name, body in blocks if re.search(r'(?m)^    image:', body)
            }
            with self.subTest(path=path.name):
                self.assertEqual(set(image_blocks), expected_services)
                for service, body in image_blocks.items():
                    with self.subTest(service=service):
                        self.assertRegex(body, r'(?m)^    pull_policy: never\s*$')
                for forbidden in ('LMM_PERSIST_ROOT', ':-/var/', '/vol1/', 'scraper-proxy', 'metatube',
                                  'amane', 'xray', ':latest', 'LMM_DOCKER_PROVIDER'):
                    self.assertNotIn(forbidden, text)
                self.assertEqual(text.count('${TRIM_PKGVAR:?TRIM_PKGVAR is required}/data:/data'), 1)

    def test_media_order_fixture_keeps_its_two_local_release_images(self):
        path = ROOT / 'tools/fixtures/fnos-media-order/docker-compose.media-template.yaml'
        text = path.read_text()
        self.assertEqual(text.count('pull_policy: missing'), 2)

    def test_malformed_and_non_success_are_not_authorization(self):
        for status, body in [(500, self.response(['/one'])), (200, '{}'), (200, 'bad'), (200, '{"code":true,"data":{"paths":[]}}')]:
            with self.subTest(body=body), self.assertRaises(m.SyncError):
                m.parse_paths(status, body)

    def test_reject_path_injection(self):
        for path in ['/', 'relative', '/one/../etc', '/one\nprivileged: true', '/one\x00', '/one:/two', 1]:
            with self.subTest(path=path), self.assertRaises(m.SyncError):
                m.parse_paths(200, self.response([path]))

    def test_yaml_and_compose_escaping(self):
        text = m.render(TEMPLATE, ["/media/'${HOME}"])
        self.assertIn("source: '/media/''$${HOME}'", text)
        self.assertIn('target: /media-roots/', text)

    def test_custom_storage_mounts_are_resolved_from_persisted_container_paths(self):
        authorized = Path(self.root / 'authorized')
        media = authorized / 'resources'
        backup = authorized / 'backups'
        media.mkdir(parents=True)
        backup.mkdir()
        host = str(authorized)
        stable = m.hashlib.sha256(host.encode('utf-8')).hexdigest()[:12]
        database = Path(self.c.var) / 'data' / 'data' / 'LocalMediaManager.db'
        database.parent.mkdir(parents=True)
        connection = sqlite3.connect(database)
        try:
            connection.execute('CREATE TABLE AppSettings(Key TEXT PRIMARY KEY, ValueJson TEXT NOT NULL)')
            connection.executemany('INSERT INTO AppSettings(Key,ValueJson) VALUES(?,?)', [
                ('mediaStorage.rootPath', json.dumps('/media-roots/' + stable + '/resources')),
                ('dataBackup.backupDirectory', json.dumps('/media-roots/' + stable + '/backups')),
            ])
            connection.commit()
        finally:
            connection.close()

        storage = self.c.storage_mounts([host])
        self.assertEqual(storage['media_source'], str(media.resolve()))
        self.assertEqual(storage['backup_source'], str(backup.resolve()))
        rendered = m.render(TEMPLATE, [host], storage)
        self.assertIn('target: /media-storage', rendered)
        self.assertIn('target: /backup-storage', rendered)
        self.assertIn('LMM_IMAGE_ROOT: /media-storage', rendered)
        self.assertIn('LMM_BACKUP_ROOT: /backup-storage', rendered)
        expected_storage_mounts = json.dumps({
            str(media.resolve()): '/media-storage',
            str(backup.resolve()): '/backup-storage',
        }, separators=(',', ':'))
        self.assertIn("LMM_FNOS_STORAGE_MOUNTS: '" + expected_storage_mounts + "'", rendered)
        self.assertIn('read_only: false', rendered)
        self.assertIn('create_host_path: false', rendered)
        self.c.paths = [host]
        self.c.reconcile()
        self.assertTrue(self.c.matches(self.c.server, self.c.paths, storage))

    def test_custom_storage_mounts_allow_authorized_root_itself(self):
        authorized = Path(self.root / 'authorized-root')
        authorized.mkdir(parents=True)
        host = str(authorized)
        stable = m.hashlib.sha256(host.encode('utf-8')).hexdigest()[:12]
        database = Path(self.c.var) / 'data' / 'data' / 'LocalMediaManager.db'
        database.parent.mkdir(parents=True)
        connection = sqlite3.connect(database)
        try:
            connection.execute('CREATE TABLE AppSettings(Key TEXT PRIMARY KEY, ValueJson TEXT NOT NULL)')
            connection.execute('INSERT INTO AppSettings(Key,ValueJson) VALUES(?,?)',
                               ('mediaStorage.rootPath', json.dumps('/media-roots/' + stable)))
            connection.commit()
        finally:
            connection.close()
        storage = self.c.storage_mounts([host])
        self.assertEqual(storage['media_source'], str(authorized.resolve()))

    def test_first_authorization_recreates_server_then_gateway(self):
        self.c.paths = ['/authorized']
        self.c.reconcile()
        self.assertTrue(self.c.matches(self.c.server, self.c.paths))
        self.assertEqual(self.c.operations[0][0], ('compose', '--env-file', '/dev/null', '-p', m.PROJECT,
            '--project-directory', self.c.app + '/docker', '-f', '-', 'up', '-d', '--force-recreate', '--no-deps',
            '--no-build', '--pull', 'never', m.SERVER))
        gateway_operation = next(operation for operation in self.c.operations if operation[0][-1:] == (m.GATEWAY,))
        self.assertEqual(gateway_operation[0], ('compose', '--env-file', '/dev/null', '-p', m.PROJECT,
            '--project-directory', self.c.app + '/docker', '-f', '-', 'up', '-d', '--force-recreate', '--no-deps',
            '--no-build', '--pull', 'never', m.GATEWAY))
        self.assertEqual(self.c.gateway['Id'], 'gateway-updated')
        self.assertNotIn('test-token-never-persist', (self.root / 'app/docker/docker-compose.yaml').read_text())

    def test_changed_and_revoked_authorization(self):
        for paths in [['/one'], ['/one', '/two'], ['/two'], []]:
            self.c.paths = paths
            self.c.reconcile()
            self.assertTrue(self.c.matches(self.c.server, paths))
        self.assertNotIn('target: /media-roots/', (self.root / 'app/docker/docker-compose.yaml').read_text())

    def test_unchanged_does_not_recreate_server_or_gateway(self):
        self.c.paths = ['/one']
        self.c.reconcile()
        self.c.operations.clear()
        self.c.reconcile()
        self.assertEqual(self.c.operations, [])

    def test_stopped_non_release_server_never_starts_server(self):
        self.c.paths = ['/one']
        self.c.server['State']['Running'] = False
        self.c.server['Config']['Image'] = 'unrelated:latest'
        self.c.reconcile()
        self.assertEqual(self.c.operations, [])

    def test_stopped_release_server_is_left_to_platform(self):
        # fnOS App Center owns starting/recreating the project; the
        # controller only stages the media document for the next handoff.
        self.c.paths = ['/one']
        self.c.server['State']['Running'] = False
        self.c.reconcile()
        self.assertFalse(self.c.server['State']['Running'])
        self.assertEqual(self.c.operations, [])
        self.assertEqual(self.c.states[-1], 'staged-awaiting-platform-start')
        self.assertIn("source: '/one'", (self.root / 'app/docker/docker-compose.yaml').read_text())

    def test_missing_server_never_bootstraps_project(self):
        self.c.paths = ['/one']
        self.c.server = None
        self.c.reconcile()
        self.assertIsNone(self.c.server)
        self.assertEqual(self.c.operations, [])
        self.assertEqual(self.c.states[-1], 'staged-awaiting-platform-start')

    def test_data_alias_is_accepted_by_physical_path(self):
        os.makedirs(self.c.var + '/data', exist_ok=True)
        alias = self.root / 'alias-pkgvar'
        os.symlink(self.c.var, alias)
        self.assertTrue(self.c.data_mount_allowed(str(alias) + '/data'))
        self.assertFalse(self.c.data_mount_allowed(str(self.root / 'other-root') + '/data'))
        self.c.server['Mounts'][0]['Source'] = str(alias) + '/data'
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertTrue(self.c.matches(self.c.server, ['/one']))

    def test_data_safety_errors_have_dedicated_exit_code(self):
        self.assertEqual(m.DATA_SAFETY_EXIT, 65)
        self.assertIn('persistent-data-mount-mismatch', m.DATA_SAFETY_ERRORS)
        self.assertIn('non-media-mount-change-refused', m.DATA_SAFETY_ERRORS)

    def test_data_mismatch_fails_before_docker_update(self):
        self.c.server['Mounts'][0]['Source'] = '/other-data'
        self.c.paths = ['/one']
        with self.assertRaises(m.SyncError):
            self.c.reconcile()
        self.assertEqual(self.c.operations, [])

    def test_other_version_is_left_to_platform(self):
        self.c.server['Config']['Image'] = 'unrelated:latest'
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertEqual(self.c.operations, [])

    def test_versioned_gateway_image_comes_from_template(self):
        gateway = m.template_service_image(TEMPLATE, m.GATEWAY)
        self.assertRegex(gateway, r'^ghcr\.io/xiaoxuan19911030-commits/localmediamanager-gateway:[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9]+)?$')
        self.assertEqual(gateway.rsplit(':', 1)[1], (ROOT / 'VERSION').read_text().strip())
        self.assertNotIn('image: nginx:', TEMPLATE)
        self.c.paths = ['/one']
        self.c.gateway['Config']['Image'] = gateway
        self.c.reconcile()
        self.assertTrue(self.c.matches(self.c.server, ['/one']))
        self.assertEqual(self.c.gateway['Id'], 'gateway-updated')

    def test_other_gateway_image_is_not_signalled(self):
        self.c.paths = ['/one']
        self.c.gateway['Config']['Image'] = 'other:latest'
        with self.assertRaises(m.SyncError):
            self.c.reconcile()
        self.assertEqual(self.c.operations, [])

    def test_untrusted_application_compose_is_not_executed(self):
        target = self.root / 'app/docker/docker-compose.yaml'
        target.parent.mkdir(parents=True)
        target.write_text('services: {evil: {privileged: true}}')
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertNotIn('privileged: true', self.c.operations[0][1])

    def test_atomic_replace_does_not_follow_file_symlink(self):
        victim = self.root / 'victim'
        victim.write_text('untouched')
        link = self.root / 'link'
        link.symlink_to(victim)
        m.atomic(str(link), 'new-value')
        self.assertEqual(victim.read_text(), 'untouched')
        self.assertFalse(link.is_symlink())

    def test_runtime_parent_symlink_is_rejected(self):
        victim = self.root / 'victim'
        victim.mkdir()
        (self.root / 'link').symlink_to(victim, target_is_directory=True)
        with self.assertRaises(OSError):
            m.atomic(str(self.root / 'link/output'), 'must-not-write')
        self.assertFalse((victim / 'output').exists())

    def test_lock_excludes_concurrent_updates(self):
        with patch.object(m, 'CONTROL', str(self.root)):
            with m.lock('worker.lock'):
                with self.assertRaises(m.SyncError):
                    with m.lock('worker.lock', timeout=0):
                        self.fail('double lock')

    def test_non_root_lifecycle_is_not_rejected_at_init(self):
        control = self.root.joinpath('control')
        control.mkdir()
        control.chmod(0o700)
        with (patch.object(m.os, 'geteuid', return_value=1000),
              patch.object(m, 'CONTROL', str(control)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m.os, 'lstat', return_value=type('Info', (), {'st_mode': 0o040700, 'st_uid': 1000})()),
              patch.object(m.subprocess, 'Popen')):
            self.assertEqual(m.run('start'), 0)

    def test_non_root_selects_package_runtime_control_directory(self):
        expected = self.root / 'pkgvar' / 'run' / 'media-auth-control'
        with (patch.object(m.os, 'geteuid', return_value=1000),
              patch.object(m, 'CONTROL', m.DEFAULT_CONTROL),
              patch.dict(m.os.environ, {'TRIM_PKGVAR': str(self.root / 'pkgvar')}, clear=False)):
            m.configure_control()
            self.assertEqual(Path(m.CONTROL), expected)

    def test_trusted_file_accepts_fnOS_package_owner_without_write_bits(self):
        path = self.root / 'native.py'
        path.write_text('ok')
        account = type('Account', (), {'pw_uid': 1000})()
        def lstat(item):
            mode = 0o100755 if item == path else 0o040755
            return type('Info', (), {'st_mode': mode, 'st_uid': 1000 if item == path else 0})()
        with patch.object(m.pwd, 'getpwnam', return_value=account), patch.object(Path, 'lstat', lstat):
            self.assertEqual(m.trusted_file(path), 'ok')

    def test_trusted_file_rejects_group_or_world_writable_native_code(self):
        path = self.root / 'native.py'
        path.write_text('ok')
        path.chmod(0o775)
        account = type('Account', (), {'pw_uid': 1000})()
        with patch.object(m.pwd, 'getpwnam', return_value=account), self.assertRaises(m.SyncError):
            m.trusted_file(path)

    def test_directory_component_falls_back_to_opath_for_fnOS_mount_root(self):
        calls = []
        def fake_open(part, flags, dir_fd=None):
            calls.append((part, flags, dir_fd))
            if len(calls) == 1:
                raise PermissionError(13, 'permission denied')
            return 42
        with patch.object(m.os, 'open', side_effect=fake_open):
            self.assertEqual(m.open_directory_component('vol1', 7), 42)
        self.assertEqual(calls[0][0], 'vol1')
        self.assertTrue(calls[1][1] & m.os.O_PATH)
        self.assertTrue(calls[1][1] & m.os.O_NOFOLLOW)

    def test_query_subprocess_inherits_lifecycle_identity_and_hides_token(self):
        result = type('Result', (), {'returncode': 0, 'stdout': '["/one"]'})()
        account = type('Account', (), {'pw_uid': 984, 'pw_gid': 979})()
        with patch.object(m.pwd, 'getpwnam', return_value=account), patch.object(m.subprocess, 'run', return_value=result) as call:
            self.assertEqual(m.Controller.current_paths(self.c), ['/one'])
            self.assertNotIn('user', call.call_args.kwargs)
            self.assertNotIn('group', call.call_args.kwargs)
            self.assertNotIn('extra_groups', call.call_args.kwargs)
            self.assertNotIn('cwd', call.call_args.kwargs)
            self.assertEqual(call.call_args.kwargs['env']['TRIM_PKGVAR'], self.c.var)
            self.assertNotIn('test-token-never-persist', ' '.join(call.call_args.args[0]))

    def test_official_query_success_persists_authorized_path(self):
        authorized = self.root / 'authorized'
        authorized.mkdir()
        state = self.root / 'state'
        response = self.response([str(authorized)])
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state), 'TRIM_API_TOKEN': 'token'}, clear=False),
              patch.object(m, 'unix_request', return_value=(200, response.encode()))):
            self.assertEqual(m.query(), [str(authorized)])
        self.assertEqual((state / 'run/fnos-authorized-media-paths').read_text(), str(authorized) + '\n')

    def test_query_writes_sanitized_auth_query_status_for_success_and_token_expired(self):
        state = self.root / 'state'
        authorized = '/vol1/1000/Secret Media'
        status_path = state / 'run/fnos-auth-query-status.json'
        secret = 'secret-token-status-test'
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state), 'TRIM_API_TOKEN': secret,
                                       'TRIM_DATA_ACCESSIBLE_PATHS': '', 'TRIM_DATA_SHARE_PATHS': ''}, clear=False),
              patch.object(m, 'unix_request', return_value=(200, self.response([authorized]).encode()))):
            self.assertEqual(m.query(), [authorized])
        payload = json.loads(status_path.read_text(encoding='utf-8'))
        self.assertIs(payload['ok'], True)
        self.assertEqual(payload['http'], 200)
        self.assertEqual(payload['apiCode'], 0)
        self.assertEqual(stat.S_IMODE(status_path.stat().st_mode) & 0o644, 0o644)
        content = status_path.read_text(encoding='utf-8')
        self.assertNotIn(secret, content)
        self.assertNotIn(authorized, content)

        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state), 'TRIM_API_TOKEN': secret,
                                       'TRIM_DATA_ACCESSIBLE_PATHS': '', 'TRIM_DATA_SHARE_PATHS': ''}, clear=False),
              patch.object(m, 'unix_request', return_value=(401, b'{"code":200004,"msg":"expired"}'))):
            self.assertEqual(m.query(), [authorized])
        payload = json.loads(status_path.read_text(encoding='utf-8'))
        self.assertIs(payload['ok'], False)
        self.assertEqual(payload['reason'], 'token-expired')
        self.assertEqual(payload['http'], 401)
        self.assertEqual(payload['apiCode'], 200004)
        content = status_path.read_text(encoding='utf-8')
        self.assertNotIn(secret, content)
        self.assertNotIn(authorized, content)

    def test_official_query_accepts_authorized_roots_not_visible_to_package_user(self):
        state = self.root / 'state'
        paths = ['/vol1/1000/one', '/vol3/1000/two', '/vol3/1000/three']
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state), 'TRIM_API_TOKEN': 'token'}, clear=False),
              patch.object(m, 'unix_request', return_value=(200, self.response(paths).encode())),
              patch.object(m.os.path, 'isdir', return_value=False),
              patch.object(m.os, 'access', return_value=False)):
            self.assertEqual(m.query(), sorted(paths))
        self.assertEqual((state / 'run/fnos-authorized-media-paths').read_text(), ''.join(path + '\n' for path in sorted(paths)))

    def test_multiple_roots_keep_stable_ids_across_order_delete_and_readd(self):
        roots = ['/vol1/1000/one', '/vol3/1000/two']
        self.c.paths = roots
        self.c.reconcile()
        first = {mount['Source']: mount['Destination'] for mount in self.c.server['Mounts'] if mount['Destination'].startswith(m.MEDIA_CONTAINER_ROOT + '/')}
        self.c.paths = [roots[1], '/vol3/1000/three', roots[0]]
        self.c.reconcile()
        second = {mount['Source']: mount['Destination'] for mount in self.c.server['Mounts'] if mount['Destination'].startswith(m.MEDIA_CONTAINER_ROOT + '/')}
        self.assertEqual(second[roots[0]], first[roots[0]])
        self.assertEqual(second[roots[1]], first[roots[1]])
        self.c.paths = ['/vol3/1000/three', roots[0]]
        self.c.reconcile()
        self.c.paths = [roots[1], roots[0], '/vol3/1000/three']
        self.c.reconcile()
        third = {mount['Source']: mount['Destination'] for mount in self.c.server['Mounts'] if mount['Destination'].startswith(m.MEDIA_CONTAINER_ROOT + '/')}
        self.assertEqual(third, second)

    def test_query_without_token_reads_persisted_path(self):
        authorized = self.root / 'authorized'
        state = self.root / 'state/run'
        state.mkdir(parents=True)
        (state / 'fnos-authorized-media-path').write_text(str(authorized) + '\n')
        with patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state.parent), 'TRIM_API_TOKEN': ''}, clear=False):
            self.assertEqual(m.query(), [str(authorized)])

    def test_temporary_query_failure_preserves_persisted_path(self):
        authorized = self.root / 'authorized'
        state = self.root / 'state/run'
        state.mkdir(parents=True)
        cache = state / 'fnos-authorized-media-paths'
        cache.write_text(str(authorized) + '\n')
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state.parent), 'TRIM_API_TOKEN': 'token'}, clear=False),
              patch.object(m, 'unix_request', side_effect=OSError('socket unavailable'))):
            self.assertEqual(m.query(), [str(authorized)])
        self.assertEqual(cache.read_text(), str(authorized) + '\n')

    def test_explicit_empty_query_clears_persisted_path(self):
        authorized = self.root / 'authorized'
        state = self.root / 'state/run'
        state.mkdir(parents=True)
        cache = state / 'fnos-authorized-media-paths'
        cache.write_text(str(authorized) + '\n')
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state.parent), 'TRIM_API_TOKEN': 'token'}, clear=False),
              patch.object(m, 'unix_request', return_value=(200, self.response([]).encode()))):
            self.assertEqual(m.query(), [])
        self.assertFalse(cache.exists())

    def test_official_query_change_replaces_persisted_path(self):
        old = self.root / 'old'
        new = self.root / 'new'
        new.mkdir()
        state = self.root / 'state/run'
        state.mkdir(parents=True)
        cache = state / 'fnos-authorized-media-paths'
        cache.write_text(str(old) + '\n')
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state.parent), 'TRIM_API_TOKEN': 'token'}, clear=False),
              patch.object(m, 'unix_request', return_value=(200, self.response([str(new)]).encode()))):
            self.assertEqual(m.query(), [str(new)])
        self.assertEqual(cache.read_text(), str(new) + '\n')

    def test_query_skips_cache_rewrite_when_authorized_paths_unchanged(self):
        authorized = self.root / 'authorized'
        changed = self.root / 'changed'
        authorized.mkdir()
        changed.mkdir()
        state = self.root / 'state'
        cache = state / 'run/fnos-authorized-media-paths'

        def cache_writes(atomic_write):
            # The auth-query status is a separate, intentionally refreshed file.
            return [call for call in atomic_write.call_args_list if call.args and call.args[0] == str(cache)]

        with patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state), 'TRIM_API_TOKEN': 'token'}, clear=False):
            with patch.object(m, 'unix_request', return_value=(200, self.response([str(authorized)]).encode())):
                self.assertEqual(m.query(), [str(authorized)])
            with (patch.object(m, 'unix_request', return_value=(200, self.response([str(authorized)]).encode())),
                  patch.object(m, 'atomic', wraps=m.atomic) as atomic_write):
                self.assertEqual(m.query(), [str(authorized)])
                self.assertEqual(cache_writes(atomic_write), [])
            with (patch.object(m, 'unix_request', return_value=(200, self.response([str(changed)]).encode())),
                  patch.object(m, 'atomic', wraps=m.atomic) as atomic_write):
                self.assertEqual(m.query(), [str(changed)])
                self.assertEqual(len(cache_writes(atomic_write)), 1)
            with patch.object(m, 'unix_request', return_value=(200, self.response([]).encode())):
                self.assertEqual(m.query(), [])
            self.assertFalse(cache.exists())

    def _setup_synchronized_custom_storage(self):
        authorized = self.root / 'authorized'
        media = authorized / 'resources'
        media_next = authorized / 'resources-next'
        backup = authorized / 'backups'
        other = self.root / 'authorized-two'
        media.mkdir(parents=True)
        media_next.mkdir(parents=True)
        backup.mkdir()
        other.mkdir()
        host = str(authorized)
        stable = m.hashlib.sha256(host.encode('utf-8')).hexdigest()[:12]
        database = Path(self.c.var) / 'data' / 'data' / 'LocalMediaManager.db'
        database.parent.mkdir(parents=True, exist_ok=True)
        connection = sqlite3.connect(database)
        try:
            connection.execute('CREATE TABLE IF NOT EXISTS AppSettings(Key TEXT PRIMARY KEY, ValueJson TEXT NOT NULL)')
            connection.executemany(
                'INSERT OR REPLACE INTO AppSettings(Key,ValueJson) VALUES(?,?)',
                [
                    ('mediaStorage.rootPath', json.dumps('/media-roots/' + stable + '/resources')),
                    ('dataBackup.backupDirectory', json.dumps('/media-roots/' + stable + '/backups')),
                ],
            )
            connection.commit()
        finally:
            connection.close()
        self.c.paths = [host]
        self.c.reconcile()
        self.c.operations.clear()
        return host, stable, database, media, media_next, backup, str(other)

    def test_steady_poll_reconcile_skips_host_storage_probing_when_already_synchronized(self):
        host, _stable, _db, media, _media_next, backup, _other = self._setup_synchronized_custom_storage()
        probed_realpath = []
        probed_isdir = []
        real_realpath = os.path.realpath
        real_isdir = os.path.isdir

        def spy_realpath(path):
            probed_realpath.append(str(path))
            return real_realpath(path)

        def spy_isdir(path):
            probed_isdir.append(str(path))
            return real_isdir(path)

        with (patch.object(m.os.path, 'realpath', side_effect=spy_realpath),
              patch.object(m.os.path, 'isdir', side_effect=spy_isdir),
              patch.object(m, 'atomic', wraps=m.atomic) as atomic_write):
            self.c.reconcile(steady_poll=True)

        hdd_paths = {host, str(media), str(backup), str(media.resolve()), str(backup.resolve())}
        self.assertEqual([p for p in probed_realpath if p in hdd_paths], [])
        self.assertEqual([p for p in probed_isdir if p in hdd_paths], [])
        self.assertEqual([c.args[0] for c in atomic_write.call_args_list if 'docker-compose.yaml' in c.args[0]], [])
        with patch.object(m, 'atomic', wraps=m.atomic) as status_atomic:
            m.Controller.status(self.c, 'synchronized')
            self.assertEqual(status_atomic.call_count, 0)
        self.assertEqual(self.c.operations, [])
        self.assertEqual(self.c.sync_state(), 'synchronized')

    def test_steady_poll_reconcile_validates_on_marker_setting_path_or_non_steady(self):
        host, stable, database, media, media_next, backup, other = self._setup_synchronized_custom_storage()
        real_realpath = os.path.realpath
        real_isdir = os.path.isdir

        # 1. Non-steady reconcile always validates custom host paths via realpath + isdir.
        probed_realpath, probed_isdir = [], []
        with (patch.object(m.os.path, 'realpath', side_effect=lambda p: probed_realpath.append(str(p)) or real_realpath(p)),
              patch.object(m.os.path, 'isdir', side_effect=lambda p: probed_isdir.append(str(p)) or real_isdir(p))):
            self.c.reconcile(steady_poll=False)
        self.assertIn(str(media), probed_realpath)
        self.assertIn(str(media.resolve()), probed_isdir)
        self.assertIn(str(backup.resolve()), probed_isdir)

        # 2. Pending storage-settings-change marker forces full validation even on steady_poll=True.
        marker = Path(self.c.var) / 'run' / 'storage-settings-change'
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text('pending\n')
        probed_realpath, probed_isdir = [], []
        with (patch.object(m.os.path, 'realpath', side_effect=lambda p: probed_realpath.append(str(p)) or real_realpath(p)),
              patch.object(m.os.path, 'isdir', side_effect=lambda p: probed_isdir.append(str(p)) or real_isdir(p))):
            self.c.reconcile(steady_poll=True)
        self.assertIn(str(media), probed_realpath)
        self.assertIn(str(media.resolve()), probed_isdir)
        self.assertFalse(marker.exists())

        # 3. Updating DB setting to another valid directory validates and recreates Server + Gateway.
        conn = sqlite3.connect(database)
        try:
            conn.execute('UPDATE AppSettings SET ValueJson = ? WHERE Key = ?',
                         (json.dumps('/media-roots/' + stable + '/resources-next'), 'mediaStorage.rootPath'))
            conn.commit()
        finally:
            conn.close()
        self.c.operations.clear()
        probed_realpath, probed_isdir = [], []
        with (patch.object(m.os.path, 'realpath', side_effect=lambda p: probed_realpath.append(str(p)) or real_realpath(p)),
              patch.object(m.os.path, 'isdir', side_effect=lambda p: probed_isdir.append(str(p)) or real_isdir(p))):
            self.c.reconcile(steady_poll=True)
        self.assertIn(str(media_next), probed_realpath)
        self.assertIn(str(media_next.resolve()), probed_isdir)
        self.assertEqual([op[0][-1] for op in self.c.operations if op[0][0] == 'compose'], [m.SERVER, m.GATEWAY])
        self.assertTrue(any(mt['Destination'] == m.MEDIA_STORAGE_CONTAINER_ROOT and mt['Source'] == str(media_next.resolve())
                            for mt in self.c.server['Mounts']))

        # 4. Updating DB setting to a non-existent directory fails existence check cleanly.
        conn = sqlite3.connect(database)
        try:
            conn.execute('UPDATE AppSettings SET ValueJson = ? WHERE Key = ?',
                         (json.dumps('/media-roots/' + stable + '/missing-dir'), 'mediaStorage.rootPath'))
            conn.commit()
        finally:
            conn.close()
        with self.assertRaisesRegex(m.SyncError, '^storage-directory-unavailable$'):
            self.c.reconcile(steady_poll=True)

        # Restore valid setting and confirm synchronized.
        conn = sqlite3.connect(database)
        try:
            conn.execute('UPDATE AppSettings SET ValueJson = ? WHERE Key = ?',
                         (json.dumps('/media-roots/' + stable + '/resources-next'), 'mediaStorage.rootPath'))
            conn.commit()
        finally:
            conn.close()

        # 5. Changing authorized paths forces full validation + Server/Gateway recreation.
        self.c.operations.clear()
        self.c.paths = sorted([host, other])
        probed_realpath, probed_isdir = [], []
        with (patch.object(m.os.path, 'realpath', side_effect=lambda p: probed_realpath.append(str(p)) or real_realpath(p)),
              patch.object(m.os.path, 'isdir', side_effect=lambda p: probed_isdir.append(str(p)) or real_isdir(p))):
            self.c.reconcile(steady_poll=True)
        self.assertIn(str(media_next), probed_realpath)
        self.assertIn(str(media_next.resolve()), probed_isdir)
        self.assertEqual([op[0][-1] for op in self.c.operations if op[0][0] == 'compose'], [m.SERVER, m.GATEWAY])

    def test_daemon_passes_steady_poll_after_initial_reconcile(self):
        (self.root / 'enabled').write_text('generation-one')
        seen = []

        def fake_reconcile(allowed=lambda: True, steady_poll=False):
            seen.append(steady_poll)
            if len(seen) >= 2:
                (self.root / 'enabled').unlink()

        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.dict(os.environ, {'LMM_MEDIA_GENERATION': 'generation-one'}),
              patch.object(m, 'POLL_SECONDS', 1),
              patch.object(m.time, 'sleep'),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(self.c, 'reconcile', side_effect=fake_reconcile)):
            self.assertEqual(m.run('daemon'), 0)
        self.assertEqual(seen, [False, True])

    def test_compose_inherits_host_localtime_for_core_services(self):
        for path in (ROOT / 'fnos/app/docker/docker-compose.yaml', ROOT / 'fnos/cmd/media-auth.compose.yaml'):
            text = path.read_text()
            blocks = re.findall(
                r'(?ms)^  ([A-Za-z0-9_-]+):\s*\n(.*?)(?=^  [A-Za-z0-9_-]+:\s*$|^networks:\s*$|\Z)',
                text,
            )
            by_service = {name: body for name, body in blocks}
            for service in ('localmediamanager-server', 'localmediamanager-gateway-proxy', 'localmediamanager-remote-edge'):
                with self.subTest(path=path.name, service=service):
                    self.assertIn(service, by_service)
                    self.assertRegex(by_service[service], r'(?m)^      - /etc/localtime:/etc/localtime:ro\s*$')
                    self.assertNotRegex(by_service[service], r'(?m)^      TZ:\s*Asia/Shanghai\s*$')

    def test_ambiguous_service_rejected(self):
        with patch.object(self.c, 'docker', return_value='one\ntwo\n'), self.assertRaises(m.SyncError):
            m.Controller.container(self.c, m.SERVER)

    def test_stale_server_container_is_ignored_when_current_image_is_unique(self):
        stale = {'Config': {'Image': 'ghcr.io/example/localmediamanager-server:1.9.7'}, 'State': {'Running': True}}
        current = copy.deepcopy(self.c.server)
        with patch.object(self.c, 'docker', side_effect=['stale\ncurrent\n', json.dumps([stale]), json.dumps([current])]):
            selected = m.Controller.container(self.c, m.SERVER)
        self.assertEqual(selected['Config']['Image'], self.c.image)

    def test_non_media_changes_refused(self):
        config = {'services': {m.SERVER: {'volumes': []}}}
        with patch.object(self.c, 'docker', return_value=json.dumps(config)), self.assertRaises(m.SyncError):
            self.c.protect_existing_mounts(self.c.server, TEMPLATE)

    def test_callback_stages_without_docker(self):
        self.c.paths = ['/one']
        with patch.object(self.c, 'container', side_effect=FileNotFoundError()):
            self.c.reconcile()
        self.assertEqual(self.c.states[-1], 'staged-docker-unavailable')
        self.assertIn("source: '/one'", (self.root / 'app/docker/docker-compose.yaml').read_text())
        self.assertEqual(self.c.operations, [])

    def test_privileged_status_consumes_staged_before_reading_container(self):
        self.c.paths = ['/one']
        with patch.object(self.c, 'container', side_effect=PermissionError('docker denied')):
            self.c.reconcile()
        self.assertEqual(self.c.sync_state(), 'staged-docker-unavailable')
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.object(m.os, 'lstat', return_value=type('Info', (), {'st_mode': 0o040700, 'st_uid': 0})()),
              patch.object(self.c, 'consume_staged') as consume,
              patch.object(m, 'server_running', return_value=True)):
            self.assertEqual(m.run('status'), 0)
        consume.assert_called_once()
        self.assertEqual(self.c.sync_state(), 'staged-docker-unavailable')

    def test_status_result_ignores_staged_consumer_failure(self):
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.object(m.os, 'lstat', return_value=type('Info', (), {'st_mode': 0o040700, 'st_uid': 0})()),
              patch.object(self.c, 'consume_staged', side_effect=m.SyncError('docker-operation-failed')),
              patch.object(m, 'server_running', return_value=True)):
            self.assertEqual(m.run('status'), 0)
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.object(m.os, 'lstat', return_value=type('Info', (), {'st_mode': 0o040700, 'st_uid': 0})()),
              patch.object(self.c, 'consume_staged', return_value=False),
              patch.object(m, 'server_running', return_value=False)):
            self.assertEqual(m.run('status'), 3)

    def test_privileged_docker_unavailable_remains_retryable(self):
        self.c.status('staged-docker-unavailable')
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(self.c, 'container', side_effect=PermissionError('docker denied'))):
            self.assertFalse(self.c.consume_staged())
        self.assertEqual(self.c.sync_state(), 'staged-docker-unavailable')

    def test_privileged_missing_target_defers_then_reconciles_once(self):
        ready_server = copy.deepcopy(self.c.server)
        self.c.server = None
        self.c.paths = ['/one']
        self.c.status('staged-awaiting-platform-start')
        with patch.object(m, 'CONTROL', str(self.root)):
            self.assertFalse(self.c.consume_staged())
            self.assertEqual(self.c.sync_state(), 'staged-awaiting-platform-start')
            self.c.server = ready_server
            self.assertTrue(self.c.consume_staged())
            self.assertEqual(self.c.sync_state(), 'synchronized')
            operation_count = len(self.c.operations)
            for _ in range(3):
                self.assertFalse(self.c.consume_staged())
            self.assertEqual(len(self.c.operations), operation_count)

    def test_privileged_real_reconcile_error_is_terminal(self):
        self.c.status('staged-awaiting-platform-start')
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(self.c, 'reconcile', side_effect=m.SyncError('docker-operation-failed')),
              self.assertRaisesRegex(m.SyncError, '^docker-operation-failed$')):
            self.c.consume_staged()
        self.assertEqual(self.c.sync_state(), 'synchronization-failed-privileged-reconcile')

    def test_non_root_status_does_not_consume_staged(self):
        self.c.status('staged-awaiting-platform-start')
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m.os, 'geteuid', return_value=984),
              patch.object(m.os, 'lstat', return_value=type('Info', (), {'st_mode': 0o040700, 'st_uid': 984})())):
            self.assertEqual(m.run('status'), 0)
        self.assertEqual(self.c.sync_state(), 'staged-awaiting-platform-start')
        self.assertEqual(self.c.operations, [])

    def test_query_failure_preserves_previous_authorization(self):
        cache = self.root / 'state/run/fnos-authorized-media-paths'
        cache.parent.mkdir(parents=True)
        cache.write_text('/one\n')
        self.c.paths = ['/one']
        self.c.reconcile()
        ops_before = len(self.c.operations)
        self.c.paths = []
        with patch.object(self.c, 'current_paths', side_effect=m.SyncError('missing-current-api-token')):
            self.c.reconcile()
        self.assertTrue(self.c.matches(self.c.server, ['/one']))
        self.assertEqual(len(self.c.operations), ops_before)
        self.assertEqual(cache.read_text(), '/one\n')
        self.assertEqual(self.c.states[-1], 'authorization-query-failed')

    def test_dollar_mount_is_escaped_and_control_char_selection_rejected(self):
        rendered = m.render(TEMPLATE, ['/vol1/Media$One'])
        self.assertIn("'/vol1/Media$$One'", rendered)
        self.assertIn('Media$$One', rendered)
        with self.assertRaisesRegex(m.SyncError, 'invalid-storage-selection'):
            m._storage_source_candidate('/media-roots/abc123def456/bad\x01dir', ['/vol1'])

    def test_reconcile_clears_pending_storage_marker_and_caches_storage_settings(self):
        marker = self.root / 'state/run/storage-settings-change'
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text('1\n')
        db_dir = self.root / 'state/data/data'
        db_dir.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(db_dir / 'LocalMediaManager.db')
        try:
            conn.execute('CREATE TABLE AppSettings(Key TEXT PRIMARY KEY, ValueJson TEXT)')
            conn.commit()
        finally:
            conn.close()
        first = self.c.storage_settings()
        with patch.object(m.sqlite3, 'connect', side_effect=AssertionError('should use mtime cache')):
            second = self.c.storage_settings()
        self.assertEqual(first, second)
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertFalse(marker.exists())

    def test_reconcile_never_writes_or_clears_authorization_state(self):
        cache = self.root / 'state/run/fnos-authorized-media-paths'
        cache.parent.mkdir(parents=True)
        cache.write_text('/official\n')
        for paths in [['/changed-outside-query'], []]:
            self.c.paths = paths
            self.c.reconcile()
            self.assertEqual(cache.read_text(), '/official\n')

    def test_query_user_cannot_be_root(self):
        account = type('Account', (), {'pw_uid': 0})()
        with patch.object(m.pwd, 'getpwnam', return_value=account), self.assertRaises(m.SyncError):
            m.Controller.current_paths(self.c)

    def test_lifecycle_start_refresh_and_stop(self):
        with patch.object(m, 'CONTROL', str(self.root)), patch.object(m, 'Controller', return_value=self.c), patch.object(m, 'trusted_file', return_value=TEMPLATE), patch.object(m.subprocess, 'Popen') as spawn:
            self.assertEqual(m.run('start'), 0)
            first = m.generation()
            self.assertTrue(first)
            self.assertEqual(m.run('refresh'), 0)
            self.assertNotEqual(m.generation(), first)
            self.assertEqual(spawn.call_count, 2)
            self.assertEqual(set(spawn.call_args.kwargs['env']), set(self.c.env) | {'LMM_MEDIA_GENERATION'})
            self.assertEqual(m.run('stop'), 0)
            self.assertEqual(m.generation(), '')
            self.assertTrue((self.root / 'stopped').exists())
            self.c.paths = ['/one']
            m.run('refresh')
            self.assertEqual(self.c.operations, [])

    def test_worker_failure_does_not_loop_recreate(self):
        (self.root / 'enabled').write_text('generation-one')
        with patch.object(m, 'CONTROL', str(self.root)), patch.dict(os.environ, {'LMM_MEDIA_GENERATION': 'generation-one'}), patch.object(m, 'Controller', return_value=self.c), patch.object(m, 'trusted_file', return_value=TEMPLATE), patch.object(self.c, 'reconcile', side_effect=m.SyncError('failed')) as reconcile:
            self.assertEqual(m.run('daemon'), 1)
            self.assertEqual(reconcile.call_count, 1)
            self.assertEqual(self.c.states[-1], 'synchronization-failed-restart-required')

    def test_native_refresh_replaces_worker_token_without_persisting(self):
        with patch.object(m, 'CONTROL', str(self.root)), patch.object(m, 'Controller', return_value=self.c), patch.object(m, 'trusted_file', return_value=TEMPLATE), patch.object(m.subprocess, 'Popen') as spawn:
            m.run('start')
            old_generation = m.generation()
            self.c.env['TRIM_API_TOKEN'] = 'rotated-fixture-token'
            m.run('refresh')
            self.assertNotEqual(old_generation, m.generation())
            self.assertEqual(spawn.call_args.kwargs['env']['TRIM_API_TOKEN'], 'rotated-fixture-token')
            for path in self.root.iterdir():
                if path.is_file():
                    self.assertNotIn('rotated-fixture-token', path.read_text())
            m.run('stop')

    def test_docker_errors_are_redacted(self):
        result = type('Result', (), {'returncode': 1, 'stdout': '', 'stderr': 'secret-value'})()
        with patch.object(m.subprocess, 'run', return_value=result):
            with self.assertRaisesRegex(m.SyncError, '^docker-operation-failed$'):
                m.Controller.docker(self.c, 'ps')

    def test_polled_docker_success_does_not_append_output_and_failure_is_bounded(self):
        log = self.root / 'upgrade.log'
        success = type('Result', (), {'returncode': 0, 'stdout': 'private-output' * 10000, 'stderr': ''})()
        failure = type('Result', (), {'returncode': 1, 'stdout': '',
                                      'stderr': 'x' * 10000 + ' token=private-token'})()
        with patch.object(m, 'LOG_PATH', str(log)), patch.object(m.subprocess, 'run', return_value=success):
            self.assertEqual(m.Controller.docker(self.c, 'ps'), success.stdout)
        self.assertFalse(log.exists())
        with patch.object(m, 'LOG_PATH', str(log)), patch.object(m.subprocess, 'run', return_value=failure):
            with self.assertRaisesRegex(m.SyncError, '^docker-operation-failed$'):
                m.Controller.docker(self.c, 'ps')
        recorded = log.read_text()
        self.assertLess(len(recorded), 2300)
        self.assertNotIn('private-token', recorded)

    def test_upgrade_callback_starts_reconciler_and_uses_lf_line_endings(self):
        callback = ROOT / 'fnos/cmd/upgrade_callback'
        raw = callback.read_bytes()
        self.assertNotIn(b'\r', raw)
        text = raw.decode('utf-8')
        self.assertIn('media_auth_controller.py" start', text)

    def test_query_falls_back_to_nonempty_accessible_paths_without_token_and_preserves_cache_on_empty(self):
        state = self.root / 'state'
        media = self.root / 'movies'
        shows = self.root / 'shows'
        share = self.root / 'vol2/@appshare/localmediamanager'
        stderr = io.StringIO()
        with (patch.dict(m.os.environ, {
                'TRIM_PKGVAR': str(state),
                'TRIM_API_TOKEN': '',
                'TRIM_DATA_SHARE_PATHS': str(share),
                'TRIM_DATA_ACCESSIBLE_PATHS': f'{share}:{shows}:{media}',
              }, clear=False),
              patch.object(m.sys, 'stderr', stderr)):
            result = m.query()
        self.assertEqual(result, sorted([str(media), str(shows)]))
        self.assertEqual((state / 'run/fnos-authorized-media-paths').read_text(), ''.join(p + '\n' for p in sorted([str(media), str(shows)])))
        self.assertIn('auth-query-fallback reason=missing-cred source=env-paths count=2', stderr.getvalue())
        self.assertNotIn(str(media), stderr.getvalue())

        stderr_empty = io.StringIO()
        with (patch.dict(m.os.environ, {
                'TRIM_PKGVAR': str(state),
                'TRIM_API_TOKEN': '',
                'TRIM_DATA_ACCESSIBLE_PATHS': '',
              }, clear=False),
              patch.object(m.sys, 'stderr', stderr_empty)):
            cached = m.query()
        self.assertEqual(cached, sorted([str(media), str(shows)]))
        self.assertIn('auth-query-fallback reason=missing-cred source=cache', stderr_empty.getvalue())

    def test_query_api_error_emits_redacted_diagnostic_without_token_or_paths(self):
        state = self.root / 'state/run'
        state.mkdir(parents=True)
        (state / 'fnos-authorized-media-paths').write_text('/vol1/1000/Cached\n')
        stderr = io.StringIO()
        with (patch.dict(m.os.environ, {'TRIM_PKGVAR': str(state.parent), 'TRIM_API_TOKEN': 'secret-token-xyz'}, clear=False),
              patch.object(m, 'unix_request', return_value=(403, b'{"code":200003,"msg":"secret /vol1/1000/Cached"}')),
              patch.object(m.sys, 'stderr', stderr)):
            self.assertEqual(m.query(), ['/vol1/1000/Cached'])
        self.assertIn('auth-query-fallback reason=api-error http=403 api_code=200003', stderr.getvalue())
        self.assertNotIn('secret-token-xyz', stderr.getvalue())
        self.assertNotIn('/vol1/1000/Cached', stderr.getvalue())

    def test_reconcile_adopts_container_api_token_in_memory_without_writing_compose(self):
        self.c.env['TRIM_API_TOKEN'] = ''
        self.c.server['Config']['Env'].append('TRIM_API_TOKEN=adopted-secret-token')
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertEqual(self.c.env['TRIM_API_TOKEN'], 'adopted-secret-token')
        self.assertTrue(self.c.matches(self.c.server, ['/one']))
        self.assertNotIn('adopted-secret-token', (self.root / 'app/docker/docker-compose.yaml').read_text())

    def test_tokenless_refresh_and_start_preserve_running_worker_and_request_wake(self):
        (self.root / 'enabled').write_text('live-generation')
        (self.root / 'worker-image').write_text(self.c.image)
        self.c.env['TRIM_API_TOKEN'] = ''
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m, 'worker_running', return_value=True),
              patch.object(self.c, 'reconcile') as reconcile_call,
              patch.object(m.subprocess, 'Popen') as spawn):
            self.assertEqual(m.run('refresh'), 0)
            self.assertEqual(m.run('start'), 0)
            self.assertEqual(spawn.call_count, 0)
            self.assertEqual(m.generation(), 'live-generation')
            self.assertTrue((self.root / 'wake').exists())
            self.assertEqual(reconcile_call.call_count, 0)

            with patch.dict(m.os.environ, {'TRIM_DATA_ACCESSIBLE_PATHS': '/vol1/1000/Media'}, clear=False):
                self.assertEqual(m.run('refresh'), 0)
            reconcile_call.assert_called_once()
            self.assertTrue(reconcile_call.call_args.kwargs.get('allow_env_paths'))
            self.assertEqual(spawn.call_count, 0)

            self.c.env['TRIM_API_TOKEN'] = 'fresh-token'
            self.assertEqual(m.run('refresh'), 0)
            self.assertEqual(spawn.call_count, 1)
            self.assertNotEqual(m.generation(), 'live-generation')

    def test_daemon_wakes_immediately_on_wake_marker_and_runs_non_steady_reconcile(self):
        (self.root / 'enabled').write_text('generation-wake')
        seen = []

        def fake_reconcile(allowed=lambda: True, steady_poll=False):
            seen.append(steady_poll)
            if len(seen) == 1:
                m.request_worker_wake()
            else:
                (self.root / 'enabled').unlink()

        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.dict(os.environ, {'LMM_MEDIA_GENERATION': 'generation-wake'}),
              patch.object(m, 'POLL_SECONDS', 60),
              patch.object(m.time, 'sleep', side_effect=AssertionError('should not sleep when wake marker is set')),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(self.c, 'reconcile', side_effect=fake_reconcile)):
            self.assertEqual(m.run('daemon'), 0)
        self.assertEqual(seen, [False, False])
        self.assertFalse((self.root / 'wake').exists())

    def test_promote_auth_change_detects_drift_rate_limits_and_respects_terminal_state(self):
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertEqual(self.c.sync_state(), 'synchronized')
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m.os, 'geteuid', return_value=0)):
            with patch.object(m.time, 'time', return_value=1000.0):
                self.assertFalse(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'synchronized')
                self.c.paths = ['/two']
                self.assertFalse(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'synchronized')
            with patch.object(m.time, 'time', return_value=1000.0 + m.STATUS_AUTH_POLL_SECONDS):
                self.assertTrue(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'staged-awaiting-platform-start')
            self.c.status('synchronization-failed-privileged-reconcile')
            with patch.object(self.c, 'current_paths', side_effect=AssertionError('must not poll terminal failure')):
                with patch.object(m.time, 'time', return_value=2000.0):
                    self.assertFalse(m.promote_auth_change(self.c))
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m.os, 'geteuid', return_value=984),
              patch.object(self.c, 'current_paths', side_effect=AssertionError('must not poll non-root'))):
            self.c.status('synchronized')
            self.assertFalse(m.promote_auth_change(self.c))

    def test_media_auth_change_marker_bypasses_status_rate_limit_and_wakes_daemon(self):
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertEqual(self.c.sync_state(), 'synchronized')
        run_dir = Path(self.c.var) / 'run'
        run_dir.mkdir(parents=True, exist_ok=True)
        marker = run_dir / m.MEDIA_AUTH_CHANGE_MARKER
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.dict(os.environ, {'TRIM_PKGVAR': self.c.var})):
            with patch.object(m.time, 'time', return_value=1000.0):
                self.assertFalse(m.promote_auth_change(self.c))
                self.c.paths = ['/two']
                marker.write_text('2026-11-30T12:00:00Z', encoding='utf-8')
            with patch.object(m.time, 'time', return_value=1001.0):
                self.assertTrue(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'staged-awaiting-platform-start')
                self.assertFalse(marker.exists())

    def test_promote_auth_change_wakes_running_daemon_when_forced_poll_hits_401(self):
        self.c.paths = ['/one']
        self.c.reconcile()
        self.assertEqual(self.c.sync_state(), 'synchronized')
        run_dir = Path(self.c.var) / 'run'
        run_dir.mkdir(parents=True, exist_ok=True)
        marker = run_dir / m.MEDIA_AUTH_CHANGE_MARKER
        marker.write_text('2026-12-04T00:00:00Z', encoding='utf-8')
        self.c._last_query_warning = 'auth-query-fallback reason=api-error http=401 api_code=200004'
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.dict(os.environ, {'TRIM_PKGVAR': self.c.var}),
              patch.object(m, 'worker_running', return_value=True),
              patch.object(m, 'request_worker_wake') as wake,
              patch.object(m, 'diagnostic') as diagnostic):
            self.assertFalse(m.promote_auth_change(self.c))
        wake.assert_called_once()
        diagnostic.assert_any_call('auth-paths-change=token-unavailable forced=1 woke_worker=1')
        self.assertFalse(marker.exists())

    def test_dispatch_scraper_deploy_only_spawns_detached_helper_for_root_when_requested(self):
        run_dir = Path(self.c.var) / 'run'
        run_dir.mkdir(parents=True, exist_ok=True)
        req = run_dir / 'scraper-deploy-request.json'
        req.write_text('{"action":"deploy"}', encoding='utf-8')
        helper = ROOT / 'fnos/cmd/scraper_deploy_controller.py'
        with (patch.object(m, 'trusted_file', return_value=''),
              patch.object(m.subprocess, 'Popen') as popen):
            with patch.object(m.os, 'geteuid', return_value=984):
                self.assertFalse(m.dispatch_scraper_deploy(self.c.var))
                self.assertEqual(popen.call_count, 0)
            with patch.object(m.os, 'geteuid', return_value=0):
                self.assertTrue(m.dispatch_scraper_deploy(self.c.var))
                self.assertEqual(popen.call_count, 1)
                self.assertEqual(popen.call_args[0][0], ['/usr/bin/python3', '-I', str(helper), 'process'])

    def test_reconcile_skips_missing_host_paths_as_root_without_leaking_paths(self):
        valid_dir = self.root / 'valid_media'
        valid_dir.mkdir(parents=True, exist_ok=True)
        missing_dir = self.root / 'secret_deleted_folder'

        class RealFilterController(FakeController):
            def filter_existing_paths(self, paths):
                return m.Controller.filter_existing_paths(self, paths)

        controller = RealFilterController(self.root)
        controller.paths = [str(valid_dir), str(missing_dir)]
        diag_log = self.root / 'diag.log'
        with (patch.object(m.os, 'geteuid', return_value=0),
              patch.object(m, 'LOG_PATH', str(diag_log))):
            controller.reconcile()
            self.assertEqual(controller.sync_state(), 'synchronized')
            compose_text = (self.root / 'app/docker/docker-compose.yaml').read_text(encoding='utf-8')
            self.assertIn(str(valid_dir), compose_text)
            self.assertNotIn('secret_deleted_folder', compose_text)
            self.assertTrue(controller.matches(controller.server, [str(valid_dir)]))
            diag_text = diag_log.read_text(encoding='utf-8')
            self.assertIn('skipping-missing-authorized-paths count=1 remaining=1', diag_text)
            self.assertNotIn('secret_deleted_folder', diag_text)

        with patch.object(m.os, 'geteuid', return_value=984):
            self.assertEqual(
                m.Controller.filter_existing_paths(controller, [str(valid_dir), str(missing_dir)]),
                [str(valid_dir), str(missing_dir)],
            )

    def test_promote_auth_change_recovers_from_failed_state_only_with_explicit_marker(self):
        self.c.paths = ['/one']
        self.c.reconcile()
        self.c.status('synchronization-failed-restart-required')
        run_dir = Path(self.c.var) / 'run'
        run_dir.mkdir(parents=True, exist_ok=True)
        marker = run_dir / m.MEDIA_AUTH_CHANGE_MARKER
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m.os, 'geteuid', return_value=0),
              patch.dict(os.environ, {'TRIM_PKGVAR': self.c.var})):
            with patch.object(m.time, 'time', return_value=1000.0):
                self.assertFalse(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'synchronization-failed-restart-required')
                marker.write_text('2026-12-04T00:00:00Z', encoding='utf-8')
                self.assertTrue(m.promote_auth_change(self.c))
                self.assertEqual(self.c.sync_state(), 'staged-awaiting-platform-start')
                self.assertFalse(marker.exists())

    def test_refresh_replaces_stale_or_dead_worker_and_applies_env_paths(self):
        (self.root / 'enabled').write_text('old-generation')
        (self.root / 'worker-image').write_text('ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:3.3.3')
        self.c.env['TRIM_API_TOKEN'] = ''
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m, 'worker_running', return_value=True),
              patch.object(m.subprocess, 'Popen') as spawn):
            self.assertEqual(m.run('start'), 0)
            self.assertEqual(spawn.call_count, 1)
            self.assertNotEqual(m.generation(), 'old-generation')
            self.assertEqual((self.root / 'worker-image').read_text(encoding='utf-8').strip(), self.c.image)

        (self.root / 'worker-image').unlink()
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=TEMPLATE),
              patch.object(m, 'worker_running', return_value=False),
              patch.object(self.c, 'reconcile') as reconcile_call,
              patch.object(m.subprocess, 'Popen') as spawn,
              patch.dict(m.os.environ, {'TRIM_DATA_ACCESSIBLE_PATHS': '/vol1/1000/Media'}, clear=False)):
            self.assertEqual(m.run('refresh'), 0)
            reconcile_call.assert_called_once()
            self.assertTrue(reconcile_call.call_args.kwargs.get('allow_env_paths'))
            self.assertEqual(spawn.call_count, 1)
            self.assertEqual((self.root / 'worker-image').read_text(encoding='utf-8').strip(), self.c.image)

    def test_daemon_exits_cleanly_when_on_disk_release_template_changes(self):
        (self.root / 'enabled').write_text('generation-old')
        newer_template = TEMPLATE.replace(
            self.c.image,
            'ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:9.9.9',
        )
        with (patch.object(m, 'CONTROL', str(self.root)),
              patch.dict(os.environ, {'LMM_MEDIA_GENERATION': 'generation-old'}),
              patch.object(m, 'Controller', return_value=self.c),
              patch.object(m, 'trusted_file', return_value=newer_template),
              patch.object(self.c, 'reconcile') as reconcile_call):
            self.assertEqual(m.run('daemon'), 0)
            self.assertEqual(reconcile_call.call_count, 0)


class NoProjectOwnershipTests(unittest.TestCase):
    """fnOS App Center owns the Compose project; the controller never adopts,
    removes or bootstraps containers and never touches images."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.c = FakeController(self.root)

    def tearDown(self):
        self.temp.cleanup()

    def test_controller_has_no_takeover_or_bootstrap_paths(self):
        for name in ('unmanaged_server', 'takeover_unmanaged_server'):
            self.assertFalse(hasattr(m.Controller, name), name)
        source = (ROOT / 'fnos/cmd/media_auth_controller.py').read_text()
        for forbidden in ("'rm'", "'pull'", "'load'", "DOCKER_PROJECT_BOOTSTRAP", 'LMM_PERSIST_ROOT', 'persist-root'):
            self.assertNotIn(forbidden, source)

    def test_no_container_removal_or_project_up_in_any_state(self):
        scenarios = [
            lambda c: setattr(c, 'server', None),
            lambda c: c.server['State'].update(Running=False),
            lambda c: c.server['Config'].update(Image='older:1.0.0'),
        ]
        for prepare in scenarios:
            c = FakeController(self.root)
            prepare(c)
            c.paths = ['/one']
            c.reconcile()
            for args, _ in c.operations:
                self.assertNotIn('rm', args)
                if args[0] == 'compose' and 'up' in args:
                    self.assertIn('--no-deps', args)

    def test_lifecycle_scripts_do_not_prepare_images(self):
        cmd = ROOT / 'fnos/cmd'
        self.assertFalse((cmd / 'image_update_controller.py').exists())
        self.assertFalse((cmd / 'lifecycle_preflight.py').exists())
        for name in ('main', 'install_init', 'upgrade_init', 'install_callback', 'upgrade_callback', 'config_callback'):
            text = (cmd / name).read_text()
            for forbidden in ('image_update_controller', 'lifecycle_preflight', 'docker load', 'docker pull', 'compose up'):
                self.assertNotIn(forbidden, text, name)


if __name__ == '__main__':
    unittest.main(verbosity=2)
