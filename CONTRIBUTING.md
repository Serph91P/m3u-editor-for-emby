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
Guide and playback requests resolve the current versioned tuner channel ID,
never just its numeric upstream stream ID.

Normal M3U exports, tuner channel scans, and native tune requests share an
on-demand lineup check: a non-empty snapshot is reused for 30 seconds; a valid
empty snapshot is reused for 5 seconds. A failed check is not an empty lineup:
it is surfaced and regular callers share a separate 5-second retry window.
If the plugin observes an invalidation before it can publish an M3U export or
tuner scan, that request fails rather than returning stale channels or pretending
the lineup is empty. The next normal request uses the current lineup.

When direct Live TV is configured, a server entry point checks the lineup and
Emby's stored tuner channel IDs at startup and once a minute while idle. If a
successful, nonempty lineup has different IDs, it starts Emby's built-in guide
task through its scheduler (with the normal DVR entitlement check). This is a
native catalog refresh, not just a tuner scan; no manual guide refresh is
needed. That task uses the normal server-wide guide and timer processing. The
plugin scopes a known-good lineup to the task's own tuner callbacks and checks
native catalog readback afterwards. An unchanged catalog does not trigger a
task. A failed lineup read or entirely empty lineup does not trigger automatic
removal. If the task finishes without the expected items, the next check backs
off for five minutes. External M3U clients retain their own refresh schedule.

Upstream stream IDs do not prove continuity. The plugin versions each observed
native channel and its media sources and keeps unchanged v2 IDs across restarts.
An observed rename, disappearance or replacement retires the old version even
if the original row shape later returns. Numeric and unproven v1 references
are rejected, so existing v1 channels are republished once with new IDs. Saved
items and recording rules that reference retired IDs may have to be reselected;
the plugin never rebinds them by number, name or EPG ID.

This detects observable listing changes, not a content swap behind identical
listing data. There is also no atomic guarantee between the last listing check
(subject to the lineup cache) and the later numeric stream GET; previously
exported M3U URLs remain under the provider's control. Verify native playback,
guide completion and recording separately from tuner enumeration or export.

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
