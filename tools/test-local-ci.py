"""Unit tests for tools/local-ci.py and PR CI gating invariants."""

from __future__ import annotations

import importlib.util
import os
from pathlib import Path
import unittest

REPO_ROOT = Path(__file__).resolve().parent.parent
LOCAL_CI_PATH = REPO_ROOT / "tools" / "local-ci.py"


def load_local_ci():
    spec = importlib.util.spec_from_file_location("local_ci", LOCAL_CI_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class LocalCiTests(unittest.TestCase):
    def setUp(self):
        self.mod = load_local_ci()

    def test_containerfile_exists_and_pins_ci_toolchains(self):
        text = self.mod.CONTAINERFILE.read_text(encoding="utf-8")
        for expected in [
            "FROM ubuntu:24.04",
            "--channel 8.0",
            "--channel 9.0",
            "--channel 10.0",
            "1.85.0",
            "1.93.0",
            "x86_64-pc-windows-gnu",
            "NODE_VERSION=26.",
            "jsonschema==4.26.0",
            "mkdocs-material",
            "bubblewrap",
        ]:
            self.assertIn(expected, text)

    def test_all_suites_generate_nonempty_bash_scripts(self):
        for suite in self.mod.SUITE_DESCRIPTIONS:
            if suite == "shell":
                continue
            script = self.mod.suite_script(suite)
            self.assertIn("set -euo pipefail", script)
            self.assertGreater(len(script.strip().splitlines()), 3)

    def test_build_run_command_for_podman_and_docker(self):
        podman_cmd = self.mod.build_run_command(
            engine="podman",
            is_podman=True,
            image="example:latest",
            cache_volume="ci-cache",
            repo_root=REPO_ROOT,
            command=["/bin/bash", "-lc", "echo hi"],
            enable_bwrap=True,
        )
        self.assertIn("--userns=keep-id", podman_cmd)
        self.assertIn("label=disable", podman_cmd)
        self.assertIn("seccomp=unconfined", podman_cmd)
        self.assertIn("ci-cache:/cache", podman_cmd)

        docker_cmd = self.mod.build_run_command(
            engine="docker",
            is_podman=False,
            image="example:latest",
            cache_volume="ci-cache",
            repo_root=REPO_ROOT,
            command=["/bin/bash", "-lc", "echo hi"],
            enable_bwrap=False,
        )
        self.assertNotIn("--userns=keep-id", docker_cmd)
        if hasattr(os, "getuid"):
            self.assertIn("--user", docker_cmd)
        self.assertIn("ci-cache:/cache", docker_cmd)

    def test_detect_worktree_git_common_dir_mounts_parent_git(self):
        import tempfile

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            common_git = root / "main" / ".git"
            wt_git = common_git / "worktrees" / "wt"
            wt_git.mkdir(parents=True)
            (wt_git / "commondir").write_text("../..\n", encoding="utf-8")
            wt_dir = root / "wt"
            wt_dir.mkdir()
            (wt_dir / ".git").write_text(f"gitdir: {wt_git}\n", encoding="utf-8")
            self.assertEqual(
                self.mod.detect_worktree_git_common_dir(wt_dir),
                common_git.resolve(),
            )
            cmd = self.mod.build_run_command(
                engine="podman",
                is_podman=True,
                image="example:latest",
                cache_volume="ci-cache",
                repo_root=wt_dir,
                command=["/bin/bash"],
            )
            self.assertIn(f"{common_git.resolve()}:{common_git.resolve()}:ro", cmd)

    def test_pr_workflows_have_concurrency_and_full_ci_gating(self):
        workflows_dir = REPO_ROOT / ".github" / "workflows"
        for name in [
            "ci.yml",
            "dotnet.yml",
            "opentap-guidance.yml",
            "instrument-mock.yml",
            "stable-sdk.yml",
            "rehearsal.yml",
            "public-preview.yml",
        ]:
            content = (workflows_dir / name).read_text(encoding="utf-8")
            self.assertIn("concurrency:", content, f"{name} missing concurrency block")
            self.assertIn("cancel-in-progress:", content, f"{name} missing cancel-in-progress")
            self.assertIn("ci-full", content, f"{name} missing ci-full opt-in gating")
            self.assertIn("staging", content, f"{name} missing staging branch PR trigger")
            self.assertIn("github.base_ref == 'latest'", content, f"{name} missing latest promotion full trigger")

    def test_windows_container_commands_and_scripts(self):
        self.assertTrue((self.mod.WINDOWS_OEM_DIR / "install.bat").is_file())
        self.assertTrue((self.mod.WINDOWS_OEM_DIR / "bootstrap.ps1").is_file())
        self.assertTrue(self.mod.WINDOWS_RUN_SCRIPT.is_file())
        up_cmd = self.mod.build_windows_up_command(
            engine="podman",
            is_podman=True,
            image=self.mod.DEFAULT_WINDOWS_IMAGE,
            container_name=self.mod.DEFAULT_WINDOWS_CONTAINER,
            storage_volume=self.mod.DEFAULT_WINDOWS_VOLUME,
            repo_root=REPO_ROOT,
            oem_dir=self.mod.WINDOWS_OEM_DIR,
        )
        self.assertIn("--device=/dev/kvm", up_cmd)
        self.assertIn("127.0.0.1:2222:22", up_cmd)
        self.assertIn("127.0.0.1:8007:8006", up_cmd)
        self.assertIn("127.0.0.1:3390:3389/tcp", up_cmd)
        self.assertIn(f"{REPO_ROOT.resolve()}:/data:ro", up_cmd)
        self.assertIn("ghcr.io/dockur/windows:latest", up_cmd)

        ssh_cmd = self.mod.build_windows_ssh_command(
            suite="driver-sdk",
            framework="net10.0",
            full=True,
        )
        self.assertIn("Docker@127.0.0.1", ssh_cmd)
        self.assertIn("-Suite driver-sdk -Framework net10.0 -Full", ssh_cmd[-1])

    def test_ci_preserves_cohort_producer_job_name(self):
        ci_text = (REPO_ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        self.assertIn("name: Driver SDK and native package proofs", ci_text)
        self.assertIn("uses: ./.github/workflows/driver-sdk.yml", ci_text)


if __name__ == "__main__":
    unittest.main()
