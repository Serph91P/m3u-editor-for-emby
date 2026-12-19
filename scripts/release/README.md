# Restart-safe GitHub releases

CI runs **`node scripts/release/release.mjs`** for both first publication and recovery.
Do not retry publication with the native semantic-release CLI or delete an orphan tag.
`.releaserc.json` defaults that CLI to dry-run; only the controller determines a
new shared-sequence version. It uses the same locked commit analyzer, notes
generator, prepare command and asset definitions. For a legacy reservation it
still invokes the historical native planner in a disposable Git snapshot with
that candidate tag omitted. Production refs and `GITHUB_SHA` are never rewritten.

The `main` and `develop` release jobs share one concurrency group. The controller
joins remote version tags with the complete authenticated release list, including
drafts, and rechecks both before reserving a version. An active reservation on the
other branch blocks new publication; rerun its owning branch first. Do not rerun
pre-transition workflows after enabling the shared sequence: those old workflow
definitions do not cooperate with the shared concurrency group.

A release belongs to the shared sequence when its source sets `releaseSequence` in
`.releaserc.json`. All others are legacy, including betas such as `v1.7.3-beta.1`
published before the switch, and retain their tags, notes and assets. The first
shared release must be stable and takes the next patch above the highest legacy
release: `v1.7.4` after `v1.7.3-beta.2`, or `v1.8.1` after `v1.8.0-beta.1`. Fresh
betas are held until its tag, published release and channel notes are verified.
Then, e.g. after `v1.7.4`: `v1.7.5-beta.1`, `v1.7.6-beta.1`, `v1.7.7`; each uses a
different numeric core. The catalog gives every release with its own core the DLL
version `X.Y.Z.0`; only legacy betas that share a core keep `X.Y.Z.N`. Stable notes cover the previous stable through the
cumulative promotion; beta notes start from the newest reachable published build.

## Required authority and source

The existing trusted `push`-only `main`/`develop` job, successful Build & Test and
CodeQL dependencies, origin identity and live branch/SHA guards remain mandatory.
`GITHUB_TOKEN` supplies REST and ephemeral URL-scoped Git authentication; checkout
credentials stay unpersisted. No token is placed in a Git URL, file or command-line
argument. Git redirects are refused. The release job explicitly has `actions: read`
for historical workflow/run/job verification as well as its existing write rights.

An interrupted ancestor's artifacts are built from its exact tag source in a clean
checkout, not the newer controller commit. Its source must have a completed same-repo,
non-fork **push** CI run with successful exact-SHA **Build & Test** and **CodeQL
Security Analysis** jobs. The old Release job (and therefore the overall run) may
have failed. Current controller CI gates are never impersonated for an old source.
Unprovable source history or unsupported historical configuration stops publication.

## Recovery boundary and states

For each native channel, the highest published, source-reachable version with
matching tag identity, native channel notes and a fully verified immutable bundle is
the recovery frontier. Its assets are checked before any successor tag, notes or
release write, even when a newer releasable commit exists; incomplete or conflicting
published assets stop the run and are never repaired. The full authenticated release
list is paginated, including drafts. Missing older releases
below that frontier are superseded historical gaps and remain untouched. Without a
frontier, all matching candidates are considered. A tag-only or notes-present
candidate **above** the frontier is reconciled before any new version; multiple
unresolved candidates stop without writes. New shared reservations cannot be
superseded by advancing the other channel.

Notes use semantic-release v25's `refs/notes/semantic-release-<tag>` format. The
prerelease identifier `beta` is not a channel: native develop notes contain
`{"channels":["develop"]}`, stable notes `{"channels":[null]}`. Existing notes,
tags, release bodies and uploaded bytes are never overwritten or deleted.

The controller resumes these states:

1. Native new release plan: build and verify, then push the exact tag.
2. Tag without notes/release: reconstruct the same native version/source/channel,
   add only missing channel notes, independently read them back from the remote.
3. Notes without a release: create a draft and reconcile its assets.
4. Draft with correct partial uploads: verify existing assets, upload only missing
   ones, then publish and verify final state. An accepted write with a lost response
   (including HTTP 422) is resolved by readback, not blind duplication.
5. Fully published: verify all four assets and return success without release
   writes. Historical native release dates/bodies and branch target metadata are
   preserved. Success still permits the `update-manifests` CI job to call
   `refresh-plugin-catalogs.yml` with the **controller** `source_sha`; the generator
   reads published releases.
   Default `manifest.json` / `manifest-beta.json` paths are unchanged.

