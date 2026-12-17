# repositories.json

This document is all you need to know about what's required in your **repositories.json** file.

## Settings

### CIRepository

Path that points to a folder that contain packages that are treat as Continuous Integration packages.

### Repositories

Array of paths that point to folders that contain package that are treat as official (i.e. upstream dependencies or already releases packages).

Both settings accept local directories, including file shares mounted on Linux. For a lookup by package ID and version, the CLI can read a package named `<packageId>.<version>.zip` or `<packageId>.<version>.tgz` directly from the directory.

When publishing packages to an NPM feed, CLI v6 uses streaming uploads by default to reduce memory usage. Set the environment variable `cmf_cli_feature__use_streaming_publish` to `false` or `0` to disable streaming publishing.

## Example

Follows an example of `repositories.json` file.

```json
{
    "CIRepository": "\\\\fileshare\\my-continuous-integration\\packages\\repository",
    "Repositories": [
        "\\\\fileshare\\my-official\\packages\\repository",
        "\\\\fileshare\\my-released\\packages\\repository"
    ]
}
```
