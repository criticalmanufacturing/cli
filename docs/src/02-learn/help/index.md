# Help

## Contextual Help

The @criticalmanufacturing/cli provides help in the context of each command. To access it, use the `-h` or `--help` switch.

Follows a set of examples, to understand its usage:

* To see all commands available on the CLI, use:

    ``` powershell
    cmf -h
    ```

    or

    ``` powershell
    cmf --help
    ```

* To see a specific command help, write the command and then add the help switch:

    ``` powershell
    # e.g for the project "init" command use:
    cmf init -h

    # e.g to list available package types use:
    cmf new --help

    # e.g. to get the details for "new business" command use:
    cmf new business --help
    ```

## Debug-Level Messages

Expected command errors (`CliException`), such as missing tenant information, normally show only the error message; use debug logging to see their stack traces. Unexpected exceptions always show full details, including stack traces and inner exceptions, regardless of the log level. Failures still return nonzero exit codes; existing telemetry handling remains in place.

Controlled errors also include missing non-interactive login arguments, invalid credential configuration or portal tokens, credential-file access failures, duplicate package dependencies, missing workspace files, unsupported MES dependency versions, and SMB file operation failures. These retain their existing exit codes. Programming errors and cancellation are not converted into controlled credential errors.

To enable debug-level logs on the console when running `cmf` commands, use the  `-l Debug` option before any other  parameters.

Per example, to active debug messages for the `cmf build` command, use:

```powershell
cmf -l Debug build
```

## Version Check

The CLI checks for a newer version at startup. This can be skipped via an environment variable:

`cmf_cli_skip_version_check` - skip the version check at startup. Useful in CI/CD pipelines to avoid network calls. Set to `true` to skip, do not set or set to `false` to keep the default behavior.

## NPM Registry Request Timeout

Package metadata lookups, archive downloads, package searches, and plugin searches have a 30-second timeout per request by default. Set `CMF_PACKAGE_DOWNLOAD_TIMEOUT_SECONDS` to a whole number of seconds from 1 to 900 to change this limit.

Package restoration and downloads from NPM-compatible registries (including the Customer Portal) automatically retry timeouts, connection failures, HTTP 408/429 responses, and HTTP 5xx responses. There are at most three attempts. For retryable HTTP responses, a valid `Retry-After` header (seconds or HTTP date) sets the delay, capped at 60 seconds per retry to keep the total wait bounded. Missing, invalid, or expired headers fall back to waits of 1 and 2 seconds before retrying. Each request gets a fresh timeout, so the total operation can exceed the configured per-request limit. Warnings identify the package, retry attempt, and actual delay. Partial archive downloads restart from the beginning instead of resuming. Other HTTP errors, missing package versions, invalid metadata, and local file errors are not retried. Uploads and package/plugin searches are unchanged.
