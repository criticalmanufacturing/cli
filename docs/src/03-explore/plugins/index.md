# Plugins

The Critical Manufacturing cli is designed with a plugin system for extensibility. In the future, it will be possible to search for plugins straight from cli.

In the meanwhile, some plugins are already in development. Here follows a non-exhaustive plugin list:

- [Portal SDK](https://www.npmjs.com/package/@criticalmanufacturing/portal) - command line tools to interact with the Critical Manufacturing Customer Portal.

!!! warning "NPM `allow-scripts` requirement"

    Plugins are distributed as NPM packages, so the same
    [`allow-scripts` requirement](../../01-install/index.md#2-install-cli)
    that applies to installing the CLI also applies to them. Before
    installing a plugin, add it to the `allow-scripts` allowlist, e.g.:

    ```PowerShell
    npm config set allow-scripts=@criticalmanufacturing/portal --location=user
    ```

## Portal authentication

When invoking a plugin, `cmf` loads the current authentication using the shared
authentication service. If a portal credential is configured in
[`.cmf-auth.json`](../commands/login.md#cmf-auth-file), its token is
passed to the plugin through the `CM_PORTAL_TOKEN` process environment variable.
The standard authentication environment overrides also apply.

Plugins can read `CM_PORTAL_TOKEN` to access portal capabilities without a separate
login flow or a dependency on `portal-sdk`. The token is passed only in the child
process environment; it is not added to command-line arguments or CLI logs.

If no portal credential is configured, the plugin still runs with its inherited
environment. Plugins remain responsible for handling expired or invalid tokens,
so login commands can still run to renew credentials.
