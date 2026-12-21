#!/usr/bin/env python3
"""SDK recovery trust-boundary and offline end-to-end tests; no GitHub writes."""
from contextlib import redirect_stderr
import copy
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit
import zipfile

ROOT = Path(__file__).resolve().parents[1]
HELPER = ROOT / 'tools/recover-sdk-assets.py'
RELEASE_ASSETS = ROOT / 'tools/release-assets.py'
MODULE = runpy.run_path(str(HELPER))
VALIDATE = MODULE['validate_producer']


def sha_bytes(data):
    return hashlib.sha256(data).hexdigest()


def make_sdk_jobs():
    names = [
        'validate',
        'crates',
        'nuget',
        'tool-assets',
        'conformance / Helper Rust MSRV 1.85',
    ] + [
        f'conformance / {kind} {os_name} / {tfm}'
        for kind in ['SDK', 'Canonical SDK']
        for os_name in ['ubuntu-latest', 'windows-latest']
        for tfm in ['net8.0', 'net10.0']
    ]
    return [dict(name=n, status='completed', conclusion='success') for n in names] + [
        dict(name='release', status='completed', conclusion='failure')
    ]


class ProducerTests(unittest.TestCase):
    def setUp(self):
        self.source = 'a' * 40
        self.tag = 'driver-sdk-v0.4.0-alpha.4'
        self.repo = 'example/instrument-components'
        self.run = dict(
            id=123,
            repository=dict(full_name=self.repo),
            event='push',
            path='.github/workflows/driver-sdk-preview.yml',
            head_sha=self.source,
            head_branch=self.tag,
            status='completed',
            conclusion='failure',
        )
        self.jobs = make_sdk_jobs()
        self.artifacts = [
            dict(
                id=456,
                name='sdk-tool-assets',
                expired=False,
                digest='sha256:' + 'b' * 64,
                workflow_run=dict(id=123, head_sha=self.source),
            )
        ]

    def validate(self, run_id=123):
        return VALIDATE(self.run, self.jobs, self.artifacts, repository=self.repo, source=self.source, tag=self.tag, run_id=run_id)

    def test_only_asset_failure_is_recoverable(self):
        self.assertEqual(len(self.jobs), 14)
        self.assertEqual(self.validate()['id'], 456)
        self.jobs[-1]['conclusion'] = 'timed_out'
        self.assertEqual(self.validate()['id'], 456)

    def test_wrong_producer_identity_rejected(self):
        for key, value in [
            ('event', 'pull_request'),
            ('path', '.github/workflows/other.yml'),
            ('head_sha', 'c' * 40),
            ('head_branch', 'other-tag'),
            ('status', 'in_progress'),
            ('id', 999),
            ('id', True),
        ]:
            with self.subTest(key=key, value=value):
                original = self.run[key]
                self.run[key] = value
                with self.assertRaises(ValueError):
                    self.validate()
                self.run[key] = original
        self.run['repository']['full_name'] = 'other/repository'
        with self.assertRaises(ValueError):
            self.validate()
        self.run['repository'] = None
        with self.assertRaises(ValueError):
            self.validate()

    def test_missing_or_failed_qualification_rejected(self):
        original = copy.deepcopy(self.jobs)
        for idx in range(len(original) - 1):
            with self.subTest(failed=original[idx]['name']):
                self.jobs = copy.deepcopy(original)
                self.jobs[idx]['conclusion'] = 'failure'
                with self.assertRaises(ValueError):
                    self.validate()
        for change in ['missing', 'duplicate', 'skipped', 'running', 'release-skipped']:
            with self.subTest(change=change):
                self.jobs = copy.deepcopy(original)
                if change == 'missing':
                    self.jobs.pop(0)
                elif change == 'duplicate':
                    self.jobs[0] = copy.deepcopy(self.jobs[1])
                elif change == 'running':
                    self.jobs[0]['status'] = 'in_progress'
                elif change == 'release-skipped':
                    self.jobs[-1]['conclusion'] = 'skipped'
                else:
                    self.jobs[0]['conclusion'] = change
                with self.assertRaises(ValueError):
                    self.validate()

    def test_wrong_artifact_rejected(self):
        original = copy.deepcopy(self.artifacts)
        for change in ['missing', 'duplicate', 'expired', 'expired-null', 'digest', 'source', 'run', 'wf-non-dict', 'wf-id-bool', 'art-id-bool', 'art-id-str']:
            with self.subTest(change=change):
                self.artifacts = copy.deepcopy(original)
                orig_run_id = self.run['id']
                if change == 'missing':
                    self.artifacts = []
                elif change == 'duplicate':
                    self.artifacts *= 2
                elif change == 'expired':
                    self.artifacts[0]['expired'] = True
                elif change == 'expired-null':
                    self.artifacts[0]['expired'] = None
                elif change == 'digest':
                    self.artifacts[0]['digest'] = 'sha256:bad'
                elif change == 'source':
                    self.artifacts[0]['workflow_run']['head_sha'] = 'c' * 40
                elif change == 'wf-non-dict':
                    self.artifacts[0]['workflow_run'] = 'not-a-dict'
                elif change == 'wf-id-bool':
                    self.run['id'] = 1
                    self.artifacts[0]['workflow_run']['id'] = True
                elif change == 'art-id-bool':
                    self.artifacts[0]['id'] = True
                elif change == 'art-id-str':
                    self.artifacts[0]['id'] = '456'
                else:
                    self.artifacts[0]['workflow_run']['id'] = 999
                with self.assertRaises(ValueError):
                    self.validate(run_id=self.run['id'])
                self.run['id'] = orig_run_id


class EndToEndRecoveryTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.base = Path(scratch.name)
        self.real_run = subprocess.run
        self.repo_name = 'example/instrument-components'
        self.git_env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=os.devnull)

    def git(self, cwd, *args):
        return subprocess.check_output(
            ['git', '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false', *map(str, args)],
            cwd=cwd,
            env=self.git_env,
            text=True,
            stderr=subprocess.PIPE,
        ).strip()

    def setup_repo(self, *, tag, sdk_version, py_version):
        remote = self.base / f'remote-{tag}.git'
        seed = self.base / f'seed-{tag}'
        checkout = self.base / f'checkout-{tag}'
        self.git(self.base, 'init', '--bare', remote)
        self.git(self.base, 'init', seed)
        self.git(seed, 'config', 'user.name', 'Recovery Test')
        self.git(seed, 'config', 'user.email', 'recovery@example.invalid')
        (seed / 'tools/driver-tools/src/instrument_driver_tools').mkdir(parents=True)
        shutil.copy2(HELPER, seed / 'tools/recover-sdk-assets.py')
        shutil.copy2(RELEASE_ASSETS, seed / 'tools/release-assets.py')
        (seed / 'tools/driver-tools/pyproject.toml').write_text(
            f'[project]\nname = "instrument-driver-tools"\nversion = "{py_version}"\n',
            encoding='utf-8',
        )
        init_bytes = f'VERSION = "{sdk_version}"\n'.encode('utf-8')
        (seed / 'tools/driver-tools/src/instrument_driver_tools/__init__.py').write_bytes(init_bytes)
        (seed / 'tools/validate-sdk-release.py').write_text(
            'import argparse\n'
            'p = argparse.ArgumentParser()\n'
            'p.add_argument("--tag", required=True)\n'
            'p.add_argument("--stable-candidate", action="store_true")\n'
            'a = p.parse_args()\n'
            'v = a.tag.removeprefix("driver-sdk-v")\n'
            'if ("-" in v) == a.stable_candidate: raise SystemExit("channel mismatch")\n'
            'print(v)\n',
            encoding='utf-8',
        )
        expected_stable = '-' not in sdk_version
        (seed / 'tools/validate-helpers-release.py').write_text(
            'import argparse\n'
            'p = argparse.ArgumentParser()\n'
            'p.add_argument("--stable-candidate", action="store_true")\n'
            'a = p.parse_args()\n'
            f'if a.stable_candidate != {expected_stable!r}: raise SystemExit("helper channel mismatch")\n'
            'print("0.1.0")\n',
            encoding='utf-8',
        )
        self.git(seed, 'add', '.')
        self.git(seed, 'commit', '-m', 'seed')
        commit = self.git(seed, 'rev-parse', 'HEAD')
        self.git(seed, 'tag', '-a', tag, '-m', 'release tag')
        self.git(seed, 'push', remote, 'HEAD:refs/heads/latest', f'refs/tags/{tag}')
        self.git(remote, 'symbolic-ref', 'HEAD', 'refs/heads/latest')
        self.git(self.base, 'clone', '--no-tags', remote, checkout)
        self.last_remote = remote
        self.last_seed = seed
        return checkout, commit, init_bytes

    def build_artifact_zip(self, *, wheel_name, init_bytes, sums_override=None, extra_member=None, extra_wheel_members=None):
        dist_info = wheel_name.removesuffix('-py3-none-any.whl') + '.dist-info'
        wheel_buf = io.BytesIO()
        with zipfile.ZipFile(wheel_buf, 'w') as wz:
            wz.writestr('instrument_driver_tools/__init__.py', init_bytes)
            wz.writestr(f'{dist_info}/METADATA', b'Name: instrument-driver-tools\n')
            for member in extra_wheel_members or []:
                wz.writestr(*member)
        wheel_bytes = wheel_buf.getvalue()
        sums_bytes = sums_override if sums_override is not None else f'{sha_bytes(wheel_bytes)}  {wheel_name}\n'.encode('utf-8')
        zip_buf = io.BytesIO()
        with zipfile.ZipFile(zip_buf, 'w') as az:
            az.writestr(wheel_name, wheel_bytes)
            az.writestr('SHA256SUMS', sums_bytes)
            if extra_member is not None:
                az.writestr(*extra_member)
        return zip_buf.getvalue(), {wheel_name: wheel_bytes, 'SHA256SUMS': sums_bytes}

    def run_recovery(
        self,
        *,
        checkout,
        commit,
        tag,
        artifact_zip,
        out,
        manifest=None,
        jobs=None,
        total_jobs_override=None,
        remote_page_override=None,
        download_override=None,
        default_branch='latest',
    ):
        jobs = jobs if jobs is not None else make_sdk_jobs()
        artifact_digest = 'sha256:' + sha_bytes(artifact_zip)
        run_obj = dict(
            id=501,
            repository=dict(full_name=self.repo_name),
            event='push',
            path='.github/workflows/driver-sdk-preview.yml',
            head_sha=commit,
            head_branch=tag,
            status='completed',
            conclusion='failure',
        )
        artifact_obj = dict(
            id=701,
            name='sdk-tool-assets',
            expired=False,
            digest=artifact_digest,
            workflow_run=dict(id=501, head_sha=commit),
        )
        remote_releases = {}
        gh_calls = []
        self.last_gh_calls = gh_calls

        def fake_run(args, **kwargs):
            cmd = [str(x) for x in args]
            if cmd[0] == 'git':
                merged_env = dict(kwargs.get('env') or os.environ)
                merged_env.update(self.git_env)
                return self.real_run(cmd, **{**kwargs, 'env': merged_env})
            if cmd[0] == sys.executable and len(cmd) >= 2 and Path(cmd[1]).name == 'release-assets.py':
                old_cwd = Path.cwd()
                old_argv = sys.argv
                buf = io.StringIO()
                code = 0
                try:
                    os.chdir(kwargs['cwd'])
                    sys.argv = cmd[1:]
                    runpy.run_path(cmd[1], run_name='__main__')
                except SystemExit as exc:
                    code = exc.code if isinstance(exc.code, int) else 1
                except Exception as exc:
                    buf.write(f'{type(exc).__name__}: {exc}\n')
                    code = 1
                finally:
                    os.chdir(old_cwd)
                    sys.argv = old_argv
                if kwargs.get('stdout') is not None and hasattr(kwargs['stdout'], 'write'):
                    kwargs['stdout'].write(buf.getvalue())
                return subprocess.CompletedProcess(cmd, code, buf.getvalue(), '')
            if cmd[0] == sys.executable:
                return self.real_run(cmd, **kwargs)
            self.assertEqual(cmd[0], 'gh')
            gh_calls.append(cmd)
            if cmd[1] == 'api':
                path = cmd[2]
                if path == f'repos/{self.repo_name}':
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(default_branch=default_branch)), '')
                if path == f'repos/{self.repo_name}/actions/runs/501':
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(run_obj), '')
                if path.startswith(f'repos/{self.repo_name}/actions/runs/501/jobs'):
                    total = total_jobs_override if total_jobs_override is not None else len(jobs)
                    page_num = int(parse_qs(urlsplit(path).query)['page'][0])
                    mid = len(jobs) // 2
                    batch = jobs[:mid] if page_num == 1 else (jobs[mid:] if page_num == 2 else [])
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(total_count=total, jobs=batch)), '')
                if path.startswith(f'repos/{self.repo_name}/actions/runs/501/artifacts'):
                    page_num = int(parse_qs(urlsplit(path).query)['page'][0])
                    batch = [artifact_obj] if page_num == 1 else []
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(total_count=1, artifacts=batch)), '')
                if path == f'repos/{self.repo_name}/actions/artifacts/701/zip':
                    kwargs['stdout'].write(artifact_zip)
                    return subprocess.CompletedProcess(cmd, 0, b'', b'')
                if path == f'repos/{self.repo_name}/releases/tags/{tag}':
                    if tag not in remote_releases:
                        return subprocess.CompletedProcess(cmd, 1, '', 'gh: Not Found (HTTP 404)')
                    page = copy.deepcopy(remote_releases[tag])
                    page.pop('_bytes', None)
                    if remote_page_override is not None:
                        page.update(remote_page_override)
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(page), '')
                raise AssertionError('Unexpected gh api path: ' + path)
            if cmd[1:3] == ['repo', 'view']:
                return subprocess.CompletedProcess(cmd, 0, self.repo_name + '\n', '')
            if cmd[1:3] == ['release', 'view']:
                if tag not in remote_releases:
                    return subprocess.CompletedProcess(cmd, 1, '', 'release not found')
                rel = remote_releases[tag]
                view = dict(
                    tagName=rel['tag_name'],
                    isPrerelease=rel['prerelease'],
                    isDraft=rel['draft'],
                    assets=[dict(name=a['name']) for a in rel['assets']],
                )
                return subprocess.CompletedProcess(cmd, 0, json.dumps(view), '')
            if cmd[1:3] == ['release', 'create']:
                remote_releases[tag] = dict(
                    tag_name=tag,
                    prerelease='--prerelease' in cmd,
                    draft=False,
                    html_url=f'https://github.com/{self.repo_name}/releases/tag/{tag}',
                    assets=[],
                    _bytes={},
                )
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[1:3] == ['release', 'upload']:
                upload_path = Path(cmd[4])
                rel = remote_releases[tag]
                rel['assets'].append(dict(name=upload_path.name))
                rel['_bytes'][upload_path.name] = upload_path.read_bytes()
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[1:3] == ['release', 'download']:
                pattern = cmd[cmd.index('--pattern') + 1]
                target_dir = Path(cmd[cmd.index('--dir') + 1])
                data = download_override[pattern] if download_override and pattern in download_override else remote_releases[tag]['_bytes'][pattern]
                (target_dir / pattern).write_bytes(data)
                return subprocess.CompletedProcess(cmd, 0, '', '')
            raise AssertionError('Unexpected gh call: ' + str(cmd))

        argv = [
            str(checkout / 'tools/recover-sdk-assets.py'),
            '--tag', tag,
            '--producer-run-id', '501',
            '--source', commit,
            '--output', str(out),
        ]
        if manifest is not None:
            argv.extend(['--stable-manifest', str(manifest)])
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': self.repo_name, 'GITHUB_RUN_ID': '901', 'GITHUB_ACTOR': 'tester'}), \
             patch.object(subprocess, 'run', fake_run), \
             patch.object(sys, 'argv', argv):
            runpy.run_path(str(checkout / 'tools/recover-sdk-assets.py'), run_name='__main__')
        return gh_calls

    def test_preview_and_stable_end_to_end(self):
        for tag, sdk_ver, py_ver, stable in [
            ('driver-sdk-v0.4.0-alpha.4', '0.4.0-alpha.4', '0.4.0a4', False),
            ('driver-sdk-v0.4.0-rc.1', '0.4.0-rc.1', '0.4.0rc1', False),
            ('driver-sdk-v0.4.0', '0.4.0', '0.4.0', True),
        ]:
            with self.subTest(tag=tag, stable=stable):
                checkout, commit, init_bytes = self.setup_repo(tag=tag, sdk_version=sdk_ver, py_version=py_ver)
                wheel = f'instrument_driver_tools-{py_ver}-py3-none-any.whl'
                artifact_zip, files = self.build_artifact_zip(wheel_name=wheel, init_bytes=init_bytes)
                manifest = None
                if stable:
                    manifest = self.base / f'approved-{tag}.json'
                    manifest.write_text(
                        json.dumps(dict(tag=tag, sourceCommit=commit, assets={k: sha_bytes(v) for k, v in files.items()})),
                        encoding='utf-8',
                    )
                out = self.base / f'out-{tag}'
                if stable:
                    out.mkdir()  # Existing empty output directory is accepted.
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=out, manifest=manifest)
                proof = json.loads((out / 'recovery.json').read_text(encoding='utf-8'))
                self.assertEqual(proof['stage'], 'original-assets-published-and-identity-verified')
                self.assertEqual(proof['channel'], 'stable' if stable else 'preview')
                self.assertIs(proof['hardwareValidated'], False)
                if stable:
                    self.assertEqual(proof['stableManifestSha256'], sha_bytes(manifest.read_bytes()))
                else:
                    self.assertNotIn('stableManifestSha256', proof)
                self.assertEqual(proof['verifiedRemoteAssets'], {k: sha_bytes(v) for k, v in files.items()})
                self.assertFalse((out / 'payload').exists())
                worktrees = self.git(checkout, 'worktree', 'list')
                self.assertEqual(len(worktrees.splitlines()), 1)

    def test_remote_default_branch_refreshed_for_ancestry(self):
        tag = 'driver-sdk-v0.4.0'
        checkout, commit1, init_bytes = self.setup_repo(tag=tag, sdk_version='0.4.0', py_version='0.4.0')
        remote, seed = self.last_remote, self.last_seed
        wheel = 'instrument_driver_tools-0.4.0-py3-none-any.whl'

        # Advance remote default branch with a new commit unseen by checkout's stale origin/latest.
        tag2 = 'driver-sdk-v0.4.1'
        wheel2 = 'instrument_driver_tools-0.4.1-py3-none-any.whl'
        (seed / 'tools/driver-tools/pyproject.toml').write_text(
            '[project]\nname = "instrument-driver-tools"\nversion = "0.4.1"\n',
            encoding='utf-8',
        )
        self.git(seed, 'add', 'tools/driver-tools/pyproject.toml')
        self.git(seed, 'commit', '-m', 'advance default branch')
        commit2 = self.git(seed, 'rev-parse', 'HEAD')
        self.git(seed, 'tag', '-a', tag2, '-m', 'newer release tag')
        self.git(seed, 'push', remote, 'HEAD:refs/heads/latest', f'refs/tags/{tag2}')
        artifact_zip2, files2 = self.build_artifact_zip(wheel_name=wheel2, init_bytes=init_bytes)
        manifest2 = self.base / 'approved-adv.json'
        manifest2.write_text(
            json.dumps(dict(tag=tag2, sourceCommit=commit2, assets={k: sha_bytes(v) for k, v in files2.items()})),
            encoding='utf-8',
        )
        out_adv = self.base / 'out-adv'
        self.run_recovery(checkout=checkout, commit=commit2, tag=tag2, artifact_zip=artifact_zip2, out=out_adv, manifest=manifest2)
        self.assertEqual(json.loads((out_adv / 'recovery.json').read_text(encoding='utf-8'))['sourceCommit'], commit2)
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Replace remote default branch with an unrelated history so commit1 (still in stale origin/latest) is rejected.
        orphan = self.base / 'orphan-seed'
        self.git(self.base, 'init', orphan)
        self.git(orphan, 'config', 'user.name', 'Recovery Test')
        self.git(orphan, 'config', 'user.email', 'recovery@example.invalid')
        (orphan / 'README.md').write_text('new root\n', encoding='utf-8')
        self.git(orphan, 'add', 'README.md')
        self.git(orphan, 'commit', '-m', 'unrelated default branch')
        self.git(orphan, 'push', '--force', remote, 'HEAD:refs/heads/latest')
        artifact_zip1, files1 = self.build_artifact_zip(wheel_name=wheel, init_bytes=init_bytes)
        manifest1 = self.base / 'approved-stale.json'
        manifest1.write_text(
            json.dumps(dict(tag=tag, sourceCommit=commit1, assets={k: sha_bytes(v) for k, v in files1.items()})),
            encoding='utf-8',
        )
        out_stale = self.base / 'out-stale'
        with self.assertRaises(subprocess.CalledProcessError):
            self.run_recovery(checkout=checkout, commit=commit1, tag=tag, artifact_zip=artifact_zip1, out=out_stale, manifest=manifest1)
        self.assertFalse((out_stale / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

    def test_channel_and_input_negative_controls(self):
        tag = 'driver-sdk-v0.4.0'
        checkout, commit, init_bytes = self.setup_repo(tag=tag, sdk_version='0.4.0', py_version='0.4.0')
        wheel = 'instrument_driver_tools-0.4.0-py3-none-any.whl'
        artifact_zip, files = self.build_artifact_zip(wheel_name=wheel, init_bytes=init_bytes)
        manifest = self.base / 'approved.json'
        manifest.write_text(
            json.dumps(dict(tag=tag, sourceCommit=commit, assets={k: sha_bytes(v) for k, v in files.items()})),
            encoding='utf-8',
        )
        # Stable tag without manifest fails before creating output.
        out_missing = self.base / 'out-no-manifest'
        with self.assertRaisesRegex(ValueError, 'Expected SDK preview tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=out_missing)
        self.assertFalse(out_missing.exists())

        # Preview tag with manifest fails before creating output.
        out_preview_manifest = self.base / 'out-preview-manifest'
        with self.assertRaisesRegex(ValueError, 'Expected stable SDK tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag='driver-sdk-v0.4.0-alpha.4', artifact_zip=artifact_zip, out=out_preview_manifest, manifest=manifest)
        self.assertFalse(out_preview_manifest.exists())

        # Output path containing '#' fails fast.
        out_hash = self.base / 'out#bad'
        with self.assertRaisesRegex(ValueError, 'Separate empty recovery output'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=out_hash, manifest=manifest)
        self.assertFalse(out_hash.exists())

        # Abbreviated --stable flag rejected by allow_abbrev=False.
        err = io.StringIO()
        with patch.object(sys, 'argv', [str(HELPER), '--tag', tag, '--producer-run-id', '501', '--source', commit, '--output', str(self.base / 'out-abbr'), '--stable', str(manifest)]), redirect_stderr(err):
            with self.assertRaises(SystemExit) as cm:
                runpy.run_path(str(HELPER), run_name='__main__')
        self.assertEqual(cm.exception.code, 2)

        # Truncated paginated API job count rejected.
        with self.assertRaisesRegex(ValueError, 'Incomplete paginated API response'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-trunc', manifest=manifest, total_jobs_override=99)

        # Tampered manifest asset hash rejected before invoking release-assets.py, zero writes, and worktree cleaned up.
        bad_manifest = self.base / 'bad-manifest.json'
        bad_manifest.write_text(
            json.dumps(dict(tag=tag, sourceCommit=commit, assets={wheel: '0' * 64, 'SHA256SUMS': sha_bytes(files['SHA256SUMS'])})),
            encoding='utf-8',
        )
        out_bad_manifest = self.base / 'out-bad-manifest'
        with self.assertRaisesRegex(ValueError, 'approved stable manifest'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=out_bad_manifest, manifest=bad_manifest)
        self.assertFalse((out_bad_manifest / 'payload').exists())
        self.assertFalse((out_bad_manifest / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Malformed SHA256SUMS whitespace rejected before publication, zero writes, and worktree cleaned up.
        bad_sums_zip, _ = self.build_artifact_zip(wheel_name=wheel, init_bytes=init_bytes, sums_override=f'{sha_bytes(files[wheel])} {wheel}\n'.encode('utf-8'))
        out_bad_sums = self.base / 'out-bad-sums'
        with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=bad_sums_zip, out=out_bad_sums, manifest=manifest)
        self.assertFalse((out_bad_sums / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Wrong remote channel on stable release rejected.
        with self.assertRaisesRegex(ValueError, 'public SDK release page'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-wrong-chan', manifest=manifest, remote_page_override=dict(prerelease=True))

        # Unexpected extra remote asset on stable release rejected.
        with self.assertRaisesRegex(ValueError, 'Unexpected remote asset set'):
            self.run_recovery(
                checkout=checkout,
                commit=commit,
                tag=tag,
                artifact_zip=artifact_zip,
                out=self.base / 'out-extra-asset',
                manifest=manifest,
                remote_page_override=dict(assets=[dict(name=wheel), dict(name='SHA256SUMS'), dict(name='extra.bin')]),
            )

        # Downloaded remote asset tampering rejected.
        with self.assertRaisesRegex(ValueError, 'Downloaded release asset differs'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-tamper-dl', manifest=manifest, download_override={wheel: b'tampered'})

        # Symlink manifest rejected on Linux.
        if sys.platform.startswith('linux'):
            link = self.base / 'manifest-link.json'
            link.symlink_to(manifest)
            with self.assertRaisesRegex(ValueError, 'regular stable manifest'):
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-symlink', manifest=link)

        # Duplicate JSON key in manifest rejected.
        dup_manifest = self.base / 'dup-manifest.json'
        dup_manifest.write_text('{"tag":"a","tag":"b"}', encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Duplicate JSON key'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-dup-json', manifest=dup_manifest)

        # Manifest placed inside recovery output directory rejected with dedicated error.
        nested_out = self.base / 'out-nested-manifest'
        nested_out.mkdir()
        inner_manifest = nested_out / 'approved.json'
        inner_manifest.write_text(manifest.read_text(encoding='utf-8'), encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Keep the stable manifest outside the recovery output directory'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=nested_out, manifest=inner_manifest)

        # Invalid default branch rejected both directly and end-to-end in main().
        with self.assertRaisesRegex(ValueError, 'Invalid default branch'):
            MODULE['check_branch']('../bad')
        with self.assertRaisesRegex(ValueError, 'Invalid default branch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=artifact_zip, out=self.base / 'out-bad-branch', manifest=manifest, default_branch='../bad')

        # Repeated option rejected by Once.
        err_rep = io.StringIO()
        with patch.object(sys, 'argv', [str(HELPER), '--tag', tag, '--tag', tag, '--producer-run-id', '501', '--source', commit, '--output', str(self.base / 'out-rep'), '--stable-manifest', str(manifest)]), redirect_stderr(err_rep):
            with self.assertRaises(SystemExit) as cm_rep:
                runpy.run_path(str(HELPER), run_name='__main__')
        self.assertEqual(cm_rep.exception.code, 2)
        self.assertIn('repeated option', err_rep.getvalue())

        # Missing GITHUB_REPOSITORY fails cleanly before creating output.
        out_no_repo = self.base / 'out-no-repo'
        clean_env = {k: v for k, v in os.environ.items() if k != 'GITHUB_REPOSITORY'}
        with patch.dict(os.environ, clean_env, clear=True), \
             patch.object(sys, 'argv', [str(HELPER), '--tag', tag, '--producer-run-id', '501', '--source', commit, '--output', str(out_no_repo), '--stable-manifest', str(manifest)]):
            with self.assertRaisesRegex(ValueError, 'Invalid or missing GITHUB_REPOSITORY'):
                runpy.run_path(str(HELPER), run_name='__main__')
        self.assertFalse(out_no_repo.exists())

        # Symlink inside ZIP rejected.
        symlink_zip = io.BytesIO()
        with zipfile.ZipFile(symlink_zip, 'w') as z:
            info = zipfile.ZipInfo(wheel)
            info.external_attr = (stat.S_IFLNK | 0o777) << 16
            z.writestr(info, b'target')
            z.writestr('SHA256SUMS', files['SHA256SUMS'])
        with self.assertRaisesRegex(ValueError, 'Unsupported ZIP member mode'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=symlink_zip.getvalue(), out=self.base / 'out-zip-sym', manifest=manifest)

        # Duplicate .dist-info metadata (normalized and case-folded) inside wheel rejected pre-publish with zero writes and worktree cleanup.
        for label, extra_name in [
            ('norm', './instrument_driver_tools-0.4.0.dist-info/METADATA'),
            ('case', 'instrument_driver_tools-0.4.0.dist-info/metadata'),
        ]:
            dup_wheel_zip, dup_files = self.build_artifact_zip(
                wheel_name=wheel,
                init_bytes=init_bytes,
                extra_wheel_members=[(extra_name, b'Name: duplicate\n')],
            )
            dup_wheel_manifest = self.base / f'dup-wheel-manifest-{label}.json'
            dup_wheel_manifest.write_text(
                json.dumps(dict(tag=tag, sourceCommit=commit, assets={k: sha_bytes(v) for k, v in dup_files.items()})),
                encoding='utf-8',
            )
            out_dup_wheel = self.base / f'out-dup-wheel-{label}'
            with self.assertRaisesRegex(ValueError, 'Duplicate wheel member'):
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=dup_wheel_zip, out=out_dup_wheel, manifest=dup_wheel_manifest)
            self.assertFalse((out_dup_wheel / 'publish-assets.log').exists())
            self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
            self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Unexpected top-level package inside wheel rejected pre-publish with zero writes and worktree cleanup.
        extra_pkg_zip, extra_pkg_files = self.build_artifact_zip(
            wheel_name=wheel,
            init_bytes=init_bytes,
            extra_wheel_members=[('evil/__init__.py', b'x = 1\n')],
        )
        extra_pkg_manifest = self.base / 'extra-pkg-manifest.json'
        extra_pkg_manifest.write_text(
            json.dumps(dict(tag=tag, sourceCommit=commit, assets={k: sha_bytes(v) for k, v in extra_pkg_files.items()})),
            encoding='utf-8',
        )
        out_extra_pkg = self.base / 'out-extra-pkg'
        with self.assertRaisesRegex(ValueError, 'Unexpected top-level wheel member'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=extra_pkg_zip, out=out_extra_pkg, manifest=extra_pkg_manifest)
        self.assertFalse((out_extra_pkg / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Symlink inside wheel .dist-info rejected pre-publish with zero writes and worktree cleanup.
        sym_info = zipfile.ZipInfo('instrument_driver_tools-0.4.0.dist-info/LINK')
        sym_info.external_attr = (stat.S_IFLNK | 0o777) << 16
        sym_wheel_zip, sym_files = self.build_artifact_zip(
            wheel_name=wheel,
            init_bytes=init_bytes,
            extra_wheel_members=[(sym_info, b'/etc/passwd')],
        )
        sym_wheel_manifest = self.base / 'sym-wheel-manifest.json'
        sym_wheel_manifest.write_text(
            json.dumps(dict(tag=tag, sourceCommit=commit, assets={k: sha_bytes(v) for k, v in sym_files.items()})),
            encoding='utf-8',
        )
        out_sym_wheel = self.base / 'out-sym-wheel'
        with self.assertRaisesRegex(ValueError, 'Unsupported ZIP member mode'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, artifact_zip=sym_wheel_zip, out=out_sym_wheel, manifest=sym_wheel_manifest)
        self.assertFalse((out_sym_wheel / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)


if __name__ == '__main__':
    unittest.main()
