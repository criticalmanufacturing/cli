---
name: cli-prepare-release
description: Prepare Critical Manufacturing CLI stable releases and development prereleases, open bump PRs, and publish GitHub Releases with workflow monitoring after explicit confirmation. Never infer merge or publication approval.
---

# Prepare and publish a CLI release

## Workspace and authorization

- Use an isolated worktree of `criticalmanufacturing/cli`, not the supplied checkout, for release changes. Inspect and preserve existing work. By default, fetch current main/development and tags, record their SHAs, and create release branches from the latest fetched source-branch commit. Tell the user that you will fetch and use a separate worktree, then proceed without an extra permission question. Reuse an appropriate existing worktree or matching branch/PR instead of duplicating it; refresh stale preparation against current source history. Honor an explicitly requested base/ref or workspace constraint.
- Read AGENTS.md, PUBLISHING.MD, package.json, .versionrc.json, the PR template, and applicable repository instructions. Run SDK/tool-dependent commands in the CLI devcontainer.
- Skill edits do not authorize release execution. Push/open PRs only within the user's authorized scope; local-only/no-push requests stop at reviewable local changes and proposed PR text, without invented URLs.
- Never merge a PR without an explicit command to merge that PR. Preparing releases, approving plans, saying "next", or agreeing to wait does not authorize merging. Never enable auto-merge or a merge queue, alter publishing workflows/settings, or directly update main/development to simulate a PR merge.
- Check the effective rulesets for the target branch. `main` currently requires **Create a merge commit**. `development` currently requires linear history and **Rebase and merge** for ordinary PRs, including prerelease bumps. The stable back-merge is an exception to that policy because preserving `main`’s commit IDs requires a merge commit. Keep the back-merge PR open if an approved exception is unavailable. Obtain the required review and checks before using any authorized exception. State the intended merge method in each PR and preserve the separate authorization for merging.

## Choose the flow and versions

| Request | Source/version baseline | Destination and publication |
| --- | --- | --- |
| Standalone prerelease | Latest development | Bump PR into development; npm `next` |
| Stable release | Latest `development` for the release branch, latest `main` for the version baseline | Release PR to `main`, back-merge PR to `development`, then stable publication to npm `latest` |

For a standalone prerelease, open or resume its development bump PR. For a stable release, put the stable bump and changelog in the release PR to `main`. Verify any requested reuse of an existing bump against `npm/package.json`, `cmf-cli/cmf.csproj`, and `core/core.csproj`. Verify that the relevant PR has merged before publication. Report the publishing outcome for an existing published version and reuse a matching draft.

**Standalone prerelease:** Calculate from fetched development, not main. Stable `6.0.1` means no prerelease bump since convergence with main: increment the patch to `6.0.2-0`. Numeric prereleases retain the numeric version and increment the suffix: `6.0.1-0` -> `6.0.1-1`, `6.0.1-4` -> `6.0.1-5`.

Use an explicitly supplied version as the requested target. If it differs from the default or conflicts with the rules (invalid/nonnumeric suffix, stable development target, downgrade, already published version), explain before making changes and ask whether the user intends a one-time override and/or wants the skill changed. Never silently substitute a version, rewrite this skill, overwrite a released tag, or republish a package. Execution still requires a valid, unpublished target appropriate to the channel.

**Stable:** Calculate from fetched main, never development; default main `6.0.0` -> stable `6.0.1`, without a prerelease suffix. Honor an explicit bump/version newer than main; clarify ambiguous overrides. Development may already have any prerelease of that target, but this is not a prerequisite and does not change the intended stable target. Default the subsequent development version to the next patch prerelease: stable `6.0.1` -> development `6.0.2-0`. Show both targets before changes without asking to confirm an unambiguous default. Check cross-file versions and existing tags on relevant branches.

