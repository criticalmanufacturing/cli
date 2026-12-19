# upgrade

Use `cmf upgrade --to` to prepare a customization repository for a target MES release. For the existing directory-based command, see [upgrade base](upgrade_base.md).

## Upgrade a project

Run `cmf upgrade --to` from the project root or a subdirectory. For example, to target MES 12.0.1, run

```sh
cmf upgrade --to 12.0.1
```

The command uses the nearest `.project-config.json` and applies changes to its source tree. It does not install a package, start a local stack or upgrade a database.

### Before running

- Use a clean working tree in a trusted repository. The command can run MSBuild, Angular schematics and workflow migration tools.
- Check the target release's migration guide. This CLI includes profiles for MES 10, 11 and 12. Every major from the source through the target must have a profile. The CLI rejects downgrades. A matching profile does not guarantee that every package is published for a specific patch or prerelease.
- Install the target .NET SDK for projects with .NET dependencies. For Angular and IoT projects, use a compatible Node.js and npm. Configure the project's feeds before running the command. Use `cmf login sync` if you need to refresh repository access.
- Allow enough temporary disk space for a copy of the project and any restored dependencies.

### What changes

The CLI reads the current MES version from the project configuration and stages files in a temporary directory. It skips nested projects, linked directories, build outputs, dependency caches and local environment folders.

- The project configuration and MES package references are updated independently of the customization package version. Template updates cover selected settings such as the SDK, target frameworks and generated Dev Container image. Review custom templates and project-specific overrides separately.
- The CLI restores affected .NET projects, checks shared package versions and validates existing NuGet lockfiles. Independently versioned utilities and generated SDKs require a compatibility check.
- A single target framework that still matches an older MES profile is listed as `TARGET_FRAMEWORK` for review, including on repeat runs. Check compatibility before continuing. Resolve duplicate configuration keys that differ only in casing before upgrading.
- IoT dependencies from the CLI templates follow the target MES release when pinned to the exact source version or its release tag. The CLI preserves ranges, local links and custom packages. Other exact versions, including prerelease builds, are preserved and reported for manual review.
- For IoT projects with an existing npm lockfile, the CLI refreshes the install root, including shared npm workspaces, and checks the locked versions of managed dependencies. It leaves projects without a lockfile unlocked.
- For Angular applications in HTML and Presentation packages, the CLI runs applicable Angular and Critical Manufacturing migrations and refreshes existing npm lockfiles. Review legacy Angular Help projects separately.
- The About text keeps the project label and build number. Only the MES suffix in the generated `$(Build.BuildNumber) - <MES version>` format is updated.
- For controller workflows in JSON master data, the CLI uses the Product migration tool. Use `--manifest <path>` to supply a workflow migration manifest. Review standalone workflows manually. If controller tasks lack metadata or require unsupported scripts, use the controller wizard to address them before retrying.

The CLI checks the staged changes before copying them back. It rejects deletions, generated links and changes to protected files such as `.npmrc`, `NuGet.Config` and `compose.local.yaml`. The project configuration is copied last.

### After running

A failed migration or dependency check stops the command before it copies staged changes back. If copying fails, the CLI attempts to restore the previous files. If recovery is incomplete, it reports the backup location.

Review the diff, build the project and run its tests. Repeating the same target checks the current baseline and skips version migrations. It cannot certify that previously skipped manual steps were completed.

## Automation

From the project root, choose a new report file for each invocation. Its parent directory must exist outside the project. Avoid symbolic links and junctions in both paths.

```sh
cmf upgrade --to 12.0.1 --report ../upgrade-result.json
```

Use a clean checkout and keep each report with the job that produced it. The field `published` means the CLI finished applying the result to the local working tree, including a run with no changes. It never indicates a commit, package publication or deployment.

The optional UTF-8 JSON report describes this invocation. Read the exit code and the report together. A nonzero exit always stops automation. If a requested report is missing, invalid or from an unsupported schema version, stop and inspect the CLI diagnostics. Invalid arguments, project discovery failures and an unusable report destination can prevent a report from being created. Existing reports are never replaced.

| Status | Published | Exit | Next action |
| --- | --- | --- | --- |
| `completed` | `true` | Zero | Run the project build and tests. An empty `changedFiles` means the invocation made no edits. |
| `needs_review` | `true` | Zero | Changes were applied. Check the listed items before accepting the migration. |
| `needs_review` | `false` | Nonzero | A controller migration was incomplete. Resolve the listed items and retry from the original baseline. |
| `failed` | `false` | Nonzero | Inspect the failing stage. If it is `recovery_required`, follow the CLI's backup instructions before retrying. |

### Example of an incomplete controller migration

```json
{
  "schemaVersion": 1,
  "source": "10.2.16",
  "target": "12.0.1",
  "status": "needs_review",
  "published": false,
  "stage": "iot",
  "changedFiles": [],
  "reviewItems": [
    {
      "code": "IOT_MISSING_TASK_METADATA",
      "path": "Data/MasterData/Controller.json",
      "subject": "exampleTask"
    }
  ]
}
```

Paths use forward slashes and are relative to the project root. `source` can be null when the project configuration could not be read. A review item can point to a directory if the tool could not attribute a diagnostic to one file. Its `subject` can be null. The report excludes raw logs, command output and configuration values other than the MES versions.

- `LEGACY_HELP`, `INDEPENDENT_DEPENDENCY`, `TARGET_FRAMEWORK` and `IOT_STANDALONE` identify items for manual verification.
- `ANGULAR_BUILDER` flags legacy browser or ng-packagr builders on Angular 22 and later. Verify secondary entry point settings against the installed ng-packagr schema and review TypeScript deprecations. The CLI omits the generated CSS loader when a migration adds it to the Webpack browser builder. Existing loader settings are preserved.
- `IOT_MISSING_TASK_METADATA`, `IOT_UNSUPPORTED_SCRIPT` and `IOT_BUNDLED_TASKS` block publication.
- `NPM_LOCK_MISMATCH` blocks publication when a managed IoT dependency has a stale or missing lock entry. Check the indicated package and workspace lockfile, then retry with a new report path.

### Verify the result

1. Require schema version 1, the requested target and one of the combinations in the table. Stop on any other result. Use review codes and relative paths to route work instead of matching console output.
2. Check the diff against the target release's migration guide. Resolve any review items, including application-specific code and generated SDKs. Retain the first report so a repeat run cannot hide outstanding work.
3. Build the customization and run its tests. Re-run the command with the same target and a new report path to check for unexpected edits. Investigate any remaining changes before packaging or deploying separately.

The CLI writes the report at the end of the protected copy operation. A write failure triggers the same rollback as a project copy failure. An interrupted process can still leave an incomplete operation. Validate the working tree before retrying.
