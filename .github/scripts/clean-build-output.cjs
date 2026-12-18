const fs = require('node:fs');
const path = require('node:path');

const repoRoot = path.resolve(__dirname, '../..');
const removeOptions = { recursive: true, force: true, maxRetries: 3 };

for (const output of ['dist', 'npm/dist']) {
    const directory = path.join(repoRoot, output);
    // Unix shells expanded the old cleanup patterns to visible children first.
    const children = process.platform !== 'win32' && fs.lstatSync(directory, { throwIfNoEntry: false })?.isDirectory()
        ? fs.readdirSync(directory).filter(name => !name.startsWith('.'))
        : [];

    if (children.length === 0) {
        fs.rmSync(directory, removeOptions);
    }

    for (const child of children) {
        fs.rmSync(path.join(directory, child), removeOptions);
    }
}
