#!/usr/bin/env python3
"""Real-Git regression tests for tag checkout shapes; no GitHub writes."""
from contextlib import redirect_stderr
import io
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

HELPER = Path(__file__).with_name('release-assets.py')

class TagFetchTests(unittest.TestCase):
    def test_remote_tag_identity_without_local_replacement(self):
        real_run = subprocess.run
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            def git(*args, cwd=None):
                return subprocess.check_output(['git', *map(str,args)], cwd=cwd or base, text=True, stderr=subprocess.PIPE).strip()
            remote=base/'remote.git';seed=base/'seed'
            git('init','--bare',remote);git('init',seed)
            git('config','user.name','Release regression',cwd=seed)
            git('config','user.email','release-test@example.invalid',cwd=seed)
            (seed/'README').write_text('first\n')
            git('add','README',cwd=seed);git('commit','-m','first',cwd=seed)
            first=git('rev-parse','HEAD',cwd=seed)
            git('tag','-a','driver-sdk-v0.4.0-alpha.4','-m','annotated release',cwd=seed)
            git('push',remote,'HEAD:refs/heads/latest','refs/tags/driver-sdk-v0.4.0-alpha.4',cwd=seed)
            git('symbolic-ref','HEAD','refs/heads/latest',cwd=remote)
            (seed/'README').write_text('second\n')
            git('add','README',cwd=seed);git('commit','-m','second',cwd=seed)
            git('tag','-a','driver-sdk-v0.4.0-alpha.5','-m','different source',cwd=seed)
            git('push',remote,'refs/tags/driver-sdk-v0.4.0-alpha.5',cwd=seed)
            assets=base/'assets';assets.mkdir();(assets/'example.whl').write_bytes(b'original asset bytes')
            for shape in ['absent','lightweight','annotated','wrong-remote-source',
                          'mapped-match','mapped-mismatch']:
                with self.subTest(shape=shape):
                    checkout=base/shape;git('clone','--no-tags',remote,checkout)
                    mismatch = shape in ('wrong-remote-source', 'mapped-mismatch')
                    tag = 'driver-sdk-v0.4.0-alpha.5' if mismatch else 'driver-sdk-v0.4.0-alpha.4'
                    if shape.startswith('mapped-'):
                        git('tag', tag, first, cwd=checkout)
                        git('tag', 'local-only', first, cwd=checkout)
                        git('config', 'fetch.prune', 'true', cwd=checkout)
                        git('config', 'fetch.pruneTags', 'true', cwd=checkout)
                        git('config', '--add', 'remote.origin.fetch', '+refs/tags/*:refs/tags/*', cwd=checkout)
                    if shape=='lightweight':git('tag',tag,first,cwd=checkout)
                    if shape=='annotated':git('fetch','origin','refs/tags/'+tag+':refs/tags/'+tag,cwd=checkout)
                    before=git('tag','--list','--format=%(refname) %(objectname)',cwd=checkout)
                    remote_before=git('show-ref','--tags',cwd=remote)
                    calls=[]
                    def command(args,**kwargs):
                        if args[0]!='gh':return real_run(args,**kwargs)
                        calls.append(args)
                        code=0;stdout='';stderr=''
                        if args[1:3]==['release','view']:code=1
                        elif args[1:3]==['repo','view']:stdout='example/instruments\n'
                        elif args[1]=='api':code=1;stderr='HTTP 404'
                        elif args[1:3] not in [['release','create'],['release','upload']]:raise AssertionError(args)
                        return subprocess.CompletedProcess(args,code,stdout,stderr)
                    old=Path.cwd()
                    try:
                        os.chdir(checkout)
                        with patch.object(subprocess,'run',command),patch.object(sys,'argv',[str(HELPER),'--tag',tag,'--assets',str(assets)]):
                            if mismatch:
                                with self.assertRaisesRegex(ValueError,'immutable tag'):runpy.run_path(str(HELPER),run_name='__main__')
                            else:runpy.run_path(str(HELPER),run_name='__main__')
                    finally:os.chdir(old)
                    self.assertEqual(before,git('tag','--list','--format=%(refname) %(objectname)',cwd=checkout))
                    self.assertEqual(remote_before,git('show-ref','--tags',cwd=remote))
                    self.assertEqual(first,git('rev-parse','HEAD',cwd=checkout))
                    if mismatch:self.assertEqual(calls,[])
                    else:
                        self.assertTrue(any(c[1:3]==['release','create'] for c in calls))
                        self.assertTrue(any(c[1:3]==['release','upload'] for c in calls))
                        self.assertTrue((checkout/'release-assets-proof.json').is_file())