DLL/ZIP/SHA256/MD5 form one bundle. New builds normalize compiler paths and ZIP
metadata. An original non-reproducible ZIP is retained after checking its single DLL
payload and sidecars. A path-dependent original DLL is compared to the exact-source
rebuild without loading it: PE/CLR machine, runtime, flags, section permissions and
loader settings, managed metadata (including version/source), method bodies, static
data and resources must match. Debug-driven layout changes are accepted only with a
valid image size and the standard Roslyn AnyCPU CLR import/jump/relocation layout;
other native directories are refused. MVID/PDB differences are normalized, never
machine or runtime identity. Unsupported native/static layouts fail closed. Missing sidecars are
computed from the retained original bytes, not from a replacement ZIP.

Conflicting source/version/channel/notes, duplicate or corrupt assets, empty/starter
uploads and incomplete published releases stop safely. No automatic asset cleanup.
403, malformed responses, persistent 500s and timeouts never mean “not found”. Reads
have at most three attempts, with a 15-second request deadline. Creation sends **at
most one POST per invocation**. A successful response supplies only an ID hint:
its exact authenticated `GET /releases/{id}` must match the expected identity
before asset writes. The full paginated list still detects duplicates/conflicts;
a stale empty list does not override an independently verified exact ID.
Without a response ID (500, disconnect, timeout or 422), only up to three bounded
list readbacks may establish creation. Missing exact IDs are likewise read back
at most three times. If visibility cannot be proved, the invocation fails with
creation uncertainty and no uploads, rather than sending another create POST.
Upload likewise sends at most one POST per missing asset per invocation. Its
response supplies only an asset-ID locator: authenticated metadata and byte GETs,
plus membership in this release, must prove the expected name/state/size/digest and
bytes. An uncertain upload uses up to three readback rounds, then fails closed
without publishing or blindly uploading again. Existing drafts also bind their
known release ID and independently fetch it. Verification checks both the complete
paginated asset collection and the exact release's asset view; either view's
unknown, duplicate or conflicting assets stop the run. An empty stale collection
cannot erase assets freshly verified on that release. Publish retains its bounded
three-attempt PATCH path, but determines state from the exact release-ID GET, not
just the release collection or write acknowledgement.
Source authority is rechecked before publication writes.

A later trusted push/re-run uses this same entrypoint and first reconciles visible
releases. There is no persistent creation journal or globally atomic POST
idempotency: after an ambiguous create, restarting while the server still hides
that draft in the list can create a duplicate. Establish visibility before retrying
an uncertain run; visible duplicate/conflicting drafts fail closed and are never
automatically selected, renamed or deleted. No dispatch/release-event workaround
or new account is needed.

## Catalog writer cutover

GitHub loads the workflow definition for a release event from the tagged revision.
Renaming the workflow on the branches does not retire the old definition on
immutable legacy tags. That old writer can regenerate the entire catalog using the
legacy schema, even when only a release description was edited.

Owner checklist, after review and separate authorization for integration:

1. Before merging to `develop` (a successful no-release run can still refresh the
   catalogs), disable only the old **Update Plugin Manifests** workflow ID
   `270568197` (`.github/workflows/update-manifests.yml`). Read back its disabled
   state. Do not edit legacy tags, releases or DLLs.
2. Before allowing the first replacement write, cancel or let finish all active
   and queued runs of that old workflow **and** pre-cutover CI runs that can still
   call it as a reusable workflow. Confirm they are terminal; do not rerun them
   after the cutover. Disabling the standalone workflow is not proof that its
   old callers have drained.
3. Use only **Refresh Plugin Catalogs** (`refresh-plugin-catalogs.yml`) going
   forward. CI passes its exact successful source SHA. Human release events that
   reach the replacement use the generator from the default branch, not the event
   tag. For legacy release edits, dispatch **Refresh Plugin Catalogs** on `main`
   once the replacement is on the default branch. The manual path does not accept
   a source override. Verify both public manifests on `gh-pages`; their URLs do
   not change.

## Offline verification

```sh
npx --yes pnpm@10.34.9 install --frozen-lockfile --ignore-scripts
npx --yes pnpm@10.34.9 run audit:release
npm --prefix tests/e2e ci --ignore-scripts
python3 -m unittest discover -s scripts/release/tests
# Focused native Git/HTTP/controller/build matrix:
node --test scripts/release/tests/release-recovery.mjs
```

The unittest driver gives the complete native Node matrix a bounded 600-second
budget for hosted-runner variation and real builds. This is not a release deadline:
HTTP requests still expire after 15 seconds, with at most three read attempts;
per-case deadlines, assertions and all source/CI/version/asset gates are unchanged.

Tests use disposable bare Git remotes, real native planning/builds, synthetic HTTP
Git/GitHub servers and synthetic credentials. They verify durable refs/assets and
zero-write conflict boundaries. They do not publish to GitHub, update live manifests,
merge, deploy or substitute for the owner's final live-release acceptance.
