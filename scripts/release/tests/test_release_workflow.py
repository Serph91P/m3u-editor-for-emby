import os
import re
import subprocess
import tempfile
import textwrap
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
CI = (ROOT / ".github/workflows/ci.yml").read_text()
GUARD = ROOT / "scripts/release/verify-release-context.sh"


class ReleaseWorkflowTests(unittest.TestCase):
    def test_release_is_same_run_job_after_build_and_codeql(self):
        release = CI[CI.index("  release:"):]
        self.assertIn("needs: [build-and-test, codeql]", release)
        self.assertIn("github.event_name == 'push'", release)
        self.assertIn("github.ref == 'refs/heads/main'", release)
        self.assertIn("github.ref == 'refs/heads/develop'", release)
        self.assertIn("contents: write", release)
        self.assertIn("uses: actions/setup-dotnet@v5", release)
        self.assertNotIn("workflow_run:", CI)

    def test_release_guard_precedes_publish_and_no_concurrent_release(self):
        release = CI[CI.index("  release:"):]
        self.assertIn("node scripts/release/release.mjs", release)
        self.assertLess(release.index("verify-release-context.sh"), release.index("node scripts/release/release.mjs"))
        self.assertNotIn("pnpm exec semantic-release", release)
        release_job = release.split("  update-manifests:", 1)[0]
        permissions = release_job.split("    permissions:", 1)[1].split("    steps:", 1)[0]
        self.assertIn("actions: read", permissions)
        step = release_job.split("      - name: Release\n", 1)[1]
        self.assertIn("RELEASE_BUILD_RESULT: ${{ needs.build-and-test.result }}", step)
        self.assertIn("RELEASE_CODEQL_RESULT: ${{ needs.codeql.result }}", step)
        self.assertIn("      group: release-publication\n      cancel-in-progress: false\n", release_job)

    def test_release_uses_locked_install_and_fixed_compatible_node(self):
        self.assertIn("node-version: '26.15.1'", CI)
        self.assertIn("pnpm install --frozen-lockfile --ignore-scripts", CI)
        build = CI.split("  release-safeguards:", 1)[1].split("  build-and-test:", 1)[0]
        release = CI.split("  release:", 1)[1]
        for job in (build, release):
            self.assertIn("pnpm install --frozen-lockfile --ignore-scripts", job)
            self.assertIn("pnpm run audit:release", job)
            self.assertLess(job.index("pnpm install --frozen-lockfile --ignore-scripts"), job.index("pnpm run audit:release"))
        self.assertLess(build.index("pnpm run audit:release"), build.index("Test release safeguards"))
        self.assertNotIn("pnpm install --frozen-lockfile --ignore-scripts || npm install", CI)
        self.assertIn('"node": ">=26.13.0 <27"', (ROOT / "package.json").read_text())

    def test_required_check_fails_unless_every_part_succeeded(self):
        gate = CI.split("  build-and-test:", 1)[1].split("  codeql:", 1)[0]
        self.assertIn("name: Build & Test\n", gate)
        self.assertIn("needs: [plugin, release-safeguards]", gate)
        self.assertIn("if: always()", gate)
        self.assertIn("${{ needs.plugin.result }}", gate)
        self.assertIn("${{ needs.release-safeguards.result }}", gate)
        script = textwrap.dedent(gate.split("run: |\n", 1)[1])
        for plugin in ("success", "failure", "cancelled", "skipped"):
            for safeguards in ("success", "failure", "cancelled", "skipped"):
                with self.subTest(plugin=plugin, safeguards=safeguards):
                    result = subprocess.run(["bash", "-e", "-c", script], capture_output=True, text=True,
                                            env={**os.environ, "PLUGIN_RESULT": plugin, "SAFEGUARDS_RESULT": safeguards})
                    self.assertEqual(plugin == safeguards == "success", result.returncode == 0)

    def test_ci_runs_every_release_safeguard_shard(self):
        runner = (ROOT / "scripts/release/tests/run-shard.sh").read_text()
        shards = re.findall(r"^  ([a-z-]+)\)", runner, re.M)
        listed = re.search(r"shard: \[([^]]+)\]", CI).group(1).split(", ")
        self.assertEqual(sorted(shards), sorted(listed))
        self.assertIn("run-shard.sh ${{ matrix.shard }}", CI)

    def test_release_is_not_dispatchable_or_pr_triggered(self):
        self.assertNotIn("workflow_dispatch", CI)
        self.assertNotIn("pull_request", CI.split("  release:", 1)[1])

    def test_context_guard_accepts_exact_origin_push_for_main_and_develop(self):
        for branch in ("main", "develop"):
            result, calls = self._run_guard(branch=branch, remote_sha="abc", sha="abc")
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(calls, ["fetch origin", "rev-parse origin/" + branch])

    def test_context_gate_rejects_pending_and_failed_required_checks(self):
        for build_result, codeql_result in (("pending", "success"), ("success", "pending"),
                                             ("failed", "success"), ("success", "failed")):
            result, calls = self._run_guard(branch="main", remote_sha="abc", sha="abc",
                                            build_result=build_result, codeql_result=codeql_result)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(calls, [])
        result, calls = self._run_guard(branch="develop", remote_sha="abc", sha="abc",
                                        build_result="success", codeql_result="success")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(calls, ["fetch origin", "rev-parse origin/develop"])

    def test_context_guard_rejects_pull_request_foreign_branch_and_sha(self):
        cases = [
            {"event": "pull_request", "repo": "Serph91P/m3u-editor-for-emby", "branch": "main", "sha": "abc", "remote_sha": "abc"},
            {"event": "push", "repo": "other/repo", "branch": "main", "sha": "abc", "remote_sha": "abc"},
            {"event": "push", "repo": "Serph91P/m3u-editor-for-emby", "branch": "feature/x", "sha": "abc", "remote_sha": "abc"},
            {"event": "push", "repo": "Serph91P/m3u-editor-for-emby", "branch": "main", "sha": "abc", "remote_sha": "def"},
        ]
        for case in cases:
            result, _ = self._run_guard(**case)
            self.assertNotEqual(result.returncode, 0, case)

    def test_live_ref_update_between_install_and_publish_fails_closed(self):
        result, calls = self._run_guard(branch="main", remote_sha="updated", sha="installed")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(calls, ["fetch origin", "rev-parse origin/main"])

    def _run_guard(self, branch, remote_sha, sha, event="push", repo="Serph91P/m3u-editor-for-emby",
                   build_result="success", codeql_result="success"):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "calls"
            git = Path(directory) / "git"
            git.write_text("#!/bin/sh\nprintf '%s %s\\n' \"$1\" \"$2\" >> \"$GIT_CALL_LOG\"\nif [ \"$1\" = rev-parse ]; then printf '%s\\n' \"$GIT_REMOTE_SHA\"; fi\n")
            git.chmod(0o755)
            env = os.environ.copy()
            env.update({"PATH": f"{directory}:{env['PATH']}", "GIT_CALL_LOG": str(log), "GIT_REMOTE_SHA": remote_sha,
                        "RELEASE_BUILD_RESULT": build_result, "RELEASE_CODEQL_RESULT": codeql_result,
                        "GITHUB_EVENT_NAME": event, "GITHUB_REPOSITORY": repo, "GITHUB_REF_NAME": branch,
                        "GITHUB_REF": f"refs/heads/{branch}", "GITHUB_SHA": sha})
            result = subprocess.run([str(GUARD)], env=env, text=True, capture_output=True)
            calls = log.read_text().splitlines() if log.exists() else []
            return result, calls


if __name__ == "__main__":
    unittest.main()
