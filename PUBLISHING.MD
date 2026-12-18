
# cmf-cli Release & Publishing Guide

Binary publication uses the existing `CRITICALMANUFACTURING_IO_USER`,
`CRITICALMANUFACTURING_IO_TOKEN` and `CRITICALMANUFACTURING_IO_IP` settings, and verifies every
ZIP on GitHub and criticalmanufacturing.io before publishing npm. China mirror failures
are temporarily logged as warnings and do not block publication.
See [release artifact publication](.github/RELEASE-ARTIFACTS.md) for setup and
mirror requirements.

## Trusted publishing

npm and NuGet packages are published with
[trusted publishing](https://docs.npmjs.com/trusted-publishers/) using GitHub
Actions OIDC, so no long-lived npm or NuGet tokens are stored in this repository.
The `publish-npm` and `publish-core-nuget` jobs request short-lived credentials
with `permissions: id-token: write`; there is no `NPM_TOKEN` or `NUGET_API_KEY`
secret.

### npm

Configure a trusted publisher for `@criticalmanufacturing/cli` on npmjs.com
(Package settings → Trusted publishing → GitHub Actions):

- Organization or user: `criticalmanufacturing`
- Repository: `cli`
- Workflow filename: `npm-publish.yml`
- Environment name: leave empty
- Allowed actions: enable **npm publish** (direct publish, not only staged publishing)

Create the configuration shortly before the next release: a new npm trusted
publisher must complete its first successful publish within two days.

The publish job uses Node 24 because trusted publishing requires npm CLI 11.5.1
or later. After the first successful tokenless release, restrict token access on
the package (Settings → Publishing access → **Require two-factor authentication
and disallow tokens**), revoke the old `NPM_TOKEN` on npmjs.com, and delete the
GitHub secret.

### NuGet

Configure a [trusted publishing policy](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
on nuget.org (Account menu → Trusted publishing) for the owner that owns
`CriticalManufacturing.CLI.Core`:

- Repository owner: `criticalmanufacturing`
- Repository: `cli`
- Workflow file: `npm-publish.yml`
- Environment: leave empty

Create a repository variable named `NUGET_USER` with the nuget.org profile or
organization name that owns the policy (for example `CriticalManufacturing`).
The policy applies to every package owned by that account, not only
`CriticalManufacturing.CLI.Core`. The job exchanges the GitHub OIDC token for a
one-hour NuGet API key immediately before `dotnet nuget push`. After the first
successful tokenless release, revoke the old `NUGET_API_KEY` on nuget.org and
delete the GitHub secret.

Both trusted publisher configurations must match the workflow filename exactly
(`npm-publish.yml`) and leave the environment empty. If the workflow file is
renamed or an environment is added, update both registries first.

## Stable Releases

1. Create a release branch from the latest `development`. Compute the stable target using the latest version on `main` as the baseline. On the release branch, run `npm run bump:feature`, `npm run bump:breaking`, or `npm run bump:patch` as appropriate to update the version and generate the changelog.
2. Open `Release Major.Minor.Patch` from the release branch to `main`. Wait for approval and the required checks, including MES 10, 11, and 12 scaffolding. Select **Create a merge commit** to preserve the commits from `development`.
3. After the release PR merges, open a direct `main` → `development` PR titled `chore: release Major.Minor.Patch` if `main` has release commits missing from `development`. Check ancestry with `git merge-base --is-ancestor origin/main origin/development` after fetching both branches. A zero-file diff is expected when only commit history needs to be synchronized. Use a merge commit titled `chore: release Major.Minor.Patch` and verify ancestry again after merging. The current `development` rules require linear history and permit only rebase merges. The back-merge needs an approved exception for a merge commit. If an exception is unavailable, leave the PR open and retain the existing branch rules.
4. After the back-merge, publish the stable release from `main` to npm as `@latest` using the process below. Preparing an approved draft is separate from publishing it.

## Unstable Releases

1. Branch from the latest `development`. Use `npm run bump:pre` to create the next patch prerelease from a stable version or advance an existing numeric prerelease. Use `npm run bump:pre:feature` or `npm run bump:pre:breaking` when the requested prerelease changes the minor or major version.
2. Open the bump PR to `development`. Use **Rebase and merge** under the current branch rules.
3. After merging, follow the process below to publish from `development` to npm as `@next`.

## Publishing to NPM from GitHub

Open [GitHub Releases](https://github.com/criticalmanufacturing/cli/releases) and select **Draft a new release**. Pin the draft to the validated commit with matching CLI, Core, and npm package versions. Generate and review the release notes. Confirm before saving a draft and obtain separate confirmation before publishing. The publishing workflow starts when the GitHub release is published.

### For Unstable Releases (`@next`)
- Branch: `development`
- Tag: Use the bumped version (e.g., `5.5.0-1`)
- Release title: Use the version (e.g., `5.5.0-1`)
- Check **Set as a pre-release**
- Click **Publish release**
- This triggers the [npm-publish GitHub Action](https://github.com/criticalmanufacturing/cli/actions/workflows/npm-publish.yml) to publish to the `@next` tag.

### For Stable Releases (`@latest`)
- Branch: `main`
- Tag: Use the bumped version (e.g., `5.5.0`)
- Release title: Use the version (e.g., `5.5.0`)
- Check **Set as the latest release**
- Click **Publish release**
- This triggers the [npm-publish GitHub Action](https://github.com/criticalmanufacturing/cli/actions/workflows/npm-publish.yml) to publish to the `@latest` tag.