Historical examples (do not copy obsolete versions or validation claims): stable [#625](https://github.com/criticalmanufacturing/cli/pull/625), branch `main-release-5.7.1` from development into main; synchronization [#646](https://github.com/criticalmanufacturing/cli/pull/646), main into development with body `chore: release 5.8.0`; prerelease [#867](https://github.com/criticalmanufacturing/cli/pull/867), `bump/6.0.1-0` into development with title `chore: bump to 6.0.1-0`. The 5.8.0 stable bump commit itself used `chore: release 5.8.0`; the current naming convention below supersedes that historical bump wording. [#765](https://github.com/criticalmanufacturing/cli/pull/765) is a main-to-development example about scaffolding, not release synchronization.

## Prepare PRs

Inspect live refs and matching PRs before writes. Never overwrite concurrent work. Use an exact force-with-lease only for an authorized rewrite of a preparation branch; never force-push main or development.

For every bump:

- Use the existing root `npm run bump:*` scripts; inspect their semantics against the starting version. Removing a prerelease suffix does not always require increasing the numeric version. Default standalone numeric transitions use `bump:pre`; other available prerelease scripts include `bump:pre:feature` and `bump:pre:breaking`. Do not assume `bump:pre:patch` exists. If existing scripts cannot consistently produce a requested target, resolve the tooling gap with the user instead of hand-editing versions/changelog.
- Include **all generated bump changes in exactly one Conventional Commit**: npm/package.json, npm/package-lock.json, both .NET versions, CHANGES.md, and any other intended generated metadata. Inspect the full diff, preserve stable changelog entries, and verify matching versions/lock metadata. When refreshing a PR, consolidate the final bump diff on current source history; leave no extra synchronization/cleanup commits in a bump PR.
- Validate commit/PR titles using the repository's commitlint configuration and installed commitlint CLI in the devcontainer. Merge/squash messages can inherit those titles and fail later checks. Report the actual validation and intended merge method.

**Standalone prerelease:** Create/resume `bump/X.Y.Z-N` from latest development, generate/validate the bump, and push/open the authorized PR to development titled `chore: bump to X.Y.Z-N`. Report it and ask whether to wait for merge as described below. Do not start the stable sequence.

**Stable sequence:** Create PRs one at a time, informing the user and stopping after each creation. An initial request opens only PR 1. In an established sequence, "next"/"next PR" means exactly the next PR, never merging or automatically advancing further. Determine progress from conversation and live GitHub state, not checkout identity. Verify each preceding PR is merged before proceeding; otherwise report the dependency and stop.

1. **Stable into main.** Branch `main-release-X.Y.Z` from the latest `development`. Generate the stable bump and changelog on that branch, using the latest `main` version as the baseline. Use `chore: bump to X.Y.Z` for the bump commit and `Release X.Y.Z` for the PR. Review the full release diff and confirm the required `main` checks, including MES 10, 11, and 12 scaffolding. Merge with a merge commit.
2. **Main back into development.** After the release PR merges and the user says "next", fetch both branches. If `git merge-base --is-ancestor origin/main origin/development` succeeds, the history is already synchronized. Otherwise, open or reuse a direct `main` → `development` PR titled `chore: release X.Y.Z`. A PR with zero changed files is valid when `main` has release commits that are missing from `development`. Use a merge commit titled `chore: release X.Y.Z` so those commit IDs become ancestors of `development`. If GitHub only offers rebase, leave the PR open and report that the merge requires an approved exception to the development rules. After the merge, fetch and repeat the ancestry check.
3. **Stable publication.** The stable release is eligible for publication after the back-merge. Follow the preview and confirmation steps below. An authorized draft can be prepared separately and left unpublished until the back-merge and publication approval are complete.
4. **Next development prerelease.** When requested after the back-merge, create `bump/X.Y.Z-N` from the latest `development` and generate the next prerelease while retaining stable release notes. Open `chore: bump to X.Y.Z-N` into `development` and use **Rebase and merge** under the current rules.

When giving merge instructions, use `chore: release X.Y.Z` for the stable promotion and back-merge. Keep the generated version bump commit as `chore: bump to X.Y.Z`. Apply these names to new work and preserve existing commit IDs and release tags.

For stable handoffs, report the promotion PR, back-merge PR, and any requested prerelease PR in dependency order, with actual URLs and readiness. Describe an already-synchronized history using the verified branch refs. Report the separate state of the draft or publication.

## Validation scope

Run only the corresponding root bump command, package-age checks, and title lint in the devcontainer unless the user separately requests more. Verify npm's minimum-release-age setting (currently 3 days), use an existing npm age-check command if available, and run `npm run check:nuget:min-age`. Configuration verification is not a full locked-dependency age audit. Inspect generated files and run `git diff --check` (use `core.whitespace=cr-at-eol` for existing CRLF files). Report exact results and skips.

Do not run builds, dotnet/npm tests, integration suites, or act by default. Use `HUSKY=0` for commits when pre-commit hooks would otherwise run excluded tests; do not change shared hooks or CI configuration.

## Wait for merge

After creating/reopening a bump/release PR, ask: "Should I wait for this PR to be merged, then prepare the GitHub release/prerelease for your final confirmation?"

- **Yes:** Poll that exact PR every **30 seconds**, provide progress updates, and stop on user request. Require merged state/merge timestamp; closed alone is insufficient. If closed unmerged or queries fail, report it rather than assuming success. Never merge without separate explicit authorization.
- **No:** Stop polling and say: "Tell me when you want to prepare the GitHub release/prerelease." Do not poll in the background.
- **Merged:** Prepare the preview below. Agreement to wait authorizes only polling/preparation, never tagging or release creation.

## Preview, confirm, publish, and monitor

**Always show the concrete preview and obtain final explicit confirmation before creating any GitHub release/prerelease, including drafts.** General publishing requests, PR approval, and earlier intent do not replace this confirmation. Any changed SHA, notes, or other preview field requires a new preview and confirmation. Skill edits authorize no publication.

1. Verify that the bump or release PR merged. For stable publication, also verify that `development` contains the `main` release commit. Refresh the publication branch, record its head SHA, and verify matching npm and .NET versions. Use `development` with the prerelease flag for npm `next`, and `main` with the stable flag for npm `latest`. Identify the workflow by `.github/workflows/npm-publish.yml` and verify its `release: published` trigger at that SHA. The workflow selects the npm channel from `release.prerelease`.
2. Inspect recent releases of the same kind and ancestry/comparison ranges; choose an appropriate previous published tag rather than trusting list order. Examples: [6.0.1-0](https://github.com/criticalmanufacturing/cli/releases/tag/6.0.1-0) from development and [6.0.1](https://github.com/criticalmanufacturing/cli/releases/tag/6.0.1) from main. Title and tag are the exact version, without `v`.
3. Generate notes with `POST /repos/criticalmanufacturing/cli/releases/generate-notes`: `tag_name` = version, `target_commitish` = recorded head SHA, `previous_tag_name` = selected base. This is the API equivalent of **Generate Release Notes**, not publication. Review and retain the generated `## What's Changed`, PR/author entries, optional `## New Contributors`, and `**Full Changelog**` comparison link. Do not replace it with CHANGES.md or handwritten notes. See [GitHub Releases REST API](https://docs.github.com/en/rest/releases/releases#generate-release-notes-content-for-a-release).
4. Show exactly how it will appear: repository, title/tag, branch and full SHA, **Pre-release**/**Latest** badge, npm `next`/`latest`, and the complete generated Markdown description. Explain that publication triggers npm-publish. Ask explicitly whether to create this exact release/prerelease and **wait for confirmation**. Do not create a tag/draft for the preview.
5. After confirmation, recheck the branch head, tag, and release state. If the head advanced, revalidate the candidate, regenerate the notes, and return to preview and confirmation. Stop if an existing tag points to another commit. Use the exact version for `tag_name` and `name`, the verified SHA for `target_commitish`, and the reviewed notes for `body`. Set `prerelease: true` and `make_latest: "false"` for development or `prerelease: false` and `make_latest: "true"` for main. For draft-only approval, create with `draft: true`, verify the draft is unpublished, and stop. For explicit publication approval, publish a matching draft with `PATCH /repos/criticalmanufacturing/cli/releases/{release_id}` and `draft: false`, or create a release with `draft: false` if there is no draft. A missing tag is created at the verified SHA on publication. For an already published release, inspect the existing run. Preserve JSON types and Markdown newlines with a structured request body.
6. Verify returned title/tag/flags and resolved tag SHA. Find the newly triggered npm-publish.yml run by release event, exact tag/SHA, and publication time. Do not substitute an older/different run. If absent, inspect trigger/authentication restrictions; do not dispatch another workflow or claim success. Actions' GITHUB_TOKEN generally cannot trigger another workflow by creating a release; use an authorized user/app credential capable of generating the event, without exposing credentials.
7. Wait through completion, checking in short intervals with progress updates. Success requires the **entire workflow** to succeed, including NuGet. Report release/run URLs, version, branch, npm channel, and conclusion. On failure inspect failed job/step logs, explain the cause and any partial publication; npm can succeed while NuGet fails. Report cancellation, timeout, or access limits accurately. A GitHub Release alone is not proof of package publication. Never automatically rerun publishing, delete tags/releases/assets, or republish: duplicate packages/assets require a scoped recovery decision from the user.
