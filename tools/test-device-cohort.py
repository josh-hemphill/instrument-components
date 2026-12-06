"""Qualification intake refusal tests; no network or hardware."""
import copy
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location('device_intake', Path(__file__).with_name('intake-device-cohort.py'))
intake = importlib.util.module_from_spec(spec)
spec.loader.exec_module(intake)


class DeviceCohortTests(unittest.TestCase):
    def fixture(self):
        source, checkout, tree, validator = ['1' * 40, '2' * 40, '3' * 40, '4' * 40]
        cells = []
        for index, (os, fx) in enumerate((os, fx) for os in ['ubuntu-latest', 'windows-latest'] for fx in ['net8.0', 'net10.0']):
            cells.append(dict(os=os, framework=fx, jobName=f'package / Driver {os} / {fx}', artifactName=f'driver-proof-{os}-{fx}', jobConclusion='success', runAttempt=1,
                jobId=100 + index, artifactId=200 + index, artifactSizeBytes=123, artifactSha256='a' * 64, checkoutCommit=checkout, checkoutTree=tree))
        row = dict(vendor='example', repository='josh-hemphill/instrument-components-example', runConclusion='success', workflowPath='.github/workflows/ci.yml', sourceCommit=source, sourceTree=tree, runAttempt=1, runId=10, canonical=cells[0], cells=cells)
        sdk = {'sourceCommit': '5' * 40}
        lock = dict(schemaVersion=1, mode='pinned-sdk-artifact-bootstrap', sdkCohort=sdk, sdkCohortSha256='b' * 64, drivers=[row])
        names = ['Verify and fetch the one locked SDK producer', 'Verify the tool transfer, install and prepare fresh bootstrap feeds', 'Generated and packed consumers, native execution and negative warning gate', 'Join actual restored and compiled packages to the common producer', 'Package-only real-factory OpenTAP direct and saved-plan adoption', 'Run actions/upload-artifact@v4']
        data = {
            'actions/runs/10': dict(id=10, head_sha=source, run_attempt=1, path=row['workflowPath'], status='completed', conclusion='success', repository={'full_name': row['repository'], 'id': 15}, head_repository={'id': 15}, head_commit={'id': source, 'tree_id': tree}, referenced_workflows=[{'path': 'josh-hemphill/instrument-components/.github/workflows/driver-package-bootstrap.yml@' + validator, 'sha': validator}]),
            'commits/' + source: dict(sha=source, commit={'tree': {'sha': tree}}),
            'commits/' + checkout: dict(sha=checkout, commit={'tree': {'sha': tree}}, parents=[{'sha': source}]),
            'actions/jobs/100': dict(id=100, run_id=10, run_attempt=1, name=cells[0]['jobName'], status='completed', conclusion='success', head_sha=source, steps=[dict(name=name, conclusion='success') for name in names]),
            'actions/artifacts/200': dict(id=200, name=cells[0]['artifactName'], expired=False, workflow_run=dict(id=10, head_sha=source, repository_id=15, head_repository_id=15), size_in_bytes=123, digest='sha256:' + 'a' * 64)
        }
        return lock, row, sdk, validator, data

    def test_successful_descriptor_and_named_producer(self):
        lock, row, sdk, validator, data = self.fixture()
        intake.verify_descriptor(lock, sdk)
        intake.verify_vendor_metadata(row, data.__getitem__, validator=validator)

    def test_canonical_platform_cannot_be_relabelled(self):
        lock, row, sdk, _, _ = self.fixture()
        row['canonical']['framework'] = 'net10.0'
        with self.assertRaises(ValueError): intake.verify_descriptor(lock, sdk)

    def test_qualification_jobs_must_be_unique(self):
        lock, row, sdk, _, _ = self.fixture()
        row['cells'][3]['jobId'] = row['cells'][0]['jobId']
        with self.assertRaises(ValueError): intake.verify_descriptor(lock, sdk)

    def test_required_dependency_validation_cannot_be_skipped(self):
        _, row, _, validator, data = self.fixture()
        data['actions/jobs/100']['steps'][3]['conclusion'] = 'skipped'
        with self.assertRaises(ValueError): intake.verify_vendor_metadata(row, data.__getitem__, validator=validator)

    def test_other_repository_artifact_is_refused(self):
        _, row, _, validator, data = self.fixture()
        data['actions/artifacts/200']['workflow_run']['head_repository_id'] = 99
        with self.assertRaises(ValueError): intake.verify_vendor_metadata(row, data.__getitem__, validator=validator)

    def test_unmatched_checkout_tree_is_refused(self):
        _, row, _, validator, data = self.fixture()
        data['commits/' + row['canonical']['checkoutCommit']]['commit']['tree']['sha'] = 'f' * 40
        with self.assertRaises(ValueError): intake.verify_vendor_metadata(row, data.__getitem__, validator=validator)

    def test_wrong_qualification_workflow_is_refused(self):
        _, row, _, validator, data = self.fixture()
        data['actions/runs/10']['referenced_workflows'] = []
        with self.assertRaises(ValueError): intake.verify_vendor_metadata(row, data.__getitem__, validator=validator)

    def test_missing_required_receipt_roster_is_refused_before_file_access(self):
        lock, row, _, _, _ = self.fixture()
        row['canonical']['retainedReceiptSha256'] = {}
        with self.assertRaises(ValueError): intake.verify_vendor_files(Path('/unused'), row, lock)


if __name__ == '__main__':
    unittest.main()
