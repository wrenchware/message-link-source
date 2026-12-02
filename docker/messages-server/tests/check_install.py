"""Offline installer checks. Docker is a stand-in; all host paths are in a temporary directory."""
import io
import contextlib
import json
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import textwrap
import unittest
from unittest.mock import patch
import urllib.error
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / 'docker/messages-server/install-unraid.sh'
WORKFLOW = ROOT / '.github/workflows/messages-server.yml'

DOCKER = r'''#!/usr/bin/env python3
import json, os, pathlib, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
failure = os.environ.get('FAIL_AT', '')
if a[0] == failure:
    sys.exit(1)
if a[0] == 'ps' and failure == 'port':
    print('another-container|0.0.0.0:8788->8787/tcp')
elif a[0] == 'inspect' and '-f' in a and '.Config.Env' in a[a.index('-f') + 1]:
    print(os.environ.get('INSTALLED_ENV', ''))
elif a[0] == 'inspect' and '-f' in a:
    print(os.environ.get('INSTALLED_IMAGE', 'ghcr.io/wrenchware/messages-server:latest-google'))
elif a[:2] == ['image', 'inspect']:
    print(os.environ.get('PULLED', 'docker.io/library/other@sha256:' + 'b' * 64 + '\nghcr.io/wrenchware/messages-server@sha256:' + 'a' * 64))
elif a[0] == 'create':
    print('synthetic-assets')
elif a[0] == 'cp':
    dest = pathlib.Path(a[-1])
    for name, content in [('assets/app-icon.png', 'icon'), ('docker/messages-server/chrome-seccomp.json', '{}')]:
        if failure == 'missing' and name.endswith('app-icon.png'):
            continue
        target = dest / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content)
elif a[0] == 'logs':
    print('server listening transport=network')
elif a[0] == 'run':
    print('synthetic-server')
'''

# cosign's stand-in: logs its arguments and where it keeps Sigstore's trust, and says the image is signed unless COSIGN_FAILS.
COSIGN = r'''#!/usr/bin/env python3
import json, os, sys
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(['cosign'] + sys.argv[1:] + ['TUF_ROOT=' + os.environ.get('TUF_ROOT', '')]) + '\n')
sys.exit(1 if os.environ.get('COSIGN_FAILS') else 0)
'''
# curl's stand-in: serves cosign's stand-in (or other bytes, with CURL_SERVES) for the one address the installer fetches.
CURL = r'''#!/usr/bin/env python3
import json, os, shutil, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(['curl'] + a) + '\n')
target = a[a.index('-o') + 1]
if os.environ.get('CURL_SERVES'):
    open(target, 'w').write(os.environ['CURL_SERVES'])
else:
    shutil.copyfile(os.environ['FAKE_COSIGN'], target)
'''
COSIGN_IDENTITY = 'https://github.com/wrenchware/native-messages-windows/.github/workflows/messages-server.yml@refs/heads/main'
COSIGN_SHA256 = '318a99ade4156a0c4113aa983b46c0a0830fa7896a096c63121ee47b610a94c6'


