# Release dependency audit

This private Node.js project is release tooling, not code shipped in the Emby plugin.
Use the `packageManager` pin (`pnpm@10.34.9`), run
`pnpm install --frozen-lockfile --ignore-scripts`, then `pnpm run audit:release`.
The same high/critical audit gate runs on pull requests and before releases.
Development dependencies are included; registry failures fail closed and retries
remain disabled. The audit allowlist is empty; no audit bypass is used.

## Retired exception: GHSA-vfj7-8cjw-p6xm

GitHub withdrew [GHSA-vfj7-8cjw-p6xm](https://github.com/advisories/GHSA-vfj7-8cjw-p6xm)
on 2026-10-23 without listing a patched version. The temporary exception for
`braces@3.0.3` via `micromatch` in `semantic-release` and
`@semantic-release/commit-analyzer` expired on 2026-11-19 at 00:00 UTC and was
removed. The locked dependency graph is unchanged. Neither the withdrawal nor
a clean registry audit is a patch to `braces`. If the registry returns this
advisory as high or critical, the current policy rejects it.

Release branch names and custom commit-analysis `type` patterns remain fixed,
repository-controlled values. The release tooling is private and is not shipped
in the plugin. Tests still guard those constraints and the absence of npm publishing.

## Native removal of unused npm publishing dependencies

The explicit `.releaserc.json` plugin list does not configure npm publishing.
The unused dependency closure is removed using pnpm's documented
`'semantic-release>@semantic-release/npm': '-'` override in
`pnpm-workspace.yaml`. The configured plugin list is unchanged. Handlebars remains
pinned to the patched compatible release used for release notes. No installed
bundle is edited and no stub is substituted. Do not add npm publishing without
revisiting this removal; the real configuration-loader smoke guards that contract.

Fresh frozen installs contain neither `npm` nor `@semantic-release/npm`. The
three old bundled-undici risk exceptions (`GHSA-2m5v-pch6-74hx`,
`GHSA-qrxm-fqhp-jwvm`, `GHSA-xjj6-f33q-929c`) are therefore obsolete and removed.
They were temporary risk acceptance, **not an undici security fix**. Reintroducing
an affected undici version, including only as a development dependency, must fail
the audit on each of those high advisories.

Tests use native pnpm-shaped synthetic registry reports with the actual pinned
audit-ci CLI. A test-only exception under a synthetic advisory ID, with expiry
relative to the test run, covers acceptance across both dependency paths,
expiry/inactivation and rejection of unrelated high/critical advisories. Other
fixtures exercise the real policy with the retired braces advisory, former undici
advisories, clean reports, malformed output and registry errors. These fixtures
are policy tests, not a real registry audit. Always run `pnpm run audit:release`
separately against the real registry. The release-toolchain smoke loads the real
configuration and plugins without invoking prepare or publish hooks.
