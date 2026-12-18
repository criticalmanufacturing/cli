const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const semver = require('semver');

const increment = process.argv[2];
const repoRoot = path.resolve(__dirname, '../..');
const projectFiles = ['cmf-cli/cmf.csproj', 'core/core.csproj'];
const versionPattern = /(<Version>)(\s*)([^<\s]+)(\s*)(<\/Version>)/g;

const updates = projectFiles.map(file => {
    const filePath = path.join(repoRoot, file);
    const original = fs.readFileSync(filePath, 'utf8');
    const versions = [...original.matchAll(versionPattern)];
    if (versions.length !== 1) {
        throw new Error(`Expected one <Version> element in ${file}`);
    }

    const [element, openingTag, leadingWhitespace, currentVersion, trailingWhitespace, closingTag] = versions[0];
    const nextVersion = semver.inc(currentVersion, increment);
    if (nextVersion === null) {
        throw new Error(`Cannot apply '${increment}' to version '${currentVersion}' in ${file}`);
    }

    const nextElement = openingTag + leadingWhitespace + nextVersion + trailingWhitespace + closingTag;
    return { filePath, original, updated: original.replace(element, nextElement) };
});

const written = [];
try {
    for (const update of updates) {
        written.push(update);
        fs.writeFileSync(update.filePath, update.updated);
    }
    execFileSync('git', ['add', '--', ...projectFiles], { cwd: repoRoot, stdio: 'inherit' });
} catch (error) {
    for (const update of written.reverse()) {
        try {
            fs.writeFileSync(update.filePath, update.original);
        } catch (restoreError) {
            console.error(`Could not restore ${update.filePath}: ${restoreError.message}`);
        }
    }
    throw error;
}