class InstallerChecks(unittest.TestCase):
    def run_install(self, *options, bundle=False, failure='', extra=None, saved_template=None, settings=None, writable=None):
        with tempfile.TemporaryDirectory(prefix='messages-install-check-') as folder:
            root = Path(folder)
            self.root = root
            # Exercise XML escaping and quoted paths too.
            here = root / 'bundle & quoted'
            here.mkdir()
            here.chmod(0o755)
            script = SCRIPT.read_text()
            for host in ['/boot/config/plugins/dockerMan', '/var/lib/docker/unraid/images',
                         '/usr/local/emhttp/state/plugins/dynamix.docker.manager/images']:
                script = script.replace(host, str(root / host.lstrip('/')))
            # cosign's stand-in under the checksum the installer pins for the real one.
            fake_cosign = root / 'cosign-download'
            fake_cosign.write_text(COSIGN)
            import hashlib
            self.assertEqual(script.count('cosign_sha256=' + COSIGN_SHA256 + '\n'), 1)
            script = script.replace('cosign_sha256=' + COSIGN_SHA256 + '\n', 'cosign_sha256=' + hashlib.sha256(fake_cosign.read_bytes()).hexdigest() + '\n')
            (here / 'install-unraid.sh').write_text(script)
            (here / 'install-unraid.sh').chmod(0o644)
            if settings is not None:
                (here / 'install.env').write_text(settings.replace('ROOT', str(root)))
                (here / 'install.env').chmod(0o644)
            commands = root / 'commands'
            commands.mkdir()
            stubs = {
                'docker': DOCKER, 'curl': CURL,
                'chown': '#!/bin/sh\nexit 0\n',
                'ss': '#!/bin/sh\nexit 0\n',
                'cat': '#!/bin/sh\ncase "$1" in /proc/sys/user/max_user_namespaces) echo 1000;; /proc/sys/kernel/unprivileged_userns_clone) echo 1;; *) exec /bin/cat "$@";; esac\n',
            }
            for name, source in stubs.items():
                target = commands / name
                target.write_text(source)
                target.chmod(0o755)
            if bundle:
                with tarfile.open(here / 'messages-source.tar.gz', 'w:gz') as archive:
                    for name in ['assets/app-icon.png', 'docker/messages-server/chrome-seccomp.json']:
                        data = b'fixture'
                        info = tarfile.TarInfo(name)
                        info.size = len(data)
                        archive.addfile(info, io.BytesIO(data))
                (here / 'messages-source.tar.gz').chmod(0o644)
            if writable:
                target = {'folder': here, 'script': here / 'install-unraid.sh', 'settings': here / 'install.env',
                          'bundle': here / 'messages-source.tar.gz'}[writable]
                target.chmod(target.stat().st_mode | 0o020)
            # No ambient Docker settings, provider sessions or registry token are used.
            env = {
                'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': str(root / 'calls'), 'FAKE_COSIGN': str(fake_cosign),
                'FAIL_AT': failure, 'MESSAGES_APPDATA': str(root / 'data & \'quoted\' "double"'),
                'MESSAGES_BACKUPS_DIR': str(root / 'backups share'),
                'MESSAGES_BIND_IP': '192.0.2.10', 'MESSAGES_PORT': '8788',
                'MESSAGES_HOSTNAMES': 'server.example,192.0.2.10', 'TZ': 'Etc/UTC',
            }
            env.update(extra or {})
            if saved_template is not None:
                seeded = root / 'boot/config/plugins/dockerMan/templates-user/my-messages-server.xml'
                seeded.parent.mkdir(parents=True, exist_ok=True)
                seeded.write_text(saved_template)
            result = subprocess.run(['bash', str(here / 'install-unraid.sh'), *options],
                                    env=env, capture_output=True, text=True, timeout=15)
            calls = [json.loads(line) for line in (root / 'calls').read_text().splitlines()] if (root / 'calls').exists() else []
            template = root / 'boot/config/plugins/dockerMan/templates-user/my-messages-server.xml'
            saved = ET.parse(template).getroot() if template.exists() else None
            self.ran = (root / 'ran').exists()
            if saved is not None:
                profiles = list((root / 'boot/config/plugins/dockerMan/messages-server').glob('*.json'))
                if '--no-chrome-sandbox' not in options:
                    self.assertEqual(len(profiles), 1)
                    self.assertIn(str(profiles[0]), saved.findtext('ExtraParams'))
            return result, calls, saved

    def test_local_is_default_and_requires_archive(self):
        result, calls, template = self.run_install()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('No messages-source.tar.gz', result.stderr)
        self.assertFalse(calls)
        for options, image in [((), 'messages-server:local')]:
            with self.subTest(options=options):
                result, calls, template = self.run_install(*options, bundle=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertTrue(any(call[0] == 'build' and image in call for call in calls))
                self.assertFalse(any(call[0] == 'pull' for call in calls))
                self.assertIsNone(template)

    def test_ghcr_variants_keep_runtime_settings_and_template(self):
        for options, tag in [((), 'latest'), (('--chrome-sandbox',), 'latest'), (('--no-chrome-sandbox',), 'latest')]:
            with self.subTest(options=options):
                result, calls, template = self.run_install('--ghcr', *options,
                    extra={'MESSAGES_MEMORY': '5g', 'MESSAGES_PIDS_LIMIT': '2345', 'MESSAGES_CPUS': '1.5',
                           'MESSAGES_ADMIN_PASSWORD': 'page & "secret" 123'})
                self.assertEqual(result.returncode, 0, result.stderr)
                image = 'ghcr.io/wrenchware/messages-server:' + tag
                self.assertIn(['pull', image], calls)
                self.assertFalse(any(call[0] == 'build' for call in calls))
                create = next(call for call in calls if call[0] == 'create')
                self.assertIn('/bin/true', create)
                self.assertIn('none', create)
                self.assertFalse(any('/data' in arg or '/keys' in arg for arg in create))
                self.assertLess(next(i for i, call in enumerate(calls) if call[0] == 'cp'),
                                next(i for i, call in enumerate(calls) if call[0] == 'stop'))
                run = next(call for call in calls if call[:2] == ['run', '-d'])
                self.assertEqual(run[-1], image)
                for word in ['no-new-privileges:true', 'ALL', '60', '5g', '2345', '1.5',
                             '192.0.2.10:8788:8787', 'messages-server-keys:/keys']:
                    self.assertIn(word, run)
                self.assertEqual(template.findtext('Repository'), image)
                self.assertEqual(template.findtext('Privileged'), 'false')
                configs = {item.get('Target'): item.text for item in template.findall('Config')}
                # The server page's password reaches the container by name only (its value is in no command line) and its template, masked there.
                self.assertIn('MESSAGES_ADMIN_PASSWORD', run)
                self.assertFalse(any('secret' in arg for call in calls for arg in call))
                self.assertEqual(configs['MESSAGES_ADMIN_PASSWORD'], 'page & "secret" 123')
                self.assertEqual(next(item for item in template.findall('Config') if item.get('Target') == 'MESSAGES_ADMIN_PASSWORD').get('Mask'), 'true')
                self.assertEqual(configs['MESSAGES_RESTORE'], '1')
                self.assertEqual(configs['TZ'], 'Etc/UTC')
                self.assertEqual(configs['MESSAGES_HOSTNAMES'], 'server.example,192.0.2.10')
                self.assertIn('data & \'quoted\' "double"', configs['/data'])
                # The server's own backups: a folder of their own, mapped to /backups in the container and in its template.
                self.assertTrue(configs['/backups'].endswith('backups share'))
                self.assertTrue(any(arg.endswith('backups share:/backups') for arg in run))
                self.assertNotIn('MESSAGES_TAILNET_AUTHKEY', run)
                self.assertNotIn('MESSAGES_TAILNET_AUTHKEY', configs)
                parameters = template.findtext('ExtraParams')
                for flag in ['--stop-timeout=60', '--cap-drop=ALL', '--memory=5g', '--memory-swap=5g',
                             '--pids-limit=2345', '--cpus=1.5', '-p 192.0.2.10:8788:8787', 'messages-server-keys:/keys']:
                    self.assertIn(flag, parameters)
                for key in ['MESSAGES_GOOGLE', 'MESSAGES_GOOGLE_CHROME', 'MESSAGES_CHROMIUM_HEADED', 'MESSAGES_NETWORK_ISOLATED']:
                    self.assertEqual(configs[key], '1')
                # Chrome's sandbox is the default (2026-11-19); only --no-chrome-sandbox turns it off.
                self.assertEqual('MESSAGES_CHROMIUM_NO_SANDBOX' in configs, '--no-chrome-sandbox' in options)

    def test_tailnet_auth_key_goes_by_name_and_is_never_saved(self):
        key = 'tskey-auth-kSynthetic0CNTRL-secret'
        result, calls, template = self.run_install('--ghcr', extra={'MESSAGES_TAILNET': '1', 'MESSAGES_TAILNET_AUTHKEY': key})
        self.assertEqual(result.returncode, 0, result.stderr)
        run = next(call for call in calls if call[:2] == ['run', '-d'])
        self.assertIn('MESSAGES_TAILNET_AUTHKEY', run)
        self.assertFalse(any(key in arg for call in calls for arg in call))
        self.assertNotIn(key, ET.tostring(template, encoding='unicode'))
        self.assertNotIn(key, result.stdout + result.stderr)

    def test_default_publish_is_ipv4_only(self):
        # Without a bind address the port is published on IPv4 alone, so Docker's IPv6 proxy never hides a device's address.
        result, calls, template = self.run_install('--ghcr', extra={'MESSAGES_BIND_IP': ''})
        self.assertEqual(result.returncode, 0, result.stderr)
        run = next(call for call in calls if call[:2] == ['run', '-d'])
        self.assertIn('0.0.0.0:8788:8787', run)
        self.assertIn('-p 0.0.0.0:8788:8787', template.findtext('ExtraParams'))

    def test_reinstall_keeps_the_running_server_page_password(self):
        # Set in Unraid's editor and not in this environment: the running container's is kept, by name only on the command line.
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_RESTORE=1\nMESSAGES_ADMIN_PASSWORD=kept & "from" the editor'})
        self.assertEqual(result.returncode, 0, result.stderr)
        configs = {item.get('Target'): item.text for item in template.findall('Config')}
        self.assertEqual(configs['MESSAGES_ADMIN_PASSWORD'], 'kept & "from" the editor')
        self.assertFalse(any('editor' in arg for call in calls for arg in call))
        self.assertNotIn('editor', result.stdout + result.stderr)
        # No container (an earlier run removed it and then failed): the saved template's is kept, unescaped.
        saved = '<Container><Config Name="Server page password" Target="MESSAGES_ADMIN_PASSWORD" Type="Variable" Mask="true">saved &amp; &quot;kept&quot; &lt;ok&gt;</Config></Container>'
        result, calls, template = self.run_install('--ghcr', saved_template=saved)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'], 'saved & "kept" <ok>')
        self.assertFalse(any('kept' in arg for call in calls for arg in call))
        # A character the template holds as a numeric reference is not guessed at: the page stays off, and the owner is told to enter it again.
        odd = '<Container><Config Name="Server page password" Target="MESSAGES_ADMIN_PASSWORD" Type="Variable" Mask="true">caf&#233; password</Config></Container>'
        result, calls, template = self.run_install('--ghcr', saved_template=odd)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        self.assertIn('enter it again', result.stderr)
        self.assertNotIn('caf', result.stdout + result.stderr)
        # A password set empty, here or in the running container, turns the page off: an older one is never brought back.
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_ADMIN_PASSWORD=the old password', 'MESSAGES_ADMIN_PASSWORD': ''})
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        result, calls, template = self.run_install('--ghcr', extra={'INSTALLED_ENV': 'MESSAGES_RESTORE=1\nMESSAGES_ADMIN_PASSWORD='}, saved_template=saved)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone({item.get('Target'): item.text for item in template.findall('Config')}['MESSAGES_ADMIN_PASSWORD'])
        # None anywhere: the page stays off, and the field is there, empty.
        result, calls, template = self.run_install('--ghcr')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({item.get('Target'): item.text for item in template.findall('Config')}.get('MESSAGES_ADMIN_PASSWORD', 'missing'), None)

    def test_failed_pull_or_assets_leave_running_server_alone(self):
        for failure in ['pull', 'cp', 'missing', 'port']:
            with self.subTest(failure=failure):
                result, calls, template = self.run_install('--ghcr', failure=failure)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(any(call[0] in ['stop', 'run', 'build'] for call in calls))
                self.assertIsNone(template)
                if failure in ['cp', 'missing']:
                    self.assertIn(['rm', '-v', 'synthetic-assets'], calls)

    # #330: the pulled build is checked against the image workflow's keyless signature before anything is made from it, and that build is what is used.
    def test_the_pulled_build_is_checked_against_the_image_workflows_signature(self):
        digest = 'ghcr.io/wrenchware/messages-server@sha256:' + 'a' * 64
        result, calls, template = self.run_install('--ghcr')
        self.assertEqual(result.returncode, 0, result.stderr)
        def at(test):
            return next(index for index, call in enumerate(calls) if test(call))
        verify = next(call for call in calls if call[0] == 'cosign')
        self.assertEqual(verify[1:3], ['verify', digest])
        self.assertEqual(verify[verify.index('--certificate-identity') + 1], COSIGN_IDENTITY)
        self.assertEqual(verify[verify.index('--certificate-oidc-issuer') + 1], 'https://token.actions.githubusercontent.com')
        self.assertTrue(verify[-1].startswith('TUF_ROOT=/tmp/messages-server-src.'), verify[-1])
        download = next(call for call in calls if call[0] == 'curl')
        self.assertIn("=https", download)
        self.assertEqual(download[-1], 'https://github.com/sigstore/cosign/releases/download/v3.1.6/cosign-linux-amd64')
        self.assertLess(at(lambda call: call[0] == 'pull'), at(lambda call: call[0] == 'cosign'))
        self.assertLess(at(lambda call: call[0] == 'cosign'), at(lambda call: call[0] == 'create'))
        self.assertEqual(next(call for call in calls if call[0] == 'create')[-1], digest)
        # A build without that signature, a cosign that isn't the pinned one, or a pull Docker names no build for: nothing is made, stopped or run.
        for label, extra, words in [('unsigned', {'COSIGN_FAILS': '1'}, 'is not signed by'),
                                    ('another cosign', {'CURL_SERVES': 'not cosign'}, 'Could not download cosign'),
                                    ('no build named', {'PULLED': 'docker.io/library/other@sha256:' + 'b' * 64}, 'did not say which build')]:
            with self.subTest(label):
                result, calls, template = self.run_install('--ghcr', extra=extra)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(words, result.stderr)
                self.assertIn('Nothing was changed.', result.stderr)
                self.assertFalse(any(call[0] in ['create', 'stop', 'run', 'rm'] for call in calls))
                self.assertIsNone(template)
        # The source bundle is built here, from source this host holds: no image to check.
        result, calls, template = self.run_install(bundle=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(any(call[0] in ['cosign', 'curl'] for call in calls))

    def test_cosign_is_pinned_as_the_workflows_pin_it(self):
        import re
        workflow = (ROOT / '.github/scripts/install-cosign.sh').read_text()
        installer = SCRIPT.read_text()
        self.assertEqual(re.search(r'^version=(v[0-9.]+)$', workflow, re.M).group(1), re.search(r'^    cosign_version=(v[0-9.]+)$', installer, re.M).group(1))
        self.assertEqual(re.search(r'^sha256=([0-9a-f]{64})$', workflow, re.M).group(1), COSIGN_SHA256)
        self.assertIn('--certificate-identity ' + COSIGN_IDENTITY + ' ', installer)

    def test_invalid_options_and_image_fail_before_docker(self):
        for options, extra in [(('--ghcr', '--unknown'), {}),
                               (('--ghcr',), {'MESSAGES_GHCR_TAG': 'bad tag'})]:
            with self.subTest(options=options, extra=extra):
                result, calls, _ = self.run_install(*options, extra=extra)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(calls)

    # One image (#181): a tag picks a build of the package this repository signs; no setting names another package.
    def test_a_tag_picks_a_build_of_the_one_image(self):
        result, calls, template = self.run_install('--ghcr',
            extra={'MESSAGES_GHCR_IMAGE': 'ghcr.io/example/messages-server', 'MESSAGES_GHCR_TAG': '0.1.403',
                   'MESSAGES_BIND_IP': '2001:db8::10'})
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(['pull', 'ghcr.io/wrenchware/messages-server:0.1.403'], calls)
        self.assertFalse(any('ghcr.io/example' in word for call in calls for word in call))
        self.assertIn('-p [2001:db8::10]:8788:8787', template.findtext('ExtraParams'))

    # install.env is data (audit 2026-10-14, item 7): its values are taken as written and never run, and a line that is not one of its settings
    # stops the install before Docker is asked anything, naming the setting but never its value.
    def test_install_env_is_read_as_settings_never_run(self):
        result, calls, template = self.run_install('--ghcr', settings=textwrap.dedent('''\
            # Written by the publisher.
            MESSAGES_PORT=8790
            MESSAGES_BIND_IP='192.0.2.11'
            MESSAGES_HOSTNAMES="server.example,$(touch ROOT/ran)"\r
            '''))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(self.ran)
        self.assertIn('-p 192.0.2.11:8790:8787', template.findtext('ExtraParams'))
        self.assertIn('MESSAGES_HOSTNAMES=server.example,$(touch ' + str(self.root) + '/ran)', [word for call in calls for word in call])
        for name, settings in {'a command': 'touch ROOT/ran\n', 'an export': 'export MESSAGES_PORT=8790\n',
                               'the page password': 'MESSAGES_ADMIN_PASSWORD=synthetic-secret\n',
                               'an image': 'MESSAGES_GHCR_IMAGE=ghcr.io/example/messages-server\n'}.items():
            with self.subTest(name):
                result, calls, template = self.run_install('--ghcr', settings=settings)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('install.env', result.stderr)
                self.assertNotIn('synthetic-secret', result.stdout + result.stderr)
                self.assertFalse(calls)
                self.assertFalse(self.ran)

    # It runs as root: a folder, script, settings file or source bundle another account could have changed is refused before Docker is asked anything.
    def test_refuses_what_another_account_can_change(self):
        for writable in ['folder', 'script', 'settings', 'bundle']:
            with self.subTest(writable):
                result, calls, template = self.run_install(bundle=True, settings='MESSAGES_PORT=8790\n', writable=writable)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('can be changed by another account', result.stderr)
                self.assertIn('cp -r', result.stderr)
                self.assertFalse(calls)

    def test_uninstall_removes_registry_artifacts_and_keeps_data_and_login(self):
        with tempfile.TemporaryDirectory(prefix='messages-uninstall-check-') as folder:
            root = Path(folder)
            script = (SCRIPT.parent / 'uninstall-unraid.sh').read_text()
            for host in ['/boot/config/plugins/dockerMan', '/var/lib/docker/unraid/images',
                         '/usr/local/emhttp/state/plugins/dynamix.docker.manager/images']:
                script = script.replace(host, str(root / host.lstrip('/')))
            target = root / 'uninstall.sh'
            target.write_text(script)
            target.chmod(0o644)
            commands = root / 'commands'
            commands.mkdir()
            docker = commands / 'docker'
            docker.write_text(DOCKER)
            docker.chmod(0o755)
            artifacts = ['boot/config/plugins/dockerMan/templates-user/my-messages-server.xml',
                         'boot/config/plugins/dockerMan/messages-server/chrome-seccomp.json']
            retained = ['data/keep', 'root/.docker/config.json']
            for name in artifacts + retained:
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text('synthetic')
            env = {'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': str(root / 'calls'),
                   'MESSAGES_APPDATA': str(root / 'data')}
            result = subprocess.run(['bash', str(target)], env=env, capture_output=True, text=True, timeout=15)
            self.assertEqual(result.returncode, 0, result.stderr)
            calls = [json.loads(line) for line in (root / 'calls').read_text().splitlines()]
            self.assertIn(['image', 'rm', 'ghcr.io/wrenchware/messages-server:latest-google'], calls)
            self.assertFalse(any(call[:2] == ['volume', 'rm'] or call[0] == 'login' for call in calls))
            self.assertTrue(all(not (root / name).exists() for name in artifacts))
            self.assertTrue(all((root / name).exists() for name in retained))


class PublishChecks(unittest.TestCase):
    def python_steps(self):
        blocks = []
        lines = WORKFLOW.read_text().splitlines()
        for i, line in enumerate(lines):
            if line.strip() == "python3 - <<'PY'":
                end = next(j for j in range(i + 1, len(lines)) if lines[j].strip() == 'PY')
                blocks.append(textwrap.dedent('\n'.join(lines[i + 1:end])))
        return blocks

    # Public since 2026-11-11: servers pull with no login, so the build stops before stable unless the image it pushed pulls with none, whatever
    # the registry refuses with.
    def test_visibility_check_pulls_the_pushed_image_with_no_login(self):
        code = compile(self.python_steps()[1], str(WORKFLOW), 'exec')
        for stage, outcome in [(None, None), ('token', 401), ('manifest', 401), ('manifest', 403), ('manifest', 404), ('manifest', 500)]:
            with self.subTest(stage=stage, outcome=outcome):
                requests = []
                def respond(request, timeout):
                    requests.append((request.get_method(), request.full_url, request.get_header('Authorization')))
                    if (stage == 'token') == request.full_url.startswith('https://ghcr.io/token') and outcome:
                        raise urllib.error.HTTPError(request.full_url, outcome, 'synthetic', {}, io.BytesIO())
                    return io.StringIO(json.dumps({'token': 'anonymous'}))
                with patch.dict(os.environ, {'GITHUB_REPOSITORY_OWNER': 'Example', 'EXACT': 'sha-built'}, clear=True), \
                     patch('urllib.request.urlopen', respond), patch('sys.stdout', io.StringIO()):
                    if outcome is None:
                        exec(code, {})
                    else:
                        with self.assertRaises(SystemExit) as refused:
                            exec(code, {})
                        self.assertIn('Refusing to make this build stable', str(refused.exception.code))
                # No login of any kind: the token comes from the registry's anonymous grant.
                self.assertEqual(requests[0], ('GET', 'https://ghcr.io/token?scope=repository:example/messages-server:pull&service=ghcr.io', None))
                if stage != 'token':
                    self.assertEqual(requests[1], ('HEAD', 'https://ghcr.io/v2/example/messages-server/manifests/sha-built', 'Bearer anonymous'))

    # A build pushes its exact tag alone; latest is moved after it by the promote workflow's checks (the stable job), never here.
    def test_tag_metadata_and_chrome_refresh(self):
        code = compile(self.python_steps()[0], str(WORKFLOW), 'exec')
        version = ET.parse(ROOT / 'src/MessageLink.App/MessageLink.App.csproj').findtext('.//Version')
        with tempfile.TemporaryDirectory() as folder:
            env = {'GITHUB_REPOSITORY_OWNER': 'Example', 'GITHUB_SHA': 'a' * 40,
                   'GITHUB_RUN_ID': '123', 'GITHUB_RUN_ATTEMPT': '2', 'GITHUB_OUTPUT': folder + '/output'}
            with patch.dict(os.environ, env), contextlib.chdir(ROOT):
                exec(code, {})
            output = Path(env['GITHUB_OUTPUT']).read_text()
            tags = output.split('tags<<TAGS\n', 1)[1].split('TAGS\n', 1)[0].splitlines()
            self.assertEqual(tags, ['ghcr.io/example/messages-server:sha-' + 'a' * 40 + '-run-123-2'])
            self.assertIn('version=' + version + '\n', output)
            self.assertIn('exact=sha-' + 'a' * 40 + '-run-123-2\n', output)
            self.assertRegex(output, r'refresh=\d{8}T\d{6}Z\n')

    def run_cleanup(self, versions):
        code = compile(self.python_steps()[2], str(WORKFLOW), 'exec')
        deleted = []
        def respond(request, timeout):
            url = request.full_url
            if request.get_method() == 'DELETE':
                deleted.append(int(url.rsplit('/', 1)[1]))
                return io.BytesIO(b'')
            if url.endswith('/users/example'):
                return io.BytesIO(json.dumps({'type': 'User'}).encode())
            return io.BytesIO(json.dumps(versions if url.endswith('page=1') else []).encode())
        with patch.dict(os.environ, {'GITHUB_REPOSITORY_OWNER': 'example', 'GHCR_TOKEN': 'synthetic'}), \
             patch('urllib.request.urlopen', respond), patch('sys.stdout', io.StringIO()):
            try:
                exec(code, {})
            except SystemExit as stopped:
                self.assertEqual(stopped.code, 0)
        return set(deleted)

    # Never the image latest names, however old; every image of the last ten days; parts only beside an image kept. An old image left with a retired
    # tag (nightly, latest-google, a version) goes like any other.
    def test_cleanup_keeps_latest_and_recent_images(self):
        from datetime import datetime, timedelta, timezone
        now = datetime.now(timezone.utc)
        def version(id, days, *tags, hours=0):
            when = (now - timedelta(days=days, hours=hours)).strftime('%Y-%m-%dT%H:%M:%SZ')
            return {'id': id, 'created_at': when, 'metadata': {'container': {'tags': list(tags)}}}
        versions = [
            version(1, 0.1, 'sha-n'), version(2, 0.2, 'sha-b'), version(3, 3, 'sha-c'), version(4, 9, 'sha-d'),
            version(5, 12, 'sha-e'), version(6, 13, 'sha-f'),
            version(7, 30, 'latest', 'latest-google', '0.1.400', '0.1.400-google', 'sha-l'),
            version(8, 40, '0.1.390', 'sha-g'), version(12, 25, 'nightly', 'latest-google', '0.1.380', '0.1.380-google', 'sha-o'),
            # Parts: one beside the stable image, one beside a removed image, one beside a recent one.
            version(9, 30, hours=0.5), version(10, 13, hours=0.5), version(11, 3, hours=0.2)]
        self.assertEqual(self.run_cleanup(versions), {5, 6, 8, 10, 12})
        # Few images: the newest three stay even when older than ten days, and so does latest.
        few = [version(1, 20, 'sha-n'), version(2, 21, 'sha-b'), version(3, 22, 'sha-c'), version(4, 23, 'sha-d'),
               version(5, 60, 'latest', 'sha-l')]
        self.assertEqual(self.run_cleanup(few), {4})
        # latest on an image older than the rest (a rollback).
        same = [version(1, 1, 'sha-a'), version(2, 2, 'sha-b'), version(3, 3, 'sha-c'), version(4, 20, 'sha-x'),
                version(5, 15, 'latest', 'sha-n')]
        self.assertEqual(self.run_cleanup(same), {4})
        # A listing without latest removes nothing.
        listing = [version(i, 20 + i, 'sha-' + str(i)) for i in range(1, 8)] + [version(9, 0.1, 'nightly')]
        self.assertEqual(self.run_cleanup(listing), set())

    # A signature (#181) is tagged after its image's digest: it never takes an image's place among the newest three, and goes only with its image.
    def test_cleanup_keeps_each_signature_with_its_image(self):
        from datetime import datetime, timedelta, timezone
        now = datetime.now(timezone.utc)
        def version(id, days, *tags, name=None):
            when = (now - timedelta(days=days)).strftime('%Y-%m-%dT%H:%M:%SZ')
            return {'id': id, 'name': name or 'sha256:' + format(id, '064x'), 'created_at': when, 'metadata': {'container': {'tags': list(tags)}}}
        def signature(id, image, days, suffix=''):
            return version(id, days, 'sha256-' + format(image, '064x') + suffix)
        images = [version(1, 11, 'sha-a'), version(2, 12, 'sha-b'), version(3, 13, 'sha-c'), version(4, 14, 'sha-d'),
                  version(5, 60, 'latest', 'sha-l')]
        # Signed three newer than every image: counted as images, they would have pushed 2 and 3 out.
        signatures = [signature(21, 1, 0.01), signature(22, 2, 0.02), signature(23, 3, 0.03, '.sig'), signature(24, 4, 0.04),
                      signature(25, 5, 0.05), signature(26, 99, 0.06)]
        # A tag that only looks like a signature beside an image's own tag stays an image.
        mixed = version(30, 30, 'sha-m', 'sha256-' + 'e' * 64)
        self.assertEqual(self.run_cleanup(images + signatures + [mixed]), {4, 24, 26, 30})


PROMOTE = ROOT / '.github/scripts/promote-server-image.py'
COMMIT = 'a' * 40
MAIN = 'f' * 40
NIGHTLY = 'sha256:' + 'b' * 64
STABLE = 'sha256:' + 'c' * 64
INDEX = 'application/vnd.oci.image.index.v1+json'


class PromoteChecks(unittest.TestCase):
    """messages-server-promote.yml's script, against a stand-in for GitHub, the registry and git."""

    def module(self):
        import importlib.util
        spec = importlib.util.spec_from_file_location('promote_server_image', PROMOTE)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module

    def world(self):
        old = 'sha-' + 'd' * 40 + '-run-99-1'
        return {
            'run': {'path': '.github/workflows/messages-server.yml', 'head_branch': 'main', 'head_sha': COMMIT, 'event': 'push',
                    'created_at': '2026-11-10T08:00:00Z'},
            'jobs': [{'name': 'enabled', 'conclusion': 'success'}, {'name': 'image', 'conclusion': 'success'}],
            'compare': 'ahead',
            'project': '<Project><PropertyGroup><Version>0.1.453</Version></PropertyGroup></Project>',
            'project_path': 'src/MessageLink.App/MessageLink.App.csproj',
            # What the public registry serves, by tag or digest; its tag listing is every key but the digests.
            'registry': {NIGHTLY: (NIGHTLY, INDEX), 'nightly': (NIGHTLY, INDEX), 'sha-' + COMMIT + '-run-123-1': (NIGHTLY, INDEX),
                         'latest': (STABLE, INDEX), 'latest-google': (STABLE, INDEX), '0.1.400': (STABLE, INDEX), old: (STABLE, INDEX),
                         old + '-google': (STABLE, INDEX), 'sha256-' + 'b' * 64: ('sha256:' + '9' * 64, 'application/vnd.oci.image.manifest.v1+json')},
            'source': 'f00d\trefs/tags/src-' + COMMIT[:12] + '\n',
        }

    def run_script(self, action, world, extra=None):
        module = self.module()
        module.RETRY_DELAY = 0
        self.grants = 0
        class Response(io.BytesIO):
            def __init__(self, body=b'', headers=None):
                super().__init__(body)
                self.headers = headers or {}
        def respond(request, timeout):
            url = request.full_url
            def missing(code=404):
                raise urllib.error.HTTPError(url, code, 'synthetic', {}, io.BytesIO())
            if url.startswith('https://ghcr.io/token'):
                self.grants += 1
                return Response(json.dumps({'token': 'pull'}).encode())
            # The listing comes in two pages, the first naming the second as the registry does (relative, or absolute when the world says so).
            listing = 'https://ghcr.io/v2/example/messages-server/tags/list'
            if url.startswith(listing):
                tags = [tag for tag in world['registry'] if not tag.startswith('sha256:')]
                half = len(tags) // 2
                if url == listing + '?n=1000':
                    if not half:
                        return Response(json.dumps({'tags': tags}).encode())
                    following = world.get('link_origin', '') + '/v2/example/messages-server/tags/list?last=' + tags[half - 1] + '&n=1000'
                    return Response(json.dumps({'tags': tags[:half]}).encode(), {'Link': '<' + following + '>; rel="next"'})
                return Response(json.dumps({'tags': tags[half:]}).encode())
            if url.startswith('https://ghcr.io/v2/example/messages-server/manifests/'):
                # A registry error for a reference: the next one queued for it, until none are left.
                errors = world.get('errors', {}).get(url.rsplit('/', 1)[1])
                if errors:
                    missing(errors.pop(0))
                found = world['registry'].get(url.rsplit('/', 1)[1])
                if found is None:
                    missing()
                return Response(headers={'Docker-Content-Digest': found[0], 'Content-Type': found[1]})
            path = url.removeprefix('https://api.github.com')
            if path == '/repos/Example/app/actions/runs/123':
                return Response(json.dumps(world['run']).encode()) if world['run'] else missing()
            if path.startswith('/repos/Example/app/actions/runs/123/attempts/1/jobs'):
                return Response(json.dumps({'jobs': world['jobs']}).encode())
            if path == '/repos/Example/app/compare/' + COMMIT + '...' + MAIN:
                return Response(json.dumps({'status': world['compare']}).encode())
            if path == '/repos/Example/app/contents/' + world['project_path'] + '?ref=' + COMMIT:
                return Response(world['project'].encode())
            missing()
        def git(arguments, **options):
            self.assertEqual(arguments[:3], ['git', 'ls-remote', '--tags'])
            self.assertEqual(arguments[3], 'https://github.com/example/source.git')
            return subprocess.CompletedProcess(arguments, 0, world['source'], '')
        with tempfile.TemporaryDirectory() as folder:
            env = {'GITHUB_REPOSITORY_OWNER': 'Example', 'GITHUB_REPOSITORY': 'Example/app', 'GITHUB_SHA': MAIN,
                   'GH_TOKEN': 'synthetic', 'SOURCE_REPOSITORY': 'example/source',
                   'GITHUB_OUTPUT': folder + '/output', 'GITHUB_STEP_SUMMARY': folder + '/summary'}
            env.update(extra or {})
            with patch('urllib.request.urlopen', respond), patch.object(module.subprocess, 'run', git), patch('sys.stdout', io.StringIO()):
                getattr(module, action)(env)
            output = Path(env['GITHUB_OUTPUT'])
            return output.read_text() if output.exists() else ''

    def test_a_published_nightly_from_main_is_promoted_by_tag_or_digest(self):
        for given in ['sha-' + COMMIT + '-run-123-1', 'sha-' + COMMIT + '-run-123-1-google', NIGHTLY,
                      'ghcr.io/example/messages-server:sha-' + COMMIT + '-run-123-1', ' ghcr.io/example/messages-server@' + NIGHTLY + '\n']:
            with self.subTest(given=given):
                output = self.run_script('check', self.world(), {'INPUT_IMAGE': given})
                self.assertIn('image=ghcr.io/example/messages-server\n', output)
                self.assertIn('digest=' + NIGHTLY + '\n', output)
                self.assertIn('commit=' + COMMIT + '\n', output)
                self.assertIn('tags<<TAGS\nlatest\nTAGS\n', output)

    def test_anything_else_is_refused_before_a_tag_moves(self):
        def change(**changes):
            world = self.world()
            for key, value in changes.items():
                if key in ('run', 'jobs', 'registry') and callable(value):
                    value(world[key])
                else:
                    world[key] = value
            return world
        given = 'sha-' + COMMIT + '-run-123-1'
        cases = {
            'a stable tag': (self.world(), 'latest'),
            'nightly by name': (self.world(), 'nightly'),
            'a shell word': (self.world(), given + '; echo'),
            'an unknown digest': (self.world(), 'sha256:' + 'e' * 64),
            'a tag of no image': (self.world(), 'sha-' + 'e' * 40 + '-run-123-1'),
            'an image no build tagged': (change(registry=lambda registry: registry.pop('sha-' + COMMIT + '-run-123-1')), NIGHTLY),
            'two builds on one image': (change(registry=lambda registry: registry.update({'sha-' + 'e' * 40 + '-run-7-1': (NIGHTLY, INDEX)})), NIGHTLY),
            'two builds, given by tag': (change(registry=lambda registry: registry.update({'sha-' + 'e' * 40 + '-run-7-1': (NIGHTLY, INDEX)})), given),
            'a run that is not there': (change(run=None), given),
            'another workflow': (change(run=lambda run: run.update(path='.github/workflows/other.yml')), given),
            'another branch': (change(run=lambda run: run.update(head_branch='work')), given),
            'another commit': (change(run=lambda run: run.update(head_sha='e' * 40)), given),
            'a pull request': (change(run=lambda run: run.update(event='pull_request')), given),
            'an image job that failed': (change(jobs=[{'name': 'image', 'conclusion': 'failure'}]), given),
            'a commit no longer on main': (change(compare='diverged'), given),
            'a version that is not a tag': (change(project='<Project><Version>1.0</Version></Project>'), given),
            'source not published': (change(source=''), given),
            'a bare manifest': (change(registry=lambda registry: registry.update({NIGHTLY: (NIGHTLY, 'application/vnd.oci.image.manifest.v1+json')})), given),
            'not in the public registry': (change(registry={}), given),
        }
        for name, (world, image) in cases.items():
            with self.subTest(name):
                with self.assertRaises(SystemExit) as refused:
                    self.run_script('check', world, {'INPUT_IMAGE': image})
                self.assertIn('Refusing to promote', str(refused.exception.code))

    # Only a 404 means a tag is not there (code review, #181): a busy registry is asked again, and a registry still failing stops the run, so an
    # error on another build's tag can never pass a digest off as one build's alone. The run asks for one pull grant, and follows the registry's
    # own next page whether it names it relative or absolute.
    def test_registry_errors_fail_closed_and_pages_stay_on_the_registry(self):
        given = 'sha-' + COMMIT + '-run-123-1'
        other = 'sha-' + 'e' * 40 + '-run-7-1'
        world = self.world()
        world['registry'][other] = (NIGHTLY, INDEX)
        world['errors'] = {other: [503, 503, 503]}
        with self.assertRaises(urllib.error.HTTPError):
            self.run_script('check', world, {'INPUT_IMAGE': given})
        world = self.world()
        world['errors'] = {given: [429, 502], 'sha-' + 'd' * 40 + '-run-99-1': [500]}
        world['link_origin'] = 'https://ghcr.io'
        self.assertIn('digest=' + NIGHTLY + '\n', self.run_script('check', world, {'INPUT_IMAGE': given}))
        self.assertEqual(self.grants, 1)
        world = self.world()
        world['link_origin'] = 'https://elsewhere.example'
        with self.assertRaises(SystemExit) as refused:
            self.run_script('check', world, {'INPUT_IMAGE': given})
        self.assertIn('next page elsewhere', str(refused.exception.code))

    # The signature step itself, with cosign standing in: a failed verification stops the promotion, and a passing one asked for main's image
    # workflow at the build's commit.
    def test_a_failed_signature_check_stops_the_promotion(self):
        step = next(step for step in self.steps() if 'cosign verify "$IMAGE@$DIGEST"' in step)
        run = textwrap.dedent(step.split('\n        run: |\n', 1)[1])
        for code in [1, 0]:
            with self.subTest(code=code), tempfile.TemporaryDirectory() as folder:
                commands = Path(folder) / 'commands'
                commands.mkdir()
                (commands / 'cosign').write_text('#!/bin/sh\nprintf "%s\\n" "$@" > "$CALLS"\nexit ' + str(code) + '\n')
                (commands / 'cosign').chmod(0o755)
                env = {'PATH': str(commands) + ':/usr/bin:/bin', 'CALLS': folder + '/calls', 'GITHUB_STEP_SUMMARY': folder + '/summary',
                       'GITHUB_REPOSITORY': 'Example/app', 'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'COMMIT': COMMIT}
                # GitHub runs a step's script with bash -e.
                result = subprocess.run(['bash', '-e', '-c', run], env=env, capture_output=True, text=True)
                self.assertEqual(result.returncode != 0, code != 0, result.stderr)
                self.assertEqual(Path(folder, 'summary').exists(), code == 0)
                arguments = Path(folder, 'calls').read_text().splitlines()
                self.assertEqual(arguments[:2], ['verify', 'ghcr.io/example/messages-server@' + NIGHTLY])
                self.assertIn('https://github.com/Example/app/.github/workflows/messages-server.yml@refs/heads/main', arguments)
                self.assertEqual(arguments[arguments.index('--certificate-github-workflow-sha') + 1], COMMIT)

    def test_verify_needs_every_stable_tag_on_the_digest(self):
        tags = 'latest\n'
        promoted = {tag: (NIGHTLY, INDEX) for tag in tags.split()}
        world = self.world()
        world['registry'] = promoted
        self.run_script('verify', world, {'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'TAGS': tags})
        for tag in tags.split():
            with self.subTest(tag=tag):
                world['registry'] = dict(promoted)
                world['registry'][tag] = (STABLE, INDEX)
                with self.assertRaises(SystemExit):
                    self.run_script('verify', world, {'IMAGE': 'ghcr.io/example/messages-server', 'DIGEST': NIGHTLY, 'TAGS': tags})

    def steps(self):
        """The promote workflow's steps, each as its text, in order."""
        text = PROMOTE_WORKFLOW.read_text()
        body = text.split('\n    steps:\n', 1)[1]
        return ['      - ' + step for step in body.split('\n      - ')[1:]]

    # Since the Linux release (2026-11-12): everything that can fail comes before a tag moves, and a dry run moves and publishes nothing.
    def test_workflow_checks_and_packages_before_a_tag_moves_and_publishes_after(self):
        steps = self.steps()
        def at(text):
            found = [i for i, step in enumerate(steps) if text in step]
            self.assertEqual(len(found), 1, text)
            return found[0]
        token = at('publish-linux.sh check')
        package = at('package-linux.sh --image')
        retag = at('docker buildx imagetools create')
        verify = at('promote-server-image.py verify')
        publish = at('publish-linux.sh publish')
        self.assertLess(at('check_install.py PromoteChecks LinuxPackageChecks'), at('promote-server-image.py check'))
        # Signed by main's image workflow at the build's commit (#181), checked in a dry run too, before anything else can fail or move.
        signed = at('cosign verify "$IMAGE@$DIGEST"')
        self.assertIn('--certificate-identity "https://github.com/$GITHUB_REPOSITORY/.github/workflows/messages-server.yml@refs/heads/main"', steps[signed])
        self.assertIn('--certificate-github-workflow-sha "$COMMIT"', steps[signed])
        self.assertLess(at('promote-server-image.py check'), signed)
        self.assertLess(signed, token)
        self.assertLess(token, package)
        self.assertLess(package, retag)
        self.assertLess(retag, verify)
        self.assertLess(verify, publish)
        # Every step that needs the release token, logs in, moves a tag or publishes is skipped in a dry run; only a dry run keeps the package.
        for i, step in enumerate(steps):
            moves = any(word in step for word in ['MESSAGES_SOURCE_RELEASE_TOKEN', 'imagetools', 'promote-server-image.py verify',
                                                  'docker/login-action', 'docker/setup-buildx-action', 'publish-linux.sh'])
            with self.subTest(step=i):
                self.assertEqual(moves, "if: ${{ !inputs.dry_run }}" in step, step)
                self.assertEqual('upload-artifact' in step, "if: ${{ inputs.dry_run }}" in step, step)
        # The token reaches gh through the environment alone, and no input or step output is put into a script's text.
        for step in steps:
            if '\n        run: ' in step:
                run = step.split('\n        run: ', 1)[1]
                self.assertNotIn('${{', run, step)
        self.assertNotIn('--clobber', PROMOTE_WORKFLOW.read_text())

    def test_only_a_real_promotion_joins_the_image_workflows_group(self):
        text = PROMOTE_WORKFLOW.read_text()
        group = text.split('\nconcurrency:\n  group: ', 1)[1].split('\n', 1)[0]
        self.assertEqual(group, "${{ inputs.dry_run && format('messages-server-promote-dry-run-{0}', github.run_id) || inputs.from_build && "
                                "format('messages-server-stable-{0}', github.run_id) || 'messages-server-ghcr' }}")
        self.assertIn('\n  workflow_call:\n', text)
        self.assertIn('\n      from_build:\n        type: boolean\n        required: false\n        default: false\n', text)
        self.assertIn('\n      dry_run:\n', text)
        self.assertIn('\n        default: false\n        type: boolean\n', text)

    # One channel (owner, 2026-11-26): every build is made stable by the promote workflow, after its image is published and its source is public.
    def test_every_build_is_made_stable_through_the_promote_workflow(self):
        text = WORKFLOW.read_text()
        stable = '\n' + text.split('\n  stable:\n', 1)[1]
        self.assertIn('\n    needs: [image, source]\n', stable)
        self.assertIn('\n    uses: ./.github/workflows/messages-server-promote.yml\n', stable)
        self.assertIn('\n      image: ${{ needs.image.outputs.exact }}\n      from_build: true\n', stable)
        self.assertIn('\n    secrets: inherit\n', stable)
        self.assertIn('\n      actions: read\n', stable)
        image = text.split('\n  image:\n', 1)[1].split('\n  stable:\n', 1)[0]
        self.assertIn('\n    outputs:\n      exact: ${{ steps.metadata.outputs.exact }}\n', image)
        # The workflow's own group holds the called promotion too, so a build's stable step never meets another build or a rollback.
        self.assertIn('\nconcurrency:\n  group: messages-server-ghcr\n', text)


PROMOTE_WORKFLOW = ROOT / '.github/workflows/messages-server-promote.yml'
PACKAGE_SCRIPT = ROOT / 'docker/messages-server/release/package-linux.sh'
PUBLISH_SCRIPT = ROOT / 'docker/messages-server/release/publish-linux.sh'
INSTALL_FILES = ['install.sh', 'uninstall.sh', 'update.sh', 'messages-server.service', 'messages-server-update.service',
                 'messages-server-update.timer', 'google.conf', 'README.md']
EXECUTABLE = {'messages-server', 'mlink', 'messenger-helper', 'instagram-helper', 'gmessages-helper', 'gvoice-helper',
              'messages-tailnet', 'install.sh', 'uninstall.sh', 'update.sh', 'createdump'}
PACKAGE_IMAGE = 'ghcr.io/example/messages-server@' + NIGHTLY
COMMIT_TIME = 1762934400
LONG_MODULE = 'github.com/example-organization/a-rather-long-module-name-for-the-door/v2@v2.13.0-20261101000000-0123456789ab'

# The package script's Docker: pull, create, the revision label, cp of /app from a stand-in tree, rm.
PACKAGE_DOCKER = r'''#!/usr/bin/env python3
import json, os, shutil, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
if a[:2] == ['buildx', 'create']:
    assert '--driver' in a and a[a.index('--driver') + 1] == 'remote', a
elif a[:3] == ['buildx', 'imagetools', 'inspect']:
    revision = os.environ.get('IMAGE_REVISION', '')
    labels = {'org.opencontainers.image.revision': revision} if revision else {}
    print(json.dumps({'linux/amd64': {'config': {'Labels': labels}}}))
elif a[:2] == ['buildx', 'build']:
    output = a[a.index('--output') + 1]
    assert output.startswith('type=local,dest='), a
    dockerfile = open(a[a.index('-f') + 1]).read()
    assert 'COPY --from=image /app/ /' in dockerfile, dockerfile
    shutil.copytree(os.environ['IMAGE_APP'], output[len('type=local,dest='):], symlinks=True, dirs_exist_ok=True)
elif a[:2] == ['buildx', 'rm']:
    pass
else:
    sys.exit('unexpected docker ' + ' '.join(a))
'''

# The publish script's gh, over a JSON file standing in for the public repository's releases. They are immutable once published, as the
# repository's are (2026-11-30): nothing is uploaded to a published release, and GitHub's lookup by tag finds only a published one.
PUBLISH_GH = r'''#!/usr/bin/env python3
import hashlib, json, os, re, sys
a = sys.argv[1:]
with open(os.environ['CALLS'], 'a') as log:
    log.write(json.dumps(a) + '\n')
path = os.environ['RELEASES']
state = json.load(open(path))
releases = state['releases']
def save():
    json.dump(state, open(path, 'w'))
def fail(text):
    sys.stderr.write('gh: ' + text + '\n')
    sys.exit(1)
def by_id(number):
    found = [release for release in releases if release['id'] == number]
    if not found:
        fail('Not Found (HTTP 404)')
    return found[0]
def starter_id(name):
    return str(2000000 + int(hashlib.sha256(name.encode()).hexdigest()[:8], 16) % 1000000)
def field(name):
    for flag in ('-f', '-F'):
        for index, word in enumerate(a[:-1]):
            if word == flag and a[index + 1].startswith(name + '='):
                return a[index + 1][len(name) + 1:]
    return None
repo = 'repos/example/source'
if a[0] == 'api':
    method = a[a.index('-X') + 1] if '-X' in a else 'GET'
    target = [word for word in a[1:] if word.startswith('repos/')][0]
    jq = a[a.index('--jq') + 1] if '--jq' in a else ''
    if state.get('auth') == 'expired':
        fail('Bad credentials (HTTP 401)')
    if target == repo and method == 'GET':
        print('example/source')
    elif target == repo + '/releases' and method == 'POST':
        if not state.get('write', True):
            fail('Resource not accessible by personal access token (HTTP 403)')
        assert field('draft') == 'true', a
        tag = field('tag_name')
        if tag.startswith('release-write-check-'):
            state['drafts'] = state.get('drafts', 0) + 1
            save()
            print(77)
        else:
            assert field('make_latest') == 'false', a
            number = 100 + len(releases)
            releases.append({'tag': tag, 'id': number, 'draft': True, 'assets': {}, 'title': field('name'), 'notes': field('body')})
            save()
            print(number)
    elif target == repo + '/releases/77' and method == 'DELETE':
        state['drafts'] -= 1
        save()
    elif target.startswith(repo + '/releases?') and method == 'GET':
        assert '--paginate' in a, a
        tag = re.search(r'tag_name == "([^"]+)"', jq).group(1)
        for release in releases:
            if release['tag'] == tag:
                print(str(release['id']) + ' ' + ('true' if release['draft'] else 'false'))
    elif target.startswith(repo + '/git/ref/tags/'):
        if target.rsplit('/', 1)[1] not in state['tags']:
            fail('Not Found (HTTP 404)')
        print('refs/tags/' + target.rsplit('/', 1)[1])
    elif target.startswith(repo + '/releases/tags/'):
        fail('unexpected lookup by tag, which finds no draft')
    elif target == repo + '/releases/latest':
        print(state.get('latest') or '')
    elif re.fullmatch(repo + r'/releases/\d+', target) and method == 'GET':
        release = by_id(int(target.rsplit('/', 1)[1]))
        for index, (name, digest) in enumerate(release['assets'].items()):
            print(name + ' uploaded ' + digest + ' ' + str(1000 + index))
        # An upload that failed part way, as GitHub leaves it: a starter with no digest, under an id of its own that removing another leaves as it is.
        for name in release.get('starters', []):
            print(name + ' starter - ' + starter_id(name))
    elif re.fullmatch(repo + r'/releases/assets/2\d{6}', target) and method == 'DELETE':
        asset = target.rsplit('/', 1)[1]
        holder = [release for release in releases if any(starter_id(name) == asset for name in release.get('starters', []))][0]
        assert holder['draft'], a
        holder['starters'] = [name for name in holder['starters'] if starter_id(name) != asset]
        save()
    elif re.fullmatch(repo + r'/releases/\d+', target) and method == 'PATCH':
        release = by_id(int(target.rsplit('/', 1)[1]))
        assert release['draft'] and field('draft') == 'false' and field('make_latest') == 'true', a
        release['draft'] = False
        state['latest'] = release['tag']
        save()
    else:
        fail('unexpected ' + method + ' ' + target)
elif a[0] == 'release':
    tag = a[2]
    assert a[a.index('--repo') + 1] == 'example/source', a
    found = [release for release in releases if release['tag'] == tag]
    if len(found) != 1:
        fail('release not found')
    release = found[0]
    if a[1] == 'upload':
        assert '--clobber' not in a, a
        for file in a[5:]:
            name = os.path.basename(file)
            if not release['draft']:
                fail('Cannot upload assets to an immutable release (HTTP 422)')
            if name in release['assets'] or name in release.get('starters', []):
                fail('asset under the same name already exists: ' + name)
            if state.get('upload_fails_at') == name:
                release.setdefault('starters', []).append(name)
                save()
                fail('upload failed (HTTP 502)')
            release['assets'][name] = 'sha256:' + hashlib.sha256(open(file, 'rb').read()).hexdigest()
            save()
    elif a[1] == 'edit':
        assert a[5:] == ['--latest'] and not release['draft'], a
        state['latest'] = tag
    else:
        fail('unexpected release ' + a[1])
    save()
else:
    fail('unexpected ' + a[0])
'''


class LinuxPackageChecks(unittest.TestCase):
    """docker/messages-server/release: the Linux package made from an image's /app, and its release. Docker and gh are stand-ins."""

    def fake_app(self, folder):
        app = folder / 'app'
        files = {
            'messages-server': 0o700, 'mlink': 0o755, 'messenger-helper': 0o755, 'instagram-helper': 0o755, 'gmessages-helper': 0o755,
            'gvoice-helper': 0o755, 'messages-tailnet': 0o755, 'createdump': 0o755, 'libSkiaSharp.so': 0o755, 'messages-server.dll': 0o600,
            'Zeta.dll': 0o664, 'alpha.dll': 0o644, 'messages-server.deps.json': 0o644,
            'licenses/THIRD_PARTY_NOTICES.md': 0o644, 'licenses/SMBLibrary/NOTICE.txt': 0o644, 'licenses/tailnet/go/LICENSE': 0o644,
            'licenses/tailnet/' + LONG_MODULE + '/LICENSE': 0o444,
            'install/assets/app-icon.png': 0o644, 'install/docker/messages-server/chrome-seccomp.json': 0o644,
        }
        for name, mode in files.items():
            target = app / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(('synthetic ' + name + '\n').encode())
            target.chmod(mode)
        (app / 'licenses').chmod(0o700)
        return app, [name for name in files if not name.startswith('install/')]

    def fake_source(self, folder):
        source = folder / 'source'
        for relative in ['docker/messages-server/systemd/' + name for name in INSTALL_FILES] + \
                        ['docker/messages-server/chrome-policy.json', 'docker/messages-server/proxmox/install-proxmox.sh']:
            target = source / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            text = (ROOT / relative).read_bytes().replace(b'\r\n', b'\n')
            # A Windows checkout: CRLF endings and a byte order mark, which the package must not carry.
            target.write_bytes(b'\xef\xbb\xbf' + text.replace(b'\n', b'\r\n'))
        project = source / 'src/MessageLink.App/MessageLink.App.csproj'
        project.parent.mkdir(parents=True)
        project.write_text('<Project>\r\n  <PropertyGroup>\r\n    <Version>0.1.453</Version>\r\n  </PropertyGroup>\r\n</Project>\r\n')
        return source

    def package(self, folder, app, source, out, image=PACKAGE_IMAGE, revision=COMMIT, extra_env=None):
        bin_dir = folder / 'bin'
        bin_dir.mkdir(exist_ok=True)
        (bin_dir / 'docker').write_text(PACKAGE_DOCKER)
        (bin_dir / 'docker').chmod(0o755)
        key = folder / 'signing-key'
        if not key.exists():
            subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', 'synthetic', '-f', str(key)], check=True)
        env = {'PATH': str(bin_dir) + ':/usr/local/bin:/usr/bin:/bin', 'CALLS': str(folder / 'calls'), 'IMAGE_APP': str(app),
               'IMAGE_REVISION': revision, 'GITHUB_OUTPUT': str(folder / 'output'), 'TMPDIR': str(folder),
               'MESSAGES_PACKAGE_SIGNING_KEY': str(key)}
        env.update(extra_env or {})
        return subprocess.run(['bash', str(PACKAGE_SCRIPT), '--image', image, '--commit', COMMIT, '--time', str(COMMIT_TIME),
                               '--source', str(source), '--out', str(out)], env=env, capture_output=True, text=True)

    def test_the_package_is_the_images_app_with_the_install_files_laid_out_as_packages_are(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            app, programs = self.fake_app(folder)
            source = self.fake_source(folder)
            out = folder / 'out'
            result = self.package(folder, app, source, out)
            self.assertEqual(result.returncode, 0, result.stderr)
            name = 'messages-server-0.1.453-linux-x64'
            self.assertEqual(sorted(path.name for path in out.iterdir()),
                             sorted([name + '.tar.gz', name + '.tar.gz.sha256', name + '.tar.gz.sig', 'messages-server-linux-x64.tar.gz',
                                     'messages-server-linux-x64.tar.gz.sha256', 'messages-server-linux-x64.tar.gz.sig', 'install-proxmox.sh', 'install-proxmox.sh.sig']))
            # Signed by the key it was given, as update.sh and install-proxmox.sh check it, under both names.
            public = (folder / 'signing-key.pub').read_text().split()
            (folder / 'allowed').write_text('message-link-release ' + public[0] + ' ' + public[1] + '\n')
            for signed in [name + '.tar.gz', 'messages-server-linux-x64.tar.gz']:
                with open(out / signed, 'rb') as body:
                    verify = subprocess.run(['ssh-keygen', '-Y', 'verify', '-f', str(folder / 'allowed'), '-I', 'message-link-release',
                                             '-n', 'message-link-package', '-s', str(out / (signed + '.sig'))], stdin=body, capture_output=True)
                self.assertEqual(verify.returncode, 0, verify.stderr)
            # The Proxmox installer's own signature, under its own namespace: it checks as the script, and never as a package.
            for namespace, passes in [('message-link-script', True), ('message-link-package', False)]:
                with open(out / 'install-proxmox.sh', 'rb') as body:
                    verify = subprocess.run(['ssh-keygen', '-Y', 'verify', '-f', str(folder / 'allowed'), '-I', 'message-link-release',
                                             '-n', namespace, '-s', str(out / 'install-proxmox.sh.sig')], stdin=body, capture_output=True)
                self.assertEqual(verify.returncode == 0, passes, namespace)
            archive = out / (name + '.tar.gz')
            data = archive.read_bytes()
            self.assertEqual(data[:3], b'\x1f\x8b\x08')
            self.assertEqual(data[4:8], b'\0\0\0\0', 'gzip carries a timestamp')
            self.assertFalse(data[3] & 0x08, 'gzip carries a file name')
            import hashlib
            digest = hashlib.sha256(data).hexdigest()
            self.assertEqual((out / (name + '.tar.gz.sha256')).read_text(), digest + '  ' + name + '.tar.gz\n')
            self.assertEqual((out / 'messages-server-linux-x64.tar.gz').read_bytes(), data)
            self.assertEqual((out / 'messages-server-linux-x64.tar.gz.sha256').read_text(), digest + '  messages-server-linux-x64.tar.gz\n')
            self.assertEqual((out / 'install-proxmox.sh').read_bytes(),
                             (ROOT / 'docker/messages-server/proxmox/install-proxmox.sh').read_bytes().replace(b'\r\n', b'\n'))
            self.assertIn('version=0.1.453\npackage=' + name + '\nsha256=' + digest + '\n', (folder / 'output').read_text())
            # Read through BuildKit alone (the runner has no Docker socket): linux/amd64 by digest, and the builder removed after.
            calls = [json.loads(line) for line in (folder / 'calls').read_text().splitlines()]
            self.assertTrue(all(call[0] == 'buildx' for call in calls), calls)
            self.assertEqual(calls[0][:2], ['buildx', 'create'])
            self.assertEqual(calls[0][-1], 'unix:///run/buildkit/buildkitd.sock')
            builder = calls[0][calls[0].index('--name') + 1]
            self.assertEqual(calls[1], ['buildx', 'imagetools', 'inspect', '--builder', builder, PACKAGE_IMAGE, '--format', '{{ json .Image }}'])
            build = calls[2]
            self.assertEqual(build[:2], ['buildx', 'build'])
            self.assertEqual(build[build.index('--platform') + 1], 'linux/amd64')
            self.assertEqual(calls[-1], ['buildx', 'rm', builder])

            with tarfile.open(archive, 'r:gz') as tar:
                members = tar.getmembers()
                contents = {member.name: tar.extractfile(member).read() for member in members if member.isfile()}
            names = [member.name for member in members]
            self.assertEqual(names[0], name)
            self.assertEqual(names, sorted(names, key=str.encode))
            folders = {name + '/' + '/'.join(parts[:i]) for parts in (program.split('/') for program in programs + INSTALL_FILES)
                       for i in range(1, len(parts))}
            expected = {name} | folders | {name + '/' + file for file in programs + INSTALL_FILES + ['chrome-policy.json']}
            self.assertEqual(set(names), expected)
            self.assertNotIn(name + '/install', names)
            self.assertTrue(any(len(entry) > 100 for entry in names))
            for member in members:
                with self.subTest(member=member.name):
                    relative = member.name[len(name) + 1:]
                    self.assertTrue(member.isdir() or member.isfile())
                    self.assertEqual((member.uid, member.gid, member.uname, member.gname), (0, 0, 'root', 'root'))
                    self.assertEqual(member.mtime, COMMIT_TIME)
                    self.assertEqual(member.mode, 0o755 if member.isdir() or relative in EXECUTABLE else 0o644)
                    self.assertNotIn('atime', member.pax_headers)
                    self.assertNotIn('ctime', member.pax_headers)
            for file in INSTALL_FILES + ['chrome-policy.json']:
                with self.subTest(file=file):
                    body = contents[name + '/' + file]
                    self.assertNotIn(b'\r', body)
                    self.assertFalse(body.startswith(b'\xef\xbb\xbf'))
            self.assertEqual(contents[name + '/messages-server'], b'synthetic messages-server\n')
            # install-proxmox.sh's own test of a package.
            self.assertRegex(name, r'^messages-server-[0-9A-Za-z.+-]+-linux-x64$')
            for member in ['install.sh', 'messages-server', 'messages-tailnet', 'gmessages-helper']:
                self.assertIn(name + '/' + member, contents)

            # The same image and commit give the same bytes, whatever the files' times and modes on the runner.
            os.utime(app / 'mlink', (1, 1))
            (app / 'alpha.dll').chmod(0o600)
            again = folder / 'again'
            result = self.package(folder, app, source, again)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual((again / (name + '.tar.gz')).read_bytes(), data)

    def test_anything_unexpected_stops_the_package(self):
        cases = {
            'an image named by tag': dict(image='ghcr.io/example/messages-server:latest'),
            'an image from another commit': dict(revision='e' * 40),
            'an image without its revision': dict(revision=''),
            'an app without the tailnet door': dict(remove='messages-tailnet'),
            'an app without mlink': dict(remove='mlink'),
            'a link in the app': dict(link='helper-link'),
            'an app that already holds install.sh': dict(add='install.sh'),
            'a checkout without the update': dict(source_remove='docker/messages-server/systemd/update.sh'),
            'a checkout without install-proxmox.sh': dict(source_remove='docker/messages-server/proxmox/install-proxmox.sh'),
            'a version that is not three numbers': dict(version='1.0'),
            'an output folder in use': dict(used=True),
        }
        for label, case in cases.items():
            with self.subTest(label), tempfile.TemporaryDirectory() as temp:
                folder = Path(temp)
                app, _ = self.fake_app(folder)
                source = self.fake_source(folder)
                if 'remove' in case:
                    (app / case['remove']).unlink()
                if 'link' in case:
                    (app / case['link']).symlink_to('messages-server')
                if 'add' in case:
                    (app / case['add']).write_text('from the image\n')
                if 'source_remove' in case:
                    (source / case['source_remove']).unlink()
                if 'version' in case:
                    (source / 'src/MessageLink.App/MessageLink.App.csproj').write_text('<Project><Version>' + case['version'] + '</Version></Project>')
                out = folder / 'out'
                if case.get('used'):
                    out.mkdir()
                    (out / 'old.tar.gz').write_text('old')
                result = self.package(folder, app, source, out, image=case.get('image', PACKAGE_IMAGE), revision=case.get('revision', COMMIT))
                self.assertNotEqual(result.returncode, 0, result.stdout)
                self.assertIn('package-linux: ', result.stderr)
                published = [path.name for path in out.iterdir()] if out.exists() else []
                self.assertFalse([name for name in published if name.endswith('.sha256')], published)

    def test_a_package_is_never_made_unsigned(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            app, _ = self.fake_app(folder)
            source = self.fake_source(folder)
            out = folder / 'out'
            result = self.package(folder, app, source, out, extra_env={'MESSAGES_PACKAGE_SIGNING_KEY': ''})
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('MESSAGES_PACKAGE_SIGNING_KEY', result.stderr)
            self.assertFalse(out.exists() and any(out.iterdir()))

    def test_the_updater_and_the_proxmox_installer_trust_one_release_key(self):
        import re
        keys = {path.name: re.findall(r"^signer='(ssh-ed25519 [A-Za-z0-9+/=]+)'$", path.read_text(), re.M)
                for path in [ROOT / 'docker/messages-server/systemd/update.sh', ROOT / 'docker/messages-server/proxmox/install-proxmox.sh']}
        self.assertTrue(all(len(found) == 1 for found in keys.values()), keys)
        self.assertEqual(len({found[0] for found in keys.values()}), 1, keys)
        update = (ROOT / 'docker/messages-server/systemd/update.sh').read_text()
        # Checked after the .sha256 and before anything is stopped or installed.
        self.assertLess(update.index('sha256sum -c'), update.index('ssh-keygen -Y verify'))
        self.assertLess(update.index('ssh-keygen -Y verify'), update.index('systemctl stop messages-server'))

    def built_assets(self, folder, version='0.1.453', body=b'package'):
        assets = folder / 'assets'
        assets.mkdir()
        import hashlib
        for name in ['messages-server-' + version + '-linux-x64.tar.gz', 'messages-server-linux-x64.tar.gz']:
            (assets / name).write_bytes(body)
            (assets / (name + '.sig')).write_text('signature of ' + name + '\n')
            (assets / (name + '.sha256')).write_text(hashlib.sha256(body).hexdigest() + '  ' + name + '\n')
        (assets / 'install-proxmox.sh').write_text('#!/usr/bin/env bash\n')
        (assets / 'install-proxmox.sh.sig').write_text('signature of install-proxmox.sh\n')
        return assets

    def gh(self, folder, state, arguments, token='synthetic'):
        bin_dir = folder / 'bin'
        bin_dir.mkdir(exist_ok=True)
        (bin_dir / 'gh').write_text(PUBLISH_GH)
        (bin_dir / 'gh').chmod(0o755)
        (folder / 'releases.json').write_text(json.dumps(state))
        calls = folder / 'calls'
        if calls.exists():
            calls.unlink()
        env = {'PATH': str(bin_dir) + ':/usr/local/bin:/usr/bin:/bin', 'CALLS': str(calls), 'RELEASES': str(folder / 'releases.json'),
               'GH_TOKEN': token, 'SOURCE_REPOSITORY': 'example/source', 'GITHUB_RUN_ID': '555', 'TMPDIR': str(folder)}
        result = subprocess.run(['bash', str(PUBLISH_SCRIPT)] + arguments, env=env, capture_output=True, text=True)
        after = json.loads((folder / 'releases.json').read_text())
        logged = [json.loads(line) for line in calls.read_text().splitlines()] if calls.exists() else []
        return result, after, logged

    def publish_arguments(self, assets, tag='src-' + COMMIT[:12]):
        return ['publish', '--tag', tag, '--version', '0.1.453', '--image', PACKAGE_IMAGE, '--assets', str(assets)]

    def test_the_token_is_checked_by_a_draft_made_and_removed_before_anything_moves(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, ['check'])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after.get('drafts'), 0)
            post = next(call for call in calls if 'POST' in call)
            self.assertIn('tag_name=release-write-check-555', post)
            self.assertNotIn('synthetic', json.dumps(calls) + result.stdout + result.stderr)
            for label, state, token in [('missing', {'releases': [], 'tags': []}, ''),
                                        ('expired', {'releases': [], 'tags': [], 'auth': 'expired'}, 'synthetic'),
                                        ('read only', {'releases': [], 'tags': [], 'write': False}, 'synthetic')]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, state, ['check'], token)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn('MESSAGES_SOURCE_RELEASE_TOKEN', result.stderr)
                    self.assertIn('docs/release.md', result.stderr)
                    self.assertFalse(after.get('drafts'))
                    if not token:
                        self.assertEqual(calls, [])

    def release(self, tag, assets, draft=False, number=50):
        return {'tag': tag, 'id': number, 'draft': draft, 'assets': assets, 'title': 'Message Link Server 0.1.453', 'notes': ''}

    def test_a_first_promotion_fills_a_draft_then_publishes_it_as_latest(self):
        tag = 'src-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            result, after, calls = self.gh(folder, {'releases': [self.release('src-older', {'x': 'sha256:1'})], 'tags': [tag], 'latest': 'src-older'},
                                          self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            release = next(release for release in after['releases'] if release['tag'] == tag)
            self.assertFalse(release['draft'])
            self.assertEqual(release['title'], 'Message Link Server 0.1.453')
            self.assertIn(PACKAGE_IMAGE, release['notes'])
            self.assertLessEqual(len(release['notes'].splitlines()), 2)
            self.assertEqual(set(release['assets']), {'messages-server-0.1.453-linux-x64.tar.gz', 'messages-server-0.1.453-linux-x64.tar.gz.sha256',
                                                      'messages-server-0.1.453-linux-x64.tar.gz.sig', 'messages-server-linux-x64.tar.gz',
                                                      'messages-server-linux-x64.tar.gz.sha256', 'messages-server-linux-x64.tar.gz.sig', 'install-proxmox.sh', 'install-proxmox.sh.sig'})
            self.assertEqual(after['latest'], tag)
            # Made as a draft, every file added to it, and only then published: a published release can't be added to.
            def at(test):
                return next(index for index, call in enumerate(calls) if test(call))
            made = at(lambda call: call[0] == 'api' and 'POST' in call)
            uploaded = at(lambda call: call[:2] == ['release', 'upload'])
            published = at(lambda call: call[0] == 'api' and 'PATCH' in call)
            self.assertLess(made, uploaded)
            self.assertLess(uploaded, published)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'create']])

    def test_a_release_promoted_again_keeps_its_files_and_a_stopped_draft_is_finished(self):
        tag = 'src-' + COMMIT[:12]
        import hashlib
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            names = sorted(path.name for path in assets.iterdir())
            def digest(name):
                return 'sha256:' + hashlib.sha256((assets / name).read_bytes()).hexdigest()
            # Promoted again or rolled back to: nothing is added or replaced, it only becomes latest.
            old = {name: 'sha256:' + '0' * 64 for name in names}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, old)], 'tags': [tag], 'latest': 'src-newer'}, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after['releases'][0]['assets'], old)
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'upload'] or 'POST' in call or 'PATCH' in call])
            # A run stopped during its upload leaves a draft nobody sees; the run again finds it, adds what is missing, then publishes it.
            state = {'releases': [], 'tags': [tag], 'latest': 'src-older', 'upload_fails_at': 'messages-server-linux-x64.tar.gz'}
            result, after, _ = self.gh(folder, state, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(after['latest'], 'src-older')
            self.assertTrue(after['releases'][0]['draft'])
            after.pop('upload_fails_at')
            result, after, calls = self.gh(folder, after, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(len(after['releases']), 1)
            self.assertFalse(after['releases'][0]['draft'])
            self.assertEqual(after['releases'][0]['assets'], {name: digest(name) for name in names})
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if 'POST' in call])
            # The failed upload GitHub left (a starter) was removed and that file uploaded again.
            self.assertEqual(after['releases'][0].get('starters'), [])
            self.assertTrue([call for call in calls if 'DELETE' in call and '/releases/assets/2' in call[-1]])
            # A draft holding every file, one of them other bytes, is not published either.
            whole = {name: digest(name) for name in names}
            whole['messages-server-linux-x64.tar.gz.sha256'] = 'sha256:' + '3' * 64
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, whole, draft=True)], 'tags': [tag], 'latest': 'src-older'},
                                          self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('different messages-server-linux-x64.tar.gz.sha256', result.stderr)
            self.assertTrue(after['releases'][0]['draft'])
            self.assertEqual(after['latest'], 'src-older')
            # A file an earlier attempt left in the draft with other bytes stops the run: no upload, not published, not latest.
            partial = {'messages-server-linux-x64.tar.gz': 'sha256:' + '1' * 64}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, partial, draft=True)], 'tags': [tag], 'latest': 'src-older'},
                                          self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('different messages-server-linux-x64.tar.gz', result.stderr)
            self.assertEqual(after['releases'][0]['assets'], partial)
            self.assertTrue(after['releases'][0]['draft'])
            self.assertEqual(after['latest'], 'src-older')

    def test_a_published_release_that_lacks_a_file_or_two_at_one_tag_stop_the_run(self):
        tag = 'src-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            for label, releases, words in [('published without a file', [self.release(tag, {'install-proxmox.sh': 'sha256:' + '2' * 64})], 'lacks'),
                                           ('two at one tag', [self.release(tag, {}, draft=True), self.release(tag, {}, draft=True, number=51)], 'more than one')]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, {'releases': releases, 'tags': [tag], 'latest': 'src-older'}, self.publish_arguments(assets))
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(words, result.stderr)
                    self.assertEqual(after['releases'], releases)
                    self.assertEqual(after['latest'], 'src-older')
                    self.assertFalse([call for call in calls if call[:2] == ['release', 'upload'] or 'PATCH' in call])

    # A rollback to a release published before the installer was signed (#330): it lacks install-proxmox.sh.sig alone, and still becomes the latest.
    def test_a_rollback_to_a_release_from_before_the_installers_signature_becomes_latest(self):
        import hashlib
        tag = 'src-' + COMMIT[:12]
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            held = {path.name: 'sha256:' + hashlib.sha256(path.read_bytes()).hexdigest() for path in assets.iterdir() if path.name != 'install-proxmox.sh.sig'}
            result, after, calls = self.gh(folder, {'releases': [self.release(tag, held)], 'tags': [tag], 'latest': 'src-older'}, self.publish_arguments(assets))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(after['latest'], tag)
            self.assertFalse([call for call in calls if call[:2] == ['release', 'upload']])

    def test_publish_refuses_what_is_not_a_package(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            assets = self.built_assets(folder)
            for label, arguments in [('a tag that is not src-', self.publish_arguments(assets, tag='v0.1.453')),
                                     ('a missing file', self.publish_arguments(folder / 'nowhere'))]:
                with self.subTest(label):
                    result, after, calls = self.gh(folder, {'releases': [], 'tags': ['v0.1.453']}, arguments)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertEqual(after['releases'], [])
            # A commit the source repository has no tag for: no release is made (a draft's publication would make the tag at the default branch).
            result, after, calls = self.gh(folder, {'releases': [], 'tags': []}, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('no tag', result.stderr)
            self.assertEqual(after['releases'], [])
            (assets / 'install-proxmox.sh').unlink()
            result, after, calls = self.gh(folder, {'releases': [], 'tags': ['src-' + COMMIT[:12]]}, self.publish_arguments(assets))
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(calls, [])


UPDATE_SCRIPT = ROOT / 'docker/messages-server/systemd/update.sh'
UPDATE_CURL = r'''#!/usr/bin/env python3
import os, pathlib, shutil, sys
a = sys.argv[1:]
target = a[a.index('-o') + 1]
url = next(arg for arg in a if arg.startswith('https://'))
served = pathlib.Path(os.environ['SERVED']) / url.rsplit('/', 1)[1]
if not served.exists():
    sys.exit(22)
shutil.copyfile(served, target)
'''


class UpdateChecks(unittest.TestCase):
    """systemd/update.sh on a stand-in host: its paths in a temporary folder, id, systemctl and curl stand-ins, the package's signature checked for real."""

    def run_update(self, version, installed='0.1.600', allow_older=False, built=2_000_000_000, installed_built=None):
        import hashlib
        import re
        with tempfile.TemporaryDirectory(prefix='messages-update-check-') as temp:
            root = Path(temp)
            key = root / 'key'
            subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', 'synthetic', '-f', str(key)], check=True)
            public = ' '.join((root / 'key.pub').read_text().split()[:2])
            script = UPDATE_SCRIPT.read_text()
            script = re.sub(r"^signer='[^']*'$", lambda _: "signer='" + public + "'", script, flags=re.M)
            for host in ['/opt/messages-server', '/etc/messages-server/update', '/var/tmp', '/etc/systemd/system']:
                script = script.replace(host, str(root / host.lstrip('/')))
            (root / 'update.sh').write_text(script)
            (root / 'var/tmp').mkdir(parents=True)
            app = root / 'opt/messages-server'
            app.mkdir(parents=True)
            (app / 'messages-server').write_text('#!/bin/sh\n')
            (app / 'messages-server').chmod(0o755)
            if installed is not None:
                (app / '.package-version').write_text(installed + '\n')
            if installed_built is not None:
                (app / '.package-built').write_text(str(installed_built) + '\n')
            settings = root / 'etc/messages-server/update'
            settings.parent.mkdir(parents=True)
            settings.write_text('MESSAGES_RELEASE_URL=https://example.test/messages-server-linux-x64.tar.gz\n' + ('MESSAGES_ALLOW_OLDER=1\n' if allow_older else ''))
            # The package: one top folder whose install.sh says it ran, signed as package-linux.sh signs it.
            folder = root / 'build' / ('messages-server-' + version + '-linux-x64')
            folder.mkdir(parents=True)
            (folder / 'install.sh').write_text('#!/bin/sh\necho "$(basename "$(dirname "$0")")" > "' + str(root / 'installed') + '"\n')
            (folder / 'messages-server').write_text('#!/bin/sh\n')
            for name in ['install.sh', 'messages-server']:
                (folder / name).chmod(0o755)
            os.utime(folder, (built, built))
            served = root / 'served'
            served.mkdir()
            package = served / 'messages-server-linux-x64.tar.gz'
            with tarfile.open(package, 'w:gz') as archive:
                archive.add(folder, arcname=folder.name)
            (served / (package.name + '.sha256')).write_text(hashlib.sha256(package.read_bytes()).hexdigest() + '  ' + package.name + '\n')
            subprocess.run(['ssh-keygen', '-q', '-Y', 'sign', '-f', str(key), '-n', 'message-link-package', str(package)], check=True, capture_output=True)
            commands = root / 'commands'
            commands.mkdir()
            for name, source in {'curl': UPDATE_CURL, 'id': '#!/bin/sh\necho 0\n',
                                 'systemctl': '#!/bin/sh\n[ "$1" = is-active ] && exit 3\nexit 0\n'}.items():
                (commands / name).write_text(source)
                (commands / name).chmod(0o755)
            result = subprocess.run(['sh', str(root / 'update.sh')], env={'PATH': str(commands) + ':/usr/bin:/bin', 'SERVED': str(served)},
                                    capture_output=True, text=True, timeout=30)
            ran = (root / 'installed').read_text().strip() if (root / 'installed').exists() else None
            return result, ran

    def test_an_older_release_is_refused_unless_allowed(self):
        result, ran = self.run_update('0.1.599')
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(ran)
        self.assertIn('0.1.599, older than the installed 0.1.600; nothing was updated', result.stderr)
        result, ran = self.run_update('0.1.599', allow_older=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(ran, 'messages-server-0.1.599-linux-x64')
        self.assertIn('MESSAGES_ALLOW_OLDER=1 allows it', result.stdout)

    def test_a_newer_same_or_unknown_release_is_installed(self):
        # Numbers compare as numbers: 0.1.1000 is newer than 0.1.999. The same version (a later build of it) and a host whose version is unknown take it.
        for version, installed in [('0.1.601', '0.1.600'), ('0.1.1000', '0.1.999'), ('0.2.0', '0.1.999'), ('0.1.600', '0.1.600'), ('0.1.1', None)]:
            with self.subTest(version=version, installed=installed):
                result, ran = self.run_update(version, installed=installed)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(ran, 'messages-server-' + version + '-linux-x64')

    # Builds of main between releases share a version: the commit time the package's entries carry orders them, so an earlier build of the installed
    # version is refused too, and a later one taken.
    def test_an_earlier_build_of_the_same_version_is_refused(self):
        result, ran = self.run_update('0.1.600', built=1_900_000_000, installed_built=2_000_000_000)
        self.assertNotEqual(result.returncode, 0)
        self.assertIsNone(ran)
        self.assertIn('0.1.600 (an earlier build), older than the installed 0.1.600', result.stderr)
        for built, installed_built in [(2_100_000_000, 2_000_000_000), (2_000_000_000, 2_000_000_000), (1_900_000_000, None)]:
            with self.subTest(built=built, installed_built=installed_built):
                result, ran = self.run_update('0.1.600', built=built, installed_built=installed_built)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(ran, 'messages-server-0.1.600-linux-x64')

    def test_a_version_that_is_not_three_numbers_is_refused(self):
        for version in ['0.1', '0.1.2.3', 'latest', '0.1.x']:
            with self.subTest(version=version):
                result, ran = self.run_update(version)
                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(ran)
                self.assertIn('not three numbers', result.stderr)

    def test_install_keeps_the_version_its_folder_names(self):
        install = (ROOT / 'docker/messages-server/systemd/install.sh').read_text()
        self.assertIn('version=${here##*/messages-server-}; printf \x27%s\\n\x27 "${version%-linux-x64}" > "$app.new/.package-version"', install)
        self.assertIn('stat -c %Y "$here" > "$app.new/.package-built"', install)
        self.assertLess(install.index('.package-version'), install.index('mv "$app.new" "$app"'))


if __name__ == '__main__':
    unittest.main(verbosity=2)
