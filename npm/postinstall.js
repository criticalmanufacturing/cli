#!/usr/bin/env node

"use strict";

const path = require('path'),
    { mkdirp } = require('mkdirp'),
    fs = require('fs'),
    axios = require('axios'),
    HttpsProxyAgentModule = require('https-proxy-agent'),
    HttpProxyAgentModule = require('http-proxy-agent'),
    proxyFromEnv = require('proxy-from-env'),
    AdmZip = require("adm-zip"),
    tmp = require('tmp'),
    dbg = require('debug'),
    { parsePackageJson, PLATFORM_MAPPING, ARCH_MAPPING } = require('./utils');

const HttpsProxyAgent = HttpsProxyAgentModule.HttpsProxyAgent || HttpsProxyAgentModule;
const HttpProxyAgent = HttpProxyAgentModule.HttpProxyAgent || HttpProxyAgentModule;

const debug = dbg("cmf:debug");
const error = dbg("cmf:debug:error");
const cleanupOptions = { recursive: true, force: true, maxRetries: 3 };

async function getInstallationPath() {
    debug("Getting installation path...");
    debug("Targeting node_modules/.bin/cmf-cli. Making sure parent path exists...");
    // __dirname is always <node_modules>/@criticalmanufacturing/cli, so two
    // levels up is always the node_modules/ dir that owns .bin/ — whether this
    // is a local install (with or without shrinkwrap) or a global install.
    const binDirectory = path.join(path.resolve(__dirname, '..', '..'), ".bin");
    await mkdirp(binDirectory);
    debug(`Install path exists!`);
    return path.join(binDirectory, "cmf-cli");
}

/**
 * Downloads and extracts a zip file from the given URL to the destination path
 * @param {string} pkgUrl - The URL to download from
 * @param {string} dest - The destination path to extract to
 * @returns {Promise<void>}
 */
async function downloadAndExtract(pkgUrl, dest) {
    console.info(`Fetching release archive from ${pkgUrl}`);
    
    // support for http/s proxies through env vars
    const proxy = proxyFromEnv.getProxyForUrl(pkgUrl);
    let httpAgent, httpsAgent;
    if (proxy) {
        httpAgent = new HttpProxyAgent(proxy);
        httpsAgent = new HttpsProxyAgent(proxy);
    }

    // make req (override axios automatic proxy since it is not working properly)
    const response = await axios({
        url: pkgUrl,
        method: 'GET',
        proxy: false,
        httpAgent: httpAgent,
        httpsAgent: httpsAgent,
        responseType: 'arraybuffer',
    });
    
    const zip = tmp.tmpNameSync();
    debug(`Writing temporary zip file to ${zip}`);
    fs.writeFileSync(zip, response.data);
    debug(`Extracting zip file ${zip} to ${dest}`);
    (new AdmZip(zip)).extractAllTo(dest);
    fs.rmSync(zip, cleanupOptions);
}

/**
 * Reads the configuration from application's package.json,
 * validates properties, copied the binary from the package and stores at
 * ./bin in the package's root. NPM already has support to install binary files
 * specific locations when invoked with "npm install -g"
 *
 *  See: https://docs.npmjs.com/files/package.json#bin
 */
var INVALID_INPUT = "Invalid inputs";
async function install(callback) {
    if (Number(process.versions.node.split(".")[0]) < 18) {
        return callback(new Error("CM CLI 6 requires Node.js 18 or later. For MES 8/9, use CM CLI 5.8.0 or earlier with Node.js 12."));
    }
    var opts = parsePackageJson(__dirname);
    if (!opts) return callback(INVALID_INPUT);
    console.info(`Copying the relevant binary for your platform ${process.platform}`);
    const src = path.join(__dirname, "dist", `${PLATFORM_MAPPING[process.platform]}-${ARCH_MAPPING[process.arch]}`);
    const sourceBinaryPath = path.join(src, opts.binName);

    // If dist exists but does not contain the expected binary for this platform,
    // fetch the release archive and hydrate the platform folder.
    if (!fs.existsSync(sourceBinaryPath)) {
        // download respective release zip from github or fallback repositories
        const primaryUrl = opts.binUrl.replace("{{version}}", opts.version).replace("{{platform}}", PLATFORM_MAPPING[process.platform]).replace("{{arch}}", ARCH_MAPPING[process.arch]);
        const versionedFallbackName = `cmf-cli.${PLATFORM_MAPPING[process.platform]}-${ARCH_MAPPING[process.arch]}-${opts.version}.zip`;
        const legacyFallbackName = `cmf-cli.${PLATFORM_MAPPING[process.platform]}-${ARCH_MAPPING[process.arch]}.zip`;
        
        // Fallback URLs for alternative repositories
        const fallbackUrls = [
            `https://criticalmanufacturing.io/repository/tools/${versionedFallbackName}`,
            `https://criticalmanufacturing.io/repository/tools/${legacyFallbackName}`,
            `https://repository.criticalmanufacturing.com.cn/repository/tools/${versionedFallbackName}`,
            `https://repository.criticalmanufacturing.com.cn/repository/tools/${legacyFallbackName}`
        ];
        
        // Try downloading from primary URL and fallbacks
        const allUrls = [primaryUrl, ...fallbackUrls];
        let downloadSucceeded = false;
        
        for (const pkgUrl of allUrls) {
            try {
                await downloadAndExtract(pkgUrl, src);
                console.info(`Package downloaded successfully from ${pkgUrl}`);
                downloadSucceeded = true;
                break;
            } catch (e) {
                error(`Failed to download from ${pkgUrl}: ${e.message}`);
            }
        }
        
        if (!downloadSucceeded) {
            callback(`Could not install version ${opts.version} on your platform ${process.platform}/${process.arch} from any repository.`);
            return;
        }
    }

    const installPath = await getInstallationPath();
    try {
        replaceInstallation(src, installPath, opts.binName);
    } catch (err) {
        return callback(err);
    }
    return callback(null);
}

