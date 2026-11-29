import json
import os
import subprocess
import tempfile
import unittest
from datetime import UTC, datetime, timedelta
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
POLICY = ROOT / "audit-ci.json"
RETIRED_ADVISORY = "GHSA-vfj7-8cjw-p6xm"
FIXTURE_ADVISORY = "GHSA-aaaa-bbbb-cccc"
UNDICI_ADVISORIES = (
    "GHSA-2m5v-pch6-74hx",
    "GHSA-qrxm-fqhp-jwvm",
    "GHSA-xjj6-f33q-929c",
)


def undici_report(advisories, severity="high"):
    """Native pnpm advisory shape, including development-dependency paths."""
    return {
        "advisories": {str(index): {
            "id": index, "module_name": "undici", "severity": severity,
            "url": f"https://github.com/advisories/{advisory}",
            "github_advisory_id": advisory,
            "findings": [{"version": "6.29.0", "paths": [".>undici"], "dev": True}],
        } for index, advisory in enumerate(advisories)},
        "metadata": {"vulnerabilities": {"info": 0, "low": 0, "moderate": 0,
            "high": len(advisories) if severity == "high" else 0,
            "critical": len(advisories) if severity == "critical" else 0}},
    }


def braces_report(advisory=FIXTURE_ADVISORY):
    result = undici_report((advisory,))
    finding = result["advisories"]["0"]
    finding["module_name"] = "braces"
    finding["findings"] = [{"version": "3.0.3", "paths": [
        ".>semantic-release>micromatch>braces",
        ".>@semantic-release/commit-analyzer>micromatch>braces",
    ], "dev": True}]
    return result


class NpmAuditPolicyTests(unittest.TestCase):
    def policy(self):
        return json.loads(POLICY.read_text())

    def exception_policy(self, *, expired=False, active=True):
        policy = self.policy()
        expiry = datetime.now(UTC) + timedelta(days=-1 if expired else 1)
        policy["allowlist"] = [{FIXTURE_ADVISORY: {
            "active": active, "expiry": expiry.isoformat(), "notes": "Synthetic test exception",
        }}]
        return policy

    def run_audit(self, audit_report, policy=None, status=1, raw=None):
        with tempfile.TemporaryDirectory() as directory:
            directory = Path(directory)
            config = POLICY
            if policy is not None:
                config = directory / "policy.json"
                config.write_text(json.dumps(policy))
            fixture = directory / "report.json"
            fixture.write_text(raw if raw is not None else json.dumps(audit_report))
            pnpm = directory / "pnpm"
            pnpm.write_text(
                "#!/usr/bin/env node\n"
                "const fs = require('node:fs');\n"
                "console.log(fs.readFileSync(process.env.AUDIT_FIXTURE, 'utf8'));\n"
                "process.exitCode = Number(process.env.AUDIT_STATUS);\n"
            )
            pnpm.chmod(0o755)
            env = os.environ.copy()
            env.update({"PATH": f"{directory}:{env['PATH']}",
                        "AUDIT_FIXTURE": str(fixture), "AUDIT_STATUS": str(status)})
            return subprocess.run(
                ["node", str(ROOT / "node_modules/audit-ci/dist/bin.js"), "--config", str(config)],
                cwd=ROOT, env=env, capture_output=True, text=True, timeout=30,
            )

    def test_policy_keeps_high_gate_dev_dependencies_and_registry_failures(self):
        policy = self.policy()
        self.assertTrue(policy["high"])
        self.assertFalse(policy["skip-dev"])
        self.assertFalse(policy["pass-enoaudit"])
        self.assertEqual(policy["package-manager"], "pnpm")
        self.assertEqual(policy["retry-count"], 0)
        self.assertEqual(policy["allowlist"], [])

    def test_rejects_retired_braces_advisory_under_real_policy(self):
        result = self.run_audit(braces_report(RETIRED_ADVISORY))
        output = result.stdout + result.stderr
        self.assertNotEqual(result.returncode, 0, output)
        self.assertIn(f"{RETIRED_ADVISORY}|semantic-release>micromatch>braces", output)

    def test_accepted_exposure_remains_private_release_only_with_static_patterns(self):
        package = json.loads((ROOT / "package.json").read_text())
        config = json.loads((ROOT / ".releaserc.json").read_text())
        self.assertTrue(package["private"])
        self.assertFalse(package.get("dependencies"))
        self.assertEqual(config["branches"], ["main", {"name": "develop", "prerelease": "beta"}])
        analyzer = next(p[1] for p in config["plugins"] if p[0] == "@semantic-release/commit-analyzer")
        self.assertTrue(all(set(rule) == {"type", "release"} for rule in analyzer["releaseRules"]))
        self.assertTrue(all(rule["type"].isalpha() for rule in analyzer["releaseRules"]))
        self.assertNotIn("@semantic-release/npm", [p[0] if isinstance(p, list) else p
                                                for p in config["plugins"]])

    def test_rejects_each_old_undici_high_advisory_and_combination(self):
        for advisories in [(advisory,) for advisory in UNDICI_ADVISORIES] + [UNDICI_ADVISORIES]:
            with self.subTest(advisories=advisories):
                result = self.run_audit(undici_report(advisories))
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_old_undici_criticals_cannot_reuse_the_test_exception(self):
        for advisory in UNDICI_ADVISORIES:
            with self.subTest(advisory=advisory):
                result = self.run_audit(undici_report((advisory,), "critical"), self.exception_policy())
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIn(advisory, result.stdout + result.stderr)

    def test_rejects_unapproved_undici_high_or_critical_in_development_dependencies(self):
        for advisory in ("GHSA-4w7w-5xrc-9h26", "GHSA-xxxx-yyyy-zzzz"):
            for severity in ("high", "critical"):
                with self.subTest(advisory=advisory, severity=severity):
                    result = self.run_audit(undici_report((*UNDICI_ADVISORIES, advisory), severity))
                    self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_accepts_only_approved_advisory_and_derived_peer_cycle(self):
        result = self.run_audit(braces_report(), self.exception_policy())
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn(FIXTURE_ADVISORY, result.stdout + result.stderr)

    def test_accepts_clean_report_under_real_policy(self):
        clean = {"advisories": {}, "metadata": {
            "vulnerabilities": {"info": 0, "low": 0, "moderate": 0, "high": 0, "critical": 0}}}
        result = self.run_audit(clean, status=0)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_rejects_new_high_or_critical_even_in_same_package(self):
        for severity in ("high", "critical"):
            with self.subTest(severity=severity):
                unrelated = "GHSA-xxxx-yyyy-zzzz"
                audit_report = braces_report()
                other = braces_report(unrelated)["advisories"]["0"]
                other.update({"id": 1, "severity": severity})
                audit_report["advisories"]["1"] = other
                audit_report["metadata"]["vulnerabilities"][severity] += 1
                result = self.run_audit(audit_report, self.exception_policy())
                output = result.stdout + result.stderr
                self.assertNotEqual(result.returncode, 0, output)
                self.assertIn(f"{unrelated}|semantic-release>micromatch>braces", output)

    def test_rejects_expired_or_inactive_exception(self):
        for changes in ({"expired": True}, {"active": False}):
            with self.subTest(changes=changes):
                result = self.run_audit(braces_report(), self.exception_policy(**changes))
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_registry_error_is_not_treated_as_success(self):
        result = self.run_audit({"error": {"code": "ENOAUDIT", "summary": "Synthetic registry failure"}}, status=1)
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_malformed_registry_output_is_not_treated_as_success(self):
        result = self.run_audit({}, raw="not JSON", status=2)
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
