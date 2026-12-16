"""Unit tests for the isolated fnOS lmm-scraper deploy controller (Amane + MetaTube + legacy Javinizer auto-cleanup)."""
import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('scraper_deploy', ROOT / 'fnos/cmd/scraper_deploy_controller.py')
s = importlib.util.module_from_spec(spec)
spec.loader.exec_module(s)


class ScraperDeployValidationTests(unittest.TestCase):
    def test_validate_proxy_url_accepts_http_https_and_rejects_injection(self):
        self.assertEqual(s.validate_proxy_url('  '), '')
        self.assertEqual(s.validate_proxy_url('http://192.168.1.50:7890'), 'http://192.168.1.50:7890')
        self.assertEqual(s.validate_proxy_url('https://proxy.local:8443'), 'https://proxy.local:8443')
        for bad in (
            'socks5://127.0.0.1:7890',
            'http://127.0.0.1:7890;rm -rf /',
            'http://127.0.0.1:7890\nEVIL=1',
            'http://127.0.0.1:7890"test',
            '192.168.1.50:7890',
        ):
            with self.assertRaises(s.ScraperError):
                s.validate_proxy_url(bad)

    def test_validate_request_checks_action_ports_and_distinctness(self):
        valid = s.validate_request({
            'action': 'deploy',
            'requestId': 'req-123',
            'amanePort': 18086,
            'metaTubePort': 8080,
            'proxyUrl': 'http://192.168.1.50:7890',
        })
        self.assertEqual(valid['action'], 'deploy')
        self.assertEqual(valid['amanePort'], 18086)
        self.assertEqual(valid['metaTubePort'], 8080)

        with self.assertRaises(s.ScraperError):
            s.validate_request({'action': 'exec', 'requestId': 'r1'})
        with self.assertRaises(s.ScraperError):
            s.validate_request({'action': 'deploy', 'amanePort': 80, 'metaTubePort': 8080})
        with self.assertRaises(s.ScraperError):
            s.validate_request({'action': 'deploy', 'amanePort': 18086, 'metaTubePort': 18086})
        with self.assertRaises(s.ScraperError):
            s.validate_request({'action': 'deploy', 'requestId': '../bad'})

    def test_render_compose_and_env_are_isolated_from_core_lmm_and_exclude_javinizer(self):
        yaml_text = s.render_scraper_compose(18086, 8080)
        self.assertIn('name: lmm-scraper', yaml_text)
        self.assertIn('container_name: lmm-amane', yaml_text)
        self.assertIn('container_name: lmm-metatube', yaml_text)
        self.assertIn('ghcr.io/metatube-community/metatube-server:latest', yaml_text)
        self.assertIn('./amane-data:/data', yaml_text)
        self.assertIn('./metatube-data:/config', yaml_text)
        self.assertIn('urllib.request.urlopen', yaml_text)
        self.assertIn('unset http_proxy HTTP_PROXY https_proxy HTTPS_PROXY all_proxy ALL_PROXY && wget -qO- http://127.0.0.1:8080/', yaml_text)
        self.assertNotIn('javinizer', yaml_text.lower())
        self.assertNotIn('wget -qO- http://127.0.0.1:8000', yaml_text)
        self.assertNotIn('flaresolverr', yaml_text.lower())
        self.assertNotIn('localmediamanager-server', yaml_text)
        self.assertEqual(s.render_scraper_env('http://192.168.1.50:7890'), 'SCRAPER_PROXY=http://192.168.1.50:7890\n')

    def test_last_failure_is_preserved_after_success_and_live_logs_are_bounded(self):
        with tempfile.TemporaryDirectory() as root:
            run_dir = Path(root) / 'run'
            run_dir.mkdir()
            failed = {
                'state': 'failed', 'stage': 'failed', 'message': '第一次更新失败',
                'error': 'pull timeout', 'action': 'pull', 'requestId': 'req-failed',
                'updatedAt': 123, 'serviceDiagnostics': {'amane': 'pull failed'},
            }
            s.write_status(root, failed)
            saved_failed = json.loads((run_dir / 'scraper-deploy-status.json').read_text(encoding='utf-8'))
            self.assertEqual(saved_failed['lastFailure']['error'], 'pull timeout')
            self.assertEqual(saved_failed['lastFailure']['action'], 'pull')

            succeeded = {
                'state': 'succeeded', 'stage': 'completed', 'message': '第二次成功',
                'error': '', 'action': 'pull', 'requestId': 'req-ok', 'updatedAt': 456,
            }
            s.write_status(root, succeeded)
            saved_ok = json.loads((run_dir / 'scraper-deploy-status.json').read_text(encoding='utf-8'))
            self.assertEqual(saved_ok['state'], 'succeeded')
            self.assertEqual(saved_ok['lastFailure']['error'], 'pull timeout')

            calls = []

            def fake_docker(args, cwd=None, timeout=30):
                calls.append(args)
                if args[:1] == ['inspect']:
                    return subprocess.CompletedProcess(args, 0, stdout='true|running\n', stderr='')
                if args[:1] == ['logs']:
                    return subprocess.CompletedProcess(args, 0, stdout='last line\n', stderr='')
                return subprocess.CompletedProcess(args, 0, stdout='', stderr='')

            with patch.object(s, 'run_docker', side_effect=fake_docker):
                s.refresh_live_service_log(str(run_dir), 'amane', s.AMANE_CONTAINER)
            self.assertIn(['logs', '--tail', '150', s.AMANE_CONTAINER], calls)
            live = (run_dir / 'scraper-amane-logs.txt').read_text(encoding='utf-8')
            self.assertIn('reason=live-status', live)
            self.assertIn('last line', live)

    def test_usable_ipv4_rejects_tun_cgnat_and_docker_bridge(self):
        self.assertTrue(s._usable_ipv4('192.168.1.50'))
        self.assertTrue(s._usable_ipv4('10.0.0.20'))
        self.assertFalse(s._usable_ipv4('127.0.0.1'))
        self.assertFalse(s._usable_ipv4('169.254.1.2'))
        self.assertFalse(s._usable_ipv4('198.18.0.1'))
        self.assertFalse(s._usable_ipv4('198.19.255.1'))
        self.assertFalse(s._usable_ipv4('100.64.0.1'))
        self.assertFalse(s._usable_ipv4('172.17.0.1'))
        self.assertIn('同名容器', s.format_docker_failure('创建失败', subprocess.CompletedProcess([], 1, '', 'Conflict. The container name "/lmm-amane" is already in use by container abc')))


class ScraperDeployExecutionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.pkgvar = Path(self.temp.name)
        (self.pkgvar / 'run').mkdir(parents=True, exist_ok=True)

    def tearDown(self):
        self.temp.cleanup()

    def test_deploy_writes_isolated_stack_syncs_token_privately_and_updates_status(self):
        commands = []

        def fake_docker(args, cwd=None, timeout=30):
            commands.append((list(args), cwd))
            if args[:1] == ['--version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker version 27.0.0\n', stderr='')
            if args[:1] == ['info']:
                return subprocess.CompletedProcess(args, 0, stdout='27.0.0\n', stderr='')
            if args[:2] == ['compose', 'version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker Compose version v2.29.0\n', stderr='')
            if args[:1] == ['compose'] and 'up' in args:
                token_file = self.pkgvar / 'scraper' / 'amane-data' / 'token'
                token_file.parent.mkdir(parents=True, exist_ok=True)
                token_file.write_text('secret-amane-token-xyz\n', encoding='utf-8')
                return subprocess.CompletedProcess(args, 0, stdout='Started\n', stderr='')
            if args[:1] == ['image'] and len(args) >= 3 and args[1] == 'inspect':
                return subprocess.CompletedProcess(args, 0, stdout='[]\n', stderr='')
            if args[:1] == ['inspect']:
                if args[-1] == s.LEGACY_JAVINIZER_CONTAINER:
                    return subprocess.CompletedProcess(args, 1, stdout='', stderr='No such container')
                return subprocess.CompletedProcess(args, 0, stdout='true|running\n', stderr='')
            return subprocess.CompletedProcess(args, 0, stdout='', stderr='')

        req_path = self.pkgvar / 'run' / 'scraper-deploy-request.json'
        req_path.write_text(json.dumps({
            'action': 'deploy',
            'requestId': 'deploy01',
            'amanePort': 18087,
            'metaTubePort': 8081,
            'proxyUrl': 'http://192.168.1.50:7890',
        }), encoding='utf-8')

        with (patch.object(s, 'run_docker', side_effect=fake_docker),
              patch.object(s, 'is_host_port_occupied', return_value=False),
              patch.object(s, 'wait_http_ready', return_value=True),
              patch.object(s, 'detect_host_lan_ip', return_value='192.168.1.88')):
            rc = s.process_request(str(self.pkgvar))

        self.assertEqual(rc, 0)
        self.assertFalse(req_path.exists())
        compose_text = (self.pkgvar / 'scraper' / 'docker-compose.yml').read_text(encoding='utf-8')
        self.assertIn('"18087:8000"', compose_text)
        self.assertIn('"8081:8080"', compose_text)
        self.assertNotIn('javinizer', compose_text.lower())
        self.assertNotIn('flaresolverr', compose_text.lower())
        env_text = (self.pkgvar / 'scraper' / '.env').read_text(encoding='utf-8')
        self.assertEqual(env_text, 'SCRAPER_PROXY=http://192.168.1.50:7890\n')

        token_handoff = (self.pkgvar / 'run' / 'scraper-amane-token').read_text(encoding='utf-8').strip()
        self.assertEqual(token_handoff, 'secret-amane-token-xyz')

        status_text = (self.pkgvar / 'run' / 'scraper-deploy-status.json').read_text(encoding='utf-8')
        self.assertNotIn('secret-amane-token-xyz', status_text)
        status_json = json.loads(status_text)
        self.assertEqual(status_json['state'], 'succeeded')
        self.assertEqual(status_json['projectName'], 'lmm-scraper')
        self.assertEqual(status_json['hostLanIp'], '192.168.1.88')
        self.assertTrue(status_json['amaneRunning'])
        self.assertTrue(status_json['metaTubeRunning'])
        self.assertTrue(status_json['amaneImageExists'])
        self.assertTrue(status_json['metaTubeImageExists'])
        self.assertEqual(status_json['missingImages'], [])
        self.assertEqual(status_json['missingServices'], [])
        self.assertFalse(status_json['composeOutdated'])
        self.assertTrue(status_json['amaneTokenReady'])
        self.assertTrue(any(args[:3] == ['compose', '-p', 'lmm-scraper'] and 'up' in args for args, _ in commands))

    def test_cleanup_legacy_javinizer_removes_container_data_and_rewrites_compose_preserving_amane_metatube(self):
        stack_dir = self.pkgvar / 'scraper'
        run_dir = self.pkgvar / 'run'
        stack_dir.mkdir(parents=True, exist_ok=True)
        (stack_dir / 'amane-data').mkdir(parents=True, exist_ok=True)
        (stack_dir / 'amane-data' / 'token').write_text('keep-amane-token', encoding='utf-8')
        (stack_dir / 'javinizer-data').mkdir(parents=True, exist_ok=True)
        (stack_dir / 'javinizer-data' / 'javinizer.db').write_bytes(b'old')
        (run_dir / 'scraper-javinizer-token').write_text('old-tok', encoding='utf-8')
        (run_dir / 'scraper-javinizer-logs.txt').write_text('old-log', encoding='utf-8')
        (stack_dir / '.env').write_text('SCRAPER_PROXY=http://host.docker.internal:47839\n', encoding='utf-8')
        (stack_dir / 'docker-compose.yml').write_text(
            'name: lmm-scraper\n\nservices:\n'
            '  amane:\n    ports:\n      - "18091:8000"\n'
            '  metatube:\n    ports:\n      - "8091:8080"\n'
            '  javinizer:\n    image: ghcr.io/javinizer/javinizer-go:latest\n'
            '    container_name: lmm-javinizer\n    ports:\n      - "8765:8765"\n',
            encoding='utf-8',
        )

        docker_calls = []

        def fake_docker(args, cwd=None, timeout=30):
            docker_calls.append(list(args))
            if args[:1] == ['inspect'] and args[-1] == s.LEGACY_JAVINIZER_CONTAINER:
                return subprocess.CompletedProcess(args, 0, stdout='true|running\n', stderr='')
            if args[:2] == ['image', 'inspect'] and args[2] == s.LEGACY_JAVINIZER_IMAGE:
                return subprocess.CompletedProcess(args, 0, stdout='[]\n', stderr='')
            return subprocess.CompletedProcess(args, 0, stdout='', stderr='')

        with patch.object(s, 'run_docker', side_effect=fake_docker):
            cleaned = s.cleanup_legacy_javinizer(str(stack_dir), str(run_dir))

        self.assertTrue(cleaned)
        self.assertIn(['rm', '-f', s.LEGACY_JAVINIZER_CONTAINER], docker_calls)
        self.assertIn(['image', 'rm', s.LEGACY_JAVINIZER_IMAGE], docker_calls)
        self.assertFalse((stack_dir / 'javinizer-data').exists())
        self.assertFalse((run_dir / 'scraper-javinizer-token').exists())
        self.assertFalse((run_dir / 'scraper-javinizer-logs.txt').exists())
        self.assertTrue((stack_dir / 'amane-data' / 'token').exists())

        rewritten = (stack_dir / 'docker-compose.yml').read_text(encoding='utf-8')
        self.assertIn('"18091:8000"', rewritten)
        self.assertIn('"8091:8080"', rewritten)
        self.assertNotIn('javinizer', rewritten.lower())
        self.assertEqual((stack_dir / '.env').read_text(encoding='utf-8'), 'SCRAPER_PROXY=http://host.docker.internal:47839\n')

    def test_deploy_failure_writes_failed_status_without_affecting_exit_safety(self):
        def failing_docker(args, cwd=None, timeout=30):
            if args[:1] == ['--version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker version 27.0.0\n', stderr='')
            if args[:1] == ['info']:
                return subprocess.CompletedProcess(args, 0, stdout='27.0.0\n', stderr='')
            if args[:2] == ['compose', 'version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker Compose v2.29.0\n', stderr='')
            if args[:1] == ['compose'] and 'up' in args:
                return subprocess.CompletedProcess(args, 1, stdout='', stderr='context deadline exceeded i/o timeout')
            return subprocess.CompletedProcess(args, 1, stdout='', stderr='No such object')

        (self.pkgvar / 'run' / 'scraper-deploy-request.json').write_text(json.dumps({
            'action': 'deploy',
            'requestId': 'deploy-fail',
        }), encoding='utf-8')

        with (patch.object(s, 'run_docker', side_effect=failing_docker),
              patch.object(s, 'detect_host_lan_ip', return_value='192.168.1.88')):
            rc = s.process_request(str(self.pkgvar))

        self.assertEqual(rc, 1)
        status_json = json.loads((self.pkgvar / 'run' / 'scraper-deploy-status.json').read_text(encoding='utf-8'))
        self.assertEqual(status_json['state'], 'failed')
        self.assertIn('ghcr.io', status_json['error'])

    def test_render_compose_includes_lowercase_no_proxy_and_flags_missing_no_proxy_outdated(self):
        yaml_text = s.render_scraper_compose(18086, 8080)
        self.assertEqual(yaml_text.count('no_proxy: localhost,127.0.0.1'), 2)

        stack_dir = self.pkgvar / 'scraper'
        stack_dir.mkdir(parents=True, exist_ok=True)
        (stack_dir / 'docker-compose.yml').write_text(
            'name: lmm-scraper\n\nservices:\n  amane:\n    ports:\n      - "18086:8000"\n  metatube:\n    ports:\n      - "8080:8080"\n',
            encoding='utf-8',
        )
        services, has_latest_config = s.read_compose_info(stack_dir / 'docker-compose.yml')
        self.assertEqual(services, {'amane', 'metatube'})
        self.assertFalse(has_latest_config)

        (stack_dir / 'docker-compose.yml').write_text(yaml_text, encoding='utf-8')
        services2, has_latest_config2 = s.read_compose_info(stack_dir / 'docker-compose.yml')
        self.assertEqual(services2, {'amane', 'metatube'})
        self.assertTrue(has_latest_config2)

    def test_pull_image_with_mirror_fallback_rewrites_tags_and_cleans_mirror(self):
        self.assertEqual(
            s.rewrite_ghcr_mirror(s.AMANE_IMAGE, 'ghcr.nju.edu.cn'),
            'ghcr.nju.edu.cn/sqzw-x/amane:latest',
        )
        self.assertIsNone(s.rewrite_ghcr_mirror('nginx:1.27-alpine', 'ghcr.nju.edu.cn'))

        calls = []

        def fake_docker(args, cwd=None, timeout=60):
            calls.append(list(args))
            if args == ['pull', s.AMANE_IMAGE]:
                return subprocess.CompletedProcess(args, 1, '', 'dial tcp ghcr.io:443: i/o timeout')
            if args == ['pull', 'ghcr.nju.edu.cn/sqzw-x/amane:latest']:
                return subprocess.CompletedProcess(args, 0, 'Downloaded newer image', '')
            if args == ['tag', 'ghcr.nju.edu.cn/sqzw-x/amane:latest', s.AMANE_IMAGE]:
                return subprocess.CompletedProcess(args, 0, '', '')
            if args == ['rmi', 'ghcr.nju.edu.cn/sqzw-x/amane:latest']:
                return subprocess.CompletedProcess(args, 0, '', '')
            return subprocess.CompletedProcess(args, 1, '', f'unexpected {args}')

        with patch.object(s, 'run_docker', side_effect=fake_docker):
            source = s.pull_image_with_mirror_fallback(s.AMANE_IMAGE, str(self.pkgvar))

        self.assertEqual(source, 'ghcr.nju.edu.cn')
        self.assertEqual(calls, [
            ['pull', s.AMANE_IMAGE],
            ['pull', 'ghcr.nju.edu.cn/sqzw-x/amane:latest'],
            ['tag', 'ghcr.nju.edu.cn/sqzw-x/amane:latest', s.AMANE_IMAGE],
            ['rmi', 'ghcr.nju.edu.cn/sqzw-x/amane:latest'],
        ])

    def test_start_upgrades_legacy_env_to_unified_relay(self):
        stack_dir = self.pkgvar / 'scraper'
        stack_dir.mkdir(parents=True, exist_ok=True)
        (stack_dir / 'docker-compose.yml').write_text(
            s.render_scraper_compose(18086, 8080), encoding='utf-8'
        )
        (stack_dir / '.env').write_text('SCRAPER_PROXY=http://192.168.10.21:7890\n', encoding='utf-8')

        def ok_docker(args, cwd=None, timeout=30):
            if args[:1] == ['--version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker version 27.0.0\n', stderr='')
            if args[:1] == ['info']:
                return subprocess.CompletedProcess(args, 0, stdout='27.0.0\n', stderr='')
            if args[:2] == ['compose', 'version']:
                return subprocess.CompletedProcess(args, 0, stdout='Docker Compose v2.29.0\n', stderr='')
            if args[:1] == ['inspect']:
                if args[-1] == s.LEGACY_JAVINIZER_CONTAINER:
                    return subprocess.CompletedProcess(args, 1, stdout='', stderr='No such container')
                return subprocess.CompletedProcess(args, 0, stdout='true|running\n', stderr='')
            return subprocess.CompletedProcess(args, 0, stdout='', stderr='')

        (self.pkgvar / 'run' / 'scraper-deploy-request.json').write_text(json.dumps({
            'action': 'start',
            'requestId': 'start-relay-upgrade',
        }), encoding='utf-8')

        with (patch.object(s, 'run_docker', side_effect=ok_docker),
              patch.object(s, 'is_host_port_occupied', return_value=False),
              patch.object(s, 'wait_container_http_ready', return_value=True),
              patch.object(s, 'detect_host_lan_ip', return_value='192.168.1.88')):
            rc = s.process_request(str(self.pkgvar))

        self.assertEqual(rc, 0)
        self.assertEqual(
            (stack_dir / '.env').read_text(encoding='utf-8'),
            f'SCRAPER_PROXY={s.DEFAULT_CONTAINER_RELAY_PROXY_URL}\n',
        )

    def test_resolve_available_scraper_ports_auto_shifts_external_conflict_but_keeps_own_port(self):
        def fake_port_docker(args, cwd=None, timeout=10):
            if args == ['port', s.AMANE_CONTAINER, '8000/tcp']:
                return subprocess.CompletedProcess(args, 0, stdout='0.0.0.0:18086\n', stderr='')
            return subprocess.CompletedProcess(args, 1, stdout='', stderr='No such container')

        # 18086 is occupied by our own lmm-amane (should keep); 8080 is occupied by external qBittorrent (should shift to 8081)
        occupied = {18086, 8080}
        with (patch.object(s, 'run_docker', side_effect=fake_port_docker),
              patch.object(s, 'is_host_port_occupied', side_effect=lambda p: p in occupied)):
            ap, mp, switches = s.resolve_available_scraper_ports(18086, 8080)

        self.assertEqual(ap, 18086)
        self.assertEqual(mp, 8081)
        self.assertEqual(switches, ['MetaTube 8080→8081'])


if __name__ == '__main__':
    unittest.main(verbosity=2)