function replaceDirectoryContents(src, dest) {
    for (const entry of fs.readdirSync(dest)) {
        fs.rmSync(path.join(dest, entry), { recursive: true, force: true });
    }
    fs.cpSync(src, dest, { recursive: true, verbatimSymlinks: true });
}

function replaceInstallation(src, installPath, binName) {
    // Stage a complete package before touching the installed version. Merging
    // directories leaves deleted/renamed templates behind after an upgrade.
    const stagingPath = fs.mkdtempSync(path.join(path.dirname(installPath), ".cmf-cli-"));
    const nextPath = path.join(stagingPath, "next");
    const previousPath = path.join(stagingPath, "previous");
    let preserveBackup = false;
    try {
        fs.cpSync(src, nextPath, { recursive: true });
        const binaryPath = path.join(nextPath, binName);
        if (!fs.existsSync(binaryPath)) {
            throw new Error('Downloaded binary does not contain the binary specified in configuration - ' + binName);
        }
        if (process.platform !== "win32") {
            fs.chmodSync(binaryPath, fs.statSync(binaryPath).mode | 0o111);
        }

        let hasPrevious = true;
        let placeInstallation = fs.renameSync;
        try {
            fs.renameSync(installPath, previousPath);
        } catch (err) {
            if (err.code === 'ENOENT') {
                hasPrevious = false;
            } else if (err.code === 'EXDEV' && fs.lstatSync(installPath).isDirectory()) {
                // OverlayFS can reject renaming a directory from a lower image layer.
                // Back it up before replacing the contents in place.
                fs.cpSync(installPath, previousPath, { recursive: true, verbatimSymlinks: true });
                placeInstallation = replaceDirectoryContents;
            } else {
                throw err;
            }
        }
        try {
            placeInstallation(nextPath, installPath);
        } catch (err) {
            if (hasPrevious) {
                try {
                    placeInstallation(previousPath, installPath);
                } catch (restoreError) {
                    preserveBackup = true;
                    err.message += ` Previous installation preserved at ${previousPath}: ${restoreError.message}`;
                }
            }
            throw err;
        }
    } finally {
        if (!preserveBackup) {
            try {
                fs.rmSync(stagingPath, cleanupOptions);
            } catch (cleanupError) {
                console.warn(`Could not remove installer staging directory ${stagingPath}: ${cleanupError.message}`);
            }
        }
    }
}

async function uninstall(callback) {
    try {
        const installPath = await getInstallationPath();
        debug("Deleting binaries from " + installPath);
        fs.rmSync(installPath, cleanupOptions);
    } catch (ex) {
        console.log(ex);
        return callback(ex);
    }
    console.info("Uninstalled cli successfully");
    return callback(null);
}

// Parse command line arguments and call the right method
var actions = {
    "install": install,
    "uninstall": uninstall
};

function runCommand(argv, exit) {
    if (!argv || argv.length <= 2) return;

    const cmd = argv[2];
    if (!Object.prototype.hasOwnProperty.call(actions, cmd)) {
        console.log("Invalid command. `install` and `uninstall` are the only supported commands");
        return exit(1);
    }

    return actions[cmd](function (err) {
        if (err) {
            console.error(err);
            return exit(1);
        }
        return exit(0);
    });
}

module.exports = { install, uninstall, runCommand };

if (require.main === module) {
    runCommand(process.argv, process.exit);
}
