# Single-file distribution

Single-file executables are an additional, opt-in way to install the CLI.
They do not replace or change the normal npm installation, its ZIP downloads,
or its mirrors.

## Install

On the [GitHub Releases page](https://github.com/criticalmanufacturing/cli/releases),
choose the release version and download the asset for your operating system:

| Operating system | Architecture | Asset |
| --- | --- | --- |
| Windows | x64 | `cmf-cli.singlefile.win-x64.exe` |
| Linux | x64 | `cmf-cli.singlefile.linux-x64` |

Rename the downloaded file to `cmf.exe` on Windows or `cmf` on Linux,
then place it in a directory on your `PATH`. On Linux, first make it
executable with `chmod +x cmf`. Verify installation with `cmf --version`.
Keep it separate from an npm-managed installation; the first `cmf` on `PATH`
is the one that runs. To upgrade, replace this executable with the asset from
the desired release. To uninstall, remove it from your chosen directory.

These are self-contained .NET executables, not Native AOT binaries or a setup
command. No separate .NET runtime, Node.js, or npm is needed just to launch the
CLI. The operating system must still meet the
[.NET prerequisites](https://learn.microsoft.com/dotnet/core/install/).

The bundle extracts its contents, including templates and Roslyn BuildHost,
to .NET's per-user bundle cache before execution. This is full-bundle extraction,
so disk usage exceeds the download size. It requires a writable extraction
directory; `DOTNET_BUNDLE_EXTRACT_BASE_DIR` can select a private directory.
This compatibility mode favors existing resource/plugin paths over minimal
extraction or startup time.

Command-specific tools are still required: business validation/building needs a
compatible external .NET SDK, and commands invoking npm, git, or other tools
still need those tools installed. The executable does not install dependencies.

## Build and verify

From the repository root, on Linux x64:

```sh
npm run build:prod:singlefile:linux
python3 scripts/tests/single-file.py dist/single-file/linux-x64/cmf --validate-business
```

The corresponding `:win` and `:osx` scripts publish for Windows and macOS.
Build scripts cover all existing target platforms, but release assets are only
published for Windows x64 and Linux x64, matching the existing release workflow.
There is no macOS release asset.
Outputs are isolated under `dist/single-file/<rid>`, not the normal ZIP or npm
output directories. Individual scripts do not clean existing output; use an
empty output directory to verify that the publish produces exactly one file.
`npm run build:prod:singlefile` runs the existing clean step before all three builds.

The single-file workflow uses a single Ubuntu runner for relevant pull requests.
It cross-compiles Windows and builds Linux, checking that each publish contains
only one executable. Linux is relocated to a disposable installation to check
version/help, initialize a project, and generate business code with .NET/npm/git
hidden from `PATH`. It also checks that business validation fails without an SDK
and detects three injected errors with an SDK. Windows runtime behavior is not
tested; there are no Windows or macOS runners.
Only the disposable project's SDK pin is adjusted to the installed test SDK.
The smoke script creates and deletes only its own temporary directory.

For releases, the same workflow attaches the extra executables, downloads them
from the release, compares both byte-for-byte, and reruns the Linux smoke checks.
This runs independently of the unchanged npm/NuGet publication and ZIP checks.
