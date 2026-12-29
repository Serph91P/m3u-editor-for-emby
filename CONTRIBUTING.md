# Contributing to m3u-editor for Emby

## Architecture

### Emby DI and SimpleInjector

Emby's `ApplicationHost.CreateInstanceSafe` scans the plugin assembly and
auto-registers public classes whose constructors match known DI types. These
classes can be instantiated before the `Plugin` constructor runs.

Consequently, `Plugin.Instance` may be null and plugin configuration paths may
not be initialized during service construction. Never access
`Plugin.Instance`, `Plugin.Instance.Configuration`, or configuration-backed
paths from a service constructor. Defer that work to runtime methods.

### Persistent Configuration

Emby serializes `PluginConfiguration` to XML. Use it only for durable settings
and state that must survive restarts. Keep transient connection, probe, cache,
and managed-action state in the service responsible for it.

### Direct Live TV Path

The tuner consumes the configured Xtream-compatible m3u-editor output directly.
Changes to channel identity must preserve a stable mapping between Emby's tuner
channel ID and the upstream stream ID so guide and playback requests resolve the
same channel.

Normal M3U exports, tuner channel scans, and native tune requests share an
on-demand lineup check: a non-empty snapshot is reused for 30 seconds; a valid
empty snapshot is reused for 5 seconds. A failed check is not an empty lineup:
it is surfaced and regular callers share a separate 5-second retry window.
No background polling, guide refresh, or probe action is needed to check the
lineup. These bounds apply to plugin requests, not to when Emby or an external
M3U client next requests them.
If the plugin observes an invalidation before it can publish an M3U export or
tuner scan, that request fails rather than returning stale channels or pretending
the lineup is empty. The next normal request uses the current lineup.

Xtream stream IDs are not stable identities across row replacement. The native
tuner versions its channel and media-source IDs with the observable record and
the source account. Legacy numeric mappings and changed mappings fail closed;
Emby needs to discover the new channel ID through its regular channel scan.
This can require reselecting saved channels or recording rules that reference
the old ID. The plugin does not redirect an old ID using the name, number or
EPG ID. A provider reusing an ID with identical metadata is not distinguishable
from an unchanged row; previously downloaded M3U URLs also remain under the
provider's control. Validate native playback and recording separately from the
export path before release.

The current record fingerprint includes the display name, so it also rejects
a saved reference after a display-only rename (see #201). Dropping the name
from the fingerprint is not a safe fix: a reused stream ID can have the same
second-resolution `added` value and the same guide ID, category, and number.
An immutable upstream identity and a playback route that validates that identity
are needed to distinguish these cases reliably. That would not by itself prove
that legacy saved references are migratable or make Emby discover a new native
item; verify those paths separately from a successful tuner scan.

When m3u-editor supplies `stream_stats`, pass the available media metadata to
Emby and bypass redundant probing only for covered streams. Streams without
complete metadata must retain Emby's normal probe path.

### Managed Publishing

Managed publishing is capability-gated and owned by m3u-editor. Preserve these
boundaries when changing the integration:

- Treat setup and advertised catalogs as versioned backend contracts.
- Write only beneath approved, confined local roots.
- Apply a complete generation atomically; never mutate an active generation in
  place.
- Keep the previous plugin-owned generation available for rollback.
- Report mapping results to m3u-editor and restore the previous generation when
  a required callback fails.
- Never delete files that are not recorded as plugin-owned.

The Emby configuration page is an operations surface for readiness, reconcile,
rollback, logs, updates, and direct Live TV settings. Publishing setup remains
in m3u-editor.

### Empty Guide Grid

If the Emby guide has data but displays no channels, check browser local storage
for a stale `guide-tagids` filter. Clear it from the guide filter UI or run:

```js
localStorage.removeItem('guide-tagids');
```

## Development Workflow

### Stable and beta releases

After a stable promotion from `develop` to `main`, merge `main` back into
`develop` before accepting further beta-release work so the next beta includes
the published stable changes. A back-sync by itself does not release anything.
Every new beta or stable release consumes the next shared numeric patch; the
`-beta.1` suffix selects the beta channel, not a second version counter. A
stable promotion must include the latest published beta. The first release on
the shared sequence is stable and takes the next patch above every earlier
release, for example `v1.7.4` after `v1.7.3-beta.1`. CI on `develop` defers fresh
betas until that release is published and verified. Back-sync remains a reviewed branch
operation, not an automated merge.

Keep unrelated changes on separate short-lived branches. Do not carry an
uncommitted change into unrelated work; commit a work-in-progress snapshot or
stash it first.

### Build

Requires .NET SDK 10.0 and its .NET 10 test host for the mandatory `net10.0` tests.
The helper restores dependencies, runs the real test suite, and publishes only
if tests pass. The plugin still targets `netstandard2.0`; this contributor SDK
requirement does not change the supported Emby host runtime.

```bash
cd Emby.M3uEditor.Plugin
bash build.sh
```

Output: `Emby.M3uEditor.Plugin/out/Emby.M3uEditor.Plugin.dll`

### Release tooling safeguards (repository root)

Use Node.js 26.13 or newer (CI pins 26.15.1) and pnpm 10.34.9 as selected by
`package.json`'s `packageManager`. CI uses the pinned official pnpm setup
action before Node's pnpm-store cache. The root release tooling uses only
`pnpm-lock.yaml`, not an npm lockfile.

```bash
pnpm install --frozen-lockfile --ignore-scripts
pnpm run audit:release
npm --prefix tests/e2e ci --ignore-scripts
python3 -m unittest discover -s scripts/release/tests
node scripts/release/tests/release-toolchain-smoke.mjs
```

The separate `tests/e2e` npm project supplies the offline TypeScript reporter
runner; these fixture tests do not contact Emby or run browser benchmarks.
Release safeguards also build fresh disposable linked Git worktrees and verify
that an injected real test failure prevents DLL publication. The release loader
smoke invokes no prepare or publish hooks. See
[`scripts/release/SECURITY.md`](scripts/release/SECURITY.md) for audit policy.

CI runs on pull requests and on pushes to `main` and `develop`. It splits these
safeguards into parallel jobs with `scripts/release/tests/run-shard.sh`. The
required `Build & Test` check passes only if every part succeeded.

Successful CI releases call `refresh-plugin-catalogs.yml` with the exact source
SHA. After the [catalog cutover](scripts/release/README.md#catalog-writer-cutover),
refresh catalogs for edits to legacy releases via **Refresh Plugin Catalogs** on
the default branch (`main`). Token-generated release events alone are not a CI
continuation.