class RoutingTests(unittest.TestCase):
    root = 'v0.4.0'
    sdk = 'driver-sdk-v0.4.0'
    commit = 'a' * 40
    tap = 'InstrumentComponents.OpenTap.0.4.0.TapPackage'
    wheel = 'instrument_driver_tools-0.4.0-py3-none-any.whl'

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.addCleanup(os.chdir, Path.cwd())
        os.chdir(scratch.name)
        self.files = Path('assets')
        self.files.mkdir()
        self.proof = Path('release-assets-proof.json')
        self.manifest = Path('approved.json')
        self.repo = 'owner/repo'
        self.remote = {}
        self.page = None
        self.probe = (1, 'gh: Not Found (HTTP 404)')
        self.fail_upload = None
        self.tagged = self.commit

    def prepare(self, tag, files):
        for path in self.files.iterdir():
            path.unlink()
        for name, data in files.items():
            (self.files / name).write_bytes(data)
        self.hashes = {name: hashlib.sha256(data).hexdigest() for name, data in files.items()}
        self.manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=self.commit, assets=self.hashes)))

    def sdk_files(self):
        digest = hashlib.sha256(b'wheel').hexdigest()
        return {self.wheel: b'wheel', 'SHA256SUMS': f'{digest}  {self.wheel}\n'.encode()}

    def command(self, args, **kwargs):
        code, stdout, stderr = 0, '', ''
        if args[0] == 'git':
            if args[1] == 'rev-parse':
                stdout = self.commit if args[2] == 'HEAD' else self.tagged
            else:
                self.assertEqual(args[1], 'fetch')
        else:
            self.assertEqual(args[0], 'gh')
            self.calls.append(args)
            if args[1:3] == ['release', 'view']:
                self.assertIn('isDraft', args[-1])
                if self.page is None:
                    code = 1
                else:
                    stdout = self.page if isinstance(self.page, str) else json.dumps(self.page)
            elif args[1:3] == ['repo', 'view']:
                stdout = self.repo
            elif args[1] == 'api':
                code, stderr = self.probe
            elif args[1:3] == ['release', 'download']:
                (Path(args[-1]) / args[5]).write_bytes(self.remote[args[5]])
            elif args[1:3] == ['release', 'upload']:
                self.assertEqual(len(args), 5)
                path = Path(args[4])
                self.assertTrue(path.is_absolute())
                self.assertEqual(path.read_bytes(), (self.files/path.name).read_bytes())
                if path.name == self.fail_upload:
                    raise subprocess.CalledProcessError(1, args)
            else:
                self.assertEqual(args[1:3], ['release', 'create'])
        return subprocess.CompletedProcess(args, code, stdout, stderr)

    def invoke(self, tag, stable=True, error=None, mutations=()):
        self.calls = []
        self.proof.write_text('stale')
        args = [str(HELPER), '--tag', tag, '--assets=' + str(self.files)]
        if stable:
            args.extend(['--stable-manifest', str(self.manifest)])
        with patch.object(subprocess, 'run', self.command), patch.object(sys, 'argv', args):
            if error:
                with self.assertRaisesRegex((ValueError, RuntimeError, subprocess.CalledProcessError), error):
                    runpy.run_path(str(HELPER), run_name='__main__')
                self.assertFalse(self.proof.exists())
            else:
                runpy.run_path(str(HELPER), run_name='__main__')
                self.assertEqual(json.loads(self.proof.read_text()), [
                    dict(name=n, sha256=self.hashes[n], sourceCommit=self.commit, tag=tag)
                    for n in sorted(self.hashes)])
        actual = []
        for call in self.calls:
            if call[1] != 'release':
                continue
            self.assertEqual(call[3], tag)
            if call[2] == 'create':
                actual.append('create')
                self.assertNotIn('--draft', call)
                self.assertIn('--verify-tag', call)
                self.assertIn('--generate-notes', call)
                self.assertEqual('--prerelease' in call, not stable)
                self.assertEqual('preview' in call[-1], not stable)
                self.assertIn('Hardware-unvalidated', call[-1])
            elif call[2] == 'upload':
                actual.append(Path(call[4]).name)
        self.assertEqual(actual, list(mutations))

    def test_create(self):
        for tag, files, stable in [(self.root, {self.tap: b'tap'}, True),
                                   (self.sdk, self.sdk_files(), True),
                                   ('v0.4.0-01a.1', {'a.zip': b'a'}, False),
                                   ('driver-sdk-v0.4.0-rc.0', {'a.whl': b'a'}, False)]:
            self.prepare(tag, files)
            self.invoke(tag, stable, mutations=['create', *sorted(files)])

    def test_invalid_inputs(self):
        self.prepare(self.root, {self.tap: b'tap'})
        for tag, stable in [(self.root, False), (self.sdk + '-alpha.4', True), ('v01.2.3', True),
                            ('v1.2.3+build', True), ('v1.2.3-a.01', False), ('helpers-v1.2.3', True)]:
            self.invoke(tag, stable, error='Invalid')
            self.assertFalse(self.calls)
        self.invoke('v0.4.1', error='manifest')
        self.tagged = 'b' * 40
        self.invoke(self.root, error='immutable tag')
        self.assertFalse(self.calls)
        self.tagged = self.commit
        (self.files/self.tap).write_bytes(b'changed')
        self.invoke(self.root, error='manifest')
        self.assertFalse(self.calls)
        self.manifest.write_text('{"tag":"a","tag":"b"}')
        self.invoke(self.root, error='Duplicate key')
        self.prepare(self.sdk, {**self.sdk_files(), 'SHA256SUMS': b'wrong'})
        self.invoke(self.sdk, error='checksum mismatch')
        self.assertFalse(self.calls)

    def test_abbreviated_flag(self):
        self.proof.write_text('old')
        args = [str(HELPER), '--tag', self.root, '--assets', 'assets', '--stable', 'approved.json']
        errors = io.StringIO()
        with patch.object(sys, 'argv', args), patch.object(subprocess, 'run') as run, redirect_stderr(errors):
            with self.assertRaises(SystemExit) as result:
                runpy.run_path(str(HELPER), run_name='__main__')
            self.assertEqual(result.exception.code, 2)
            self.assertIn('unrecognized arguments', errors.getvalue())
            run.assert_not_called()
        self.assertFalse(self.proof.exists())

    def test_hygiene(self):
        self.invoke(self.root, error='No release assets')
        for name in ['-option', 'file#label', 'a[b]', 'empty']:
            self.prepare(self.root, {name: b'' if name == 'empty' else b'bytes'})
            self.invoke(self.root, error='Invalid release asset')
            self.assertFalse(self.calls)
        self.prepare(self.root, {self.tap: b'tap'})
        nested = self.files/'nested'
        nested.mkdir()
        self.invoke(self.root, error='Invalid release asset')
        nested.rmdir()
        if sys.platform.startswith('linux'):
            alias = self.files/'alias'
            alias.symlink_to(self.tap)
            self.invoke(self.root, error='Invalid release asset')
            alias.unlink()
            self.manifest.rename('original')
            self.manifest.symlink_to('original')
            self.invoke(self.root, error='regular stable manifest')
            self.assertFalse(self.calls)

    def test_receipt_separation(self):
        tag = 'v0.4.0-alpha.4'
        self.prepare(tag, {self.proof.name: b'old receipt'})
        self.invoke(tag, stable=False, error='Reserved receipt filename')
        self.assertFalse(self.calls)
        self.files = Path.cwd()
        self.invoke(tag, stable=False, error='Separate the assets directory')
        self.assertFalse(self.calls)

    def test_parent_path(self):
        self.prepare(self.root, {self.tap: b'tap'})
        self.files = self.files.rename('-assets')
        self.invoke(self.root, mutations=['create', self.tap])
        self.files = self.files.rename('assets#label')
        self.invoke(self.root, error='regular assets directory')
        self.assertFalse(self.calls)

    def test_manifest_binding(self):
        self.prepare(self.sdk, self.sdk_files())
        original = json.loads(self.manifest.read_text())
        for change in [dict(extra=True), dict(sourceCommit='b'*40), dict(assets={})]:
            self.manifest.write_text(json.dumps({**original, **change}))
            self.invoke(self.sdk, error='Stable manifest differs')
            self.assertFalse(self.calls)
        self.prepare(self.sdk, {self.wheel: b'wheel'})
        self.invoke(self.sdk, error='Unexpected stable SDK assets')
        self.prepare(self.root, {self.tap: b'tap', 'extra': b'extra'})
        self.invoke(self.root, error='Unexpected stable root assets')

    def test_repository_lookup(self):
        self.prepare(self.root, {self.tap: b'tap'})
        for self.repo in ('', 'null', 'owner/', '/repo', 'owner/..', 'a/b/c', 'owner/repo?query'):
            with self.subTest(repo=self.repo):
                self.invoke(self.root, error='Invalid repository identity')
                self.assertEqual([c[1:3] for c in self.calls], [['release', 'view'], ['repo', 'view']])

    def test_inspection(self):
        self.prepare(self.root, {self.tap: b'tap'})
        for self.probe in [(0, ''), (1, 'HTTP 403'), (1, 'HTTP 4040'), (1, 'gh: timeout (HTTP 404)')]:
            self.invoke(self.root, error='Cannot inspect')
        self.page = '{broken'
        self.invoke(self.root, error='Expecting property name')
        self.page = '{"isDraft":false,"isDraft":true}'
        self.invoke(self.root, error='Duplicate key')
        base = dict(tagName=self.root, isPrerelease=False, assets=[])
        self.page = base
        self.invoke(self.root, error='published release')
        for change, error in [
            (dict(assets=[dict(name=1)]), 'Invalid remote asset name'),
            (dict(isDraft=True), 'published release'), (dict(isDraft=0), 'published release'),
            (dict(isPrerelease=0), 'channel mismatch'), (dict(isPrerelease=True), 'channel mismatch'),
            (dict(tagName='v0.4.1'), 'tag or channel'), (dict(assets=[dict(name='extra')]), 'Unexpected remote'),
            (dict(assets=[dict(name=self.tap)] * 2), 'Duplicate remote')]:
            self.page = {**base, 'isDraft': False, **change}
            self.invoke(self.root, error=error)

    def test_immutable_retry(self):
        files = self.sdk_files()
        self.prepare(self.sdk, files)
        self.page = dict(tagName=self.sdk, isPrerelease=False, isDraft=False, assets=[dict(name=self.wheel)])
        self.remote = {self.wheel: b'wrong'}
        self.invoke(self.sdk, error='Immutable GitHub asset mismatch')
        self.remote = files
        self.fail_upload = 'SHA256SUMS'
        self.invoke(self.sdk, error='non-zero exit', mutations=['SHA256SUMS'])
        self.fail_upload = None
        self.invoke(self.sdk, mutations=['SHA256SUMS'])
        self.page['assets'].append(dict(name='SHA256SUMS'))
        self.invoke(self.sdk)
        self.assertEqual([c[5] for c in self.calls if c[2] == 'download'], sorted(files))


if __name__ == '__main__':
    unittest.main()
