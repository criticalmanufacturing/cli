---
hide:
  - navigation
---

# CLI Installation

This tutorial guides you through installing `@criticalmanufacturing/cli`, including prerequisites, installation steps, and validation.

For an alternative installation without npm, see the optional
[single-file release executables](../03-explore/guides/single-file-distribution.md).
The npm installation below remains unchanged.

## 1. Prerequisites

### Node.js and NPM

Before you begin, ensure you have the following software installed:

* Node.js;
* NPM command line interface.

#### Node.js Version Compatibility

CM CLI 6 requires **Node.js 18 or later**. The npm package declares this minimum
in `engines.node`, and the installer reports an error on older versions before
modifying the installed CLI. Specific scaffolding commands also require
compatibility with your target CM MES version:

| CM MES Version | Required Node.js Version | Required NPM Version |
|---|---|---|
| v8.x or v9.x | v12.x (Erbium) | v6.x |
| v10.x | v18.x (Hydrogen) | v9.x |
| v11.x or later | v20.x (Iron) or later | v10.x or later |

For MES v8/v9, use **CM CLI 5.8.0 or earlier** with Node.js 12 and npm 6.
CM CLI 6 supports MES v10 and later.

#### Installing Node.js and NPM

!!! tip "Use NVM"

    **Use a Node version manager like [nvm](https://github.com/nvm-sh/nvm) to install Node.js and NPM.**

    Avoid the usage of Node installer, since it usually installs npm in
    a directory with local permissions, which may cause permissions
    errors when you run npm packages globally.

To perform the checks or install Node.js and NPM dependencies:

1. Adapt the following PowerShell script;
2. Run it on a command line with administration privileges.

    ```PowerShell
    #SET TARGET MES MAJOR VERSION (8, 9, 10 or 11)
    $mesMajorVersion = 11

    #Map MES to node version
    $nodeMajorVerion = switch ($mesMajorVersion)
    {
        8  { "12" }
        9  { "12" }
        10 { "18" }
        11 { "20" }
    }

    # To check installed versions of Node.js and NPM use:
    nvm list

    # If not found, install them
    nvm install $nodeMajorVerion 

    #Determine the installed version
    $newNodeVersion = nvm list 
    $newNodeVersion = $newNodeVersion | where-object { $_ -Match "\s$nodeMajorVersion\." } | Select-Object -First 1
    $newNodeVersion = ($newNodeVersion | Select-String -Pattern "\d+\.\d+\.\d+").Matches.Value

    # Set appropriate node version as active
    nvm use $newNodeVersion

    # Check the active node.js version
    node -v

    # Check the active NPM version
    npm -v
    ```

### IoT Driver Dependencies (Optional)

The development of IoT drivers on Critical Manufacturing MES has a dependency for the [node-gyp][Node-Gyp] NPM package. As so, if your project requires the development of custom driver, ensure that your dev/build environment has its dependencies previously installed (check its [GitHub Page][Node-Gyp] for details).

## 2. Install CLI

!!! warning "NPM `allow-scripts` requirement"

    Recent NPM versions may block install-time scripts by default as a
    security measure. Since `@criticalmanufacturing/cli` relies on install
    scripts, the installation can fail or complete incompletely unless the
    package is explicitly allowed to run them. The first command below
    allows the package's install scripts before installing.

 1. Open a command line with administration privileges.
 2. Execute the commands:

    ```PowerShell
    npm config set allow-scripts=@criticalmanufacturing/cli --location=user
    npm install -g @criticalmanufacturing/cli
    ```

Upgrades replace the CLI binaries and bundled templates, removing files left over
from previous versions. The installer prepares and validates the new files before
replacing the existing installation. Project files are unaffected.

## 3. Validate

1. Open a command prompt.
2. Run the following command to verify the installation:

    ```PowerShell
    cmf -v
    ```

Both `cmf -v` and `cmf --version` print the installed version of `@criticalmanufacturing/cli`.

## Recover an interrupted upgrade

If an upgrade is interrupted or its backup cannot be removed, the installer may
leave a `.cmf-cli-*` directory beside `cmf-cli` under `node_modules/.bin`.
Warnings and restoration errors report the specific directory. For a global
installation, use `npm root -g` to locate `node_modules` for the active Node.js
version.

Retry the installation after resolving the original error. If `cmf` is missing,
and no installer is running, you can restore the old version by moving the
`previous` directory from the reported staging directory to its sibling
`node_modules/.bin/cmf-cli` location. Preserve an existing `cmf-cli` directory separately first;
do not merge the two trees. The `next` directory may contain an incomplete copy.

Installation and uninstallation preserve orphaned staging directories because
they may contain the only recovery copy or belong to another running installer.
After verifying `cmf --version` and initialization in a new empty project, remove
only the specific staging directories you have inspected and no longer need.
Existing generated project files are not repaired by reinstalling the CLI.

[Node-Gyp]: https://github.com/nodejs/node-gyp
