# Release binary publication

## Additional single-file executables

The release workflow also calls `single-file.yml` to build Windows x64 and Linux
x64 executables on one Ubuntu runner, matching the existing release platforms.
Windows is cross-compiled; no Windows or macOS runners are used.
These are extra GitHub release assets named `cmf-cli.singlefile.win-x64.exe` and
`cmf-cli.singlefile.linux-x64`. They are not added to the npm package or its ZIP/mirror
manifest. Their independent jobs do not change the npm/NuGet publication gates.
The package.json build scripts still support Windows, Linux, and macOS; script
targets are intentionally broader than release targets. No macOS asset is published.

Each publish must contain exactly one executable. Linux is relocated and executed
before upload and again after downloading the released copy: version/help, project
initialization, business-code generation with external SDK/npm/git hidden from
`PATH`, and Roslyn business validation with an installed SDK. Windows is checked
for successful cross-compilation and single-file layout, not runtime behavior.
Both downloaded release assets must match the built assets byte-for-byte.
The build/Linux smoke job also runs on relevant PRs, without uploading artifacts.
There is no duplicate push build. The separate Ubuntu upload/verification job only
runs for releases; its intermediate Actions artifact is retained for one day.
Rerunning a failed publication job reuses an existing single-file asset only if
it matches the original build artifact; it never replaces a release asset.

## Existing npm distribution archives

The release workflow uploads the Windows and Linux ZIPs to GitHub and
`criticalmanufacturing.io`, then verifies anonymous downloads from GitHub,
`criticalmanufacturing.io`, and `repository.criticalmanufacturing.com.cn`.
GitHub and `criticalmanufacturing.io` downloads must match the original ZIP's
size and SHA-256 before npm or NuGet publication proceeds. These required checks
retry ten times, thirty seconds apart. China is temporarily checked once; a
missing, unreachable or mismatched download logs a warning and allows publication
to proceed.

## Upload setup

Use the existing repository credentials:

- `CRITICALMANUFACTURING_IO_USER`: Actions secret (or repository variable).
- `CRITICALMANUFACTURING_IO_TOKEN`: Actions secret used as the Basic authentication password.
- `CRITICALMANUFACTURING_IO_IP`: Actions secret containing the upload server IP.

The workflow uses `curl --user` with these credentials and the registry's multipart
upload API at `https://admin.criticalmanufacturing.io/api/1/workspaces/repository/repositories/tools/packages/single`.
The Portal token is the Basic authentication password; it is not a registry Bearer token.
Each ZIP is uploaded as its versioned filename, for example
`cmf-cli.win-x64-6.0.2-0.zip`, with storage version `latest`.
`curl --resolve` sends uploads directly to the configured IP while retaining the
HTTPS hostname and certificate validation. Public verification uses normal DNS.
HTTP errors or an unsuccessful per-file upload result fail the job. Uploads are
not automatically retried.

The China mirror uses its existing distribution process. Its warnings remain
visible in the Actions log while distribution is restored. If uploading or a
required verification fails, use **Re-run failed jobs** after correcting the problem.
This downloads and republishes the original GitHub ZIPs, then checks all three
sources. It does not rebuild binaries or replace GitHub release assets.

Release publication validates that the tag equals the package version, without
a `v` prefix. Run `node --test .github/scripts/release-artifacts.test.mjs` for
verification tests; no publishing credentials are needed.
