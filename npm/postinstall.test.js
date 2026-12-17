"use strict";

const path = require('path');
const fs = require('fs');
const axios = require('axios');
const AdmZip = require('adm-zip');
const tmp = require('tmp');
const proxyFromEnv = require('proxy-from-env');
const { install, uninstall, runCommand } = require('./postinstall');

jest.mock('axios');
jest.mock('adm-zip');
jest.mock('tmp');
jest.mock('mkdirp');
jest.mock('proxy-from-env');
jest.mock('http-proxy-agent');
jest.mock('https-proxy-agent');
jest.mock('fs');

describe('postinstall', () => {
    const platform = Object.getOwnPropertyDescriptor(process, 'platform');
    const arch = Object.getOwnPropertyDescriptor(process, 'arch');
    const extractAllTo = jest.fn();
    const callback = jest.fn();
    const archive = Buffer.from('archive');
    const cleanupOptions = { recursive: true, force: true, maxRetries: 3 };
    const urls = [
        'https://github.com/criticalmanufacturing/cli/releases/download/5.7.0/cmf-cli.linux-x64.zip',
        'https://criticalmanufacturing.io/repository/tools/cmf-cli.linux-x64-5.7.0.zip',
        'https://criticalmanufacturing.io/repository/tools/cmf-cli.linux-x64.zip',
        'https://repository.criticalmanufacturing.com.cn/repository/tools/cmf-cli.linux-x64-5.7.0.zip',
        'https://repository.criticalmanufacturing.com.cn/repository/tools/cmf-cli.linux-x64.zip'
    ];

    beforeEach(() => {
        jest.resetAllMocks();
        jest.spyOn(console, 'info').mockImplementation(() => {});
        Object.defineProperty(process, 'platform', { value: 'linux' });
        Object.defineProperty(process, 'arch', { value: 'x64' });
        fs.readFileSync.mockReturnValue(JSON.stringify({
            version: '5.7.0',
            goBinary: {
                name: 'cmf',
                path: './bin',
                url: 'https://github.com/criticalmanufacturing/cli/releases/download/{{version}}/cmf-cli.{{platform}}-{{arch}}.zip'
            }
        }));
        // Only the package manifest and the staged binary exist before promotion.
        fs.existsSync.mockImplementation(file => file.endsWith('package.json') || file.startsWith(path.normalize('/stage')));
        fs.mkdtempSync.mockReturnValue('/stage');
        fs.statSync.mockReturnValue({ mode: 0o644 });
        tmp.tmpNameSync.mockReturnValue('/tmp/archive.zip');
        AdmZip.mockImplementation(() => ({ extractAllTo }));
        axios.mockResolvedValue({ data: archive });
    });

    afterEach(() => {
        jest.restoreAllMocks();
        Object.defineProperty(process, 'platform', platform);
        Object.defineProperty(process, 'arch', arch);
    });

    test.each([0, 1, 2, 3, 4])('stops at the first successful archive after %i failures', async failures => {
        for (let i = 0; i < failures; i++) {
            axios.mockRejectedValueOnce(new Error('Unavailable'));
        }
        await install(callback);

        expect(axios.mock.calls.map(([request]) => request.url)).toEqual(urls.slice(0, failures + 1));
        expect(fs.writeFileSync).toHaveBeenCalledWith('/tmp/archive.zip', archive);
        expect(extractAllTo).toHaveBeenCalledWith(path.join(__dirname, 'dist', 'linux-x64'));
        expect(fs.rmSync).toHaveBeenCalledWith('/tmp/archive.zip', cleanupOptions);
        expect(callback).toHaveBeenCalledTimes(1);
        expect(callback).toHaveBeenCalledWith(null);
    });

    test.each([['win32', 'win'], ['linux', 'linux'], ['darwin', 'osx']])(
        'selects the release and executable for %s', async (os, rid) => {
            Object.defineProperty(process, 'platform', { value: os });
            await install(callback);

            expect(axios).toHaveBeenCalledWith(expect.objectContaining({
                url: urls[0].replace('linux', rid), method: 'GET', responseType: 'arraybuffer'
            }));
            expect(fs.existsSync).toHaveBeenCalledWith(path.join('/stage', 'next', os === 'win32' ? 'cmf.exe' : 'cmf'));
            expect(fs.chmodSync).toHaveBeenCalledTimes(os === 'win32' ? 0 : 1);
            expect(callback).toHaveBeenCalledWith(null);
        }
    );

    test('uses explicit proxy agents without axios proxy detection', async () => {
        proxyFromEnv.getProxyForUrl.mockReturnValue('http://proxy.example.com:8080');
        await install(callback);
        expect(axios).toHaveBeenCalledWith(expect.objectContaining({
            proxy: false, httpAgent: expect.anything(), httpsAgent: expect.anything()
        }));
        expect(callback).toHaveBeenCalledWith(null);
    });

    test('reports exhaustion without replacing the installed version', async () => {
        axios.mockRejectedValue(new Error('Network unavailable'));
        await install(callback);
        expect(axios.mock.calls.map(([request]) => request.url)).toEqual(urls);
        expect(callback).toHaveBeenCalledTimes(1);
        expect(callback).toHaveBeenCalledWith(expect.stringContaining('Could not install version 5.7.0'));
        expect(fs.renameSync).not.toHaveBeenCalled();
    });

    test('replaces contents in place when OverlayFS refuses a directory rename', async () => {
        fs.renameSync.mockImplementationOnce(() => {
            throw Object.assign(new Error('Cross-device link'), { code: 'EXDEV' });
        });
        fs.lstatSync.mockReturnValue({ isDirectory: () => true });
        fs.readdirSync.mockReturnValue(['obsolete.dll']);

        await install(callback);

        const destination = path.resolve(__dirname, '../..', '.bin', 'cmf-cli');
        expect(fs.cpSync).toHaveBeenCalledWith(destination, path.join('/stage', 'previous'),
            expect.objectContaining({ recursive: true }));
        expect(fs.rmSync).toHaveBeenCalledWith(path.join(destination, 'obsolete.dll'),
            expect.objectContaining({ recursive: true }));
        expect(fs.cpSync).toHaveBeenCalledWith(path.join('/stage', 'next'), destination,
            expect.objectContaining({ verbatimSymlinks: true }));
        expect(callback).toHaveBeenCalledWith(null);
    });

    test('rejects incomplete archives before moving the old installation', async () => {
        fs.existsSync.mockImplementation(file => file.endsWith('package.json'));
        await install(callback);
        expect(callback).toHaveBeenCalledWith(expect.objectContaining({
            message: expect.stringContaining('does not contain the binary')
        }));
        expect(fs.renameSync).not.toHaveBeenCalled();
        expect(fs.rmSync).toHaveBeenCalledWith('/stage', cleanupOptions);
    });

    test('preserves the backup when both activation and rollback fail', async () => {
        fs.renameSync.mockImplementationOnce(() => {})
            .mockImplementationOnce(() => { throw new Error('Activation failed'); })
            .mockImplementationOnce(() => { throw new Error('Restore failed'); });
        await install(callback);
        expect(callback).toHaveBeenCalledWith(expect.objectContaining({
            message: expect.stringMatching(/Activation failed.*previous.*Restore failed/)
        }));
        expect(fs.rmSync).not.toHaveBeenCalledWith('/stage', cleanupOptions);
    });

    test('dispatches the uninstall command and exits successfully', async () => {
        await runCommand(['node', 'postinstall.js', 'uninstall'], callback);
        expect(fs.rmSync).toHaveBeenCalledWith(path.resolve(__dirname, '../..', '.bin', 'cmf-cli'), cleanupOptions);
        expect(callback).toHaveBeenCalledTimes(1);
        expect(callback).toHaveBeenCalledWith(0);
    });

    test('reports install failure and exits with status one', async () => {
        const error = jest.spyOn(console, 'error').mockImplementation(() => {});
        axios.mockRejectedValue(new Error('Offline'));
        await runCommand(['node', 'postinstall.js', 'install'], callback);
        expect(error).toHaveBeenCalledWith(expect.stringContaining('Could not install version'));
        expect(callback).toHaveBeenCalledTimes(1);
        expect(callback).toHaveBeenCalledWith(1);
    });

    test.each(['upgrade', 'toString'])('rejects unsupported action %s', async action => {
        const message = jest.spyOn(console, 'log').mockImplementation(() => {});
        await runCommand(['node', 'postinstall.js', action], callback);
        expect(message).toHaveBeenCalledWith(expect.stringContaining('Invalid command'));
        expect(callback).toHaveBeenCalledWith(1);
        expect(fs.rmSync).not.toHaveBeenCalled();
    });

    test('does nothing without an action', async () => {
        await runCommand(['node', 'postinstall.js'], callback);
        expect(callback).not.toHaveBeenCalled();
        expect(fs.rmSync).not.toHaveBeenCalled();
    });


    test('rejects unsupported Node versions before accessing the filesystem', async () => {
        const original = Object.getOwnPropertyDescriptor(process.versions, 'node');
        try {
            Object.defineProperty(process.versions, 'node', { value: '16.20.2' });
            await install(callback);
            expect(callback).toHaveBeenCalledWith(expect.objectContaining({
                message: expect.stringContaining('requires Node.js 18')
            }));
            expect(fs.readFileSync).not.toHaveBeenCalled();
            expect(axios).not.toHaveBeenCalled();
        } finally {
            Object.defineProperty(process.versions, 'node', original);
        }
    });

    test('activates the staged binary when there is no previous version', async () => {
        fs.renameSync.mockImplementationOnce(() => {
            throw Object.assign(new Error('Missing destination'), { code: 'ENOENT' });
        });
        await install(callback);
        expect(fs.renameSync).toHaveBeenLastCalledWith(path.join('/stage', 'next'),
            path.resolve(__dirname, '../..', '.bin', 'cmf-cli'));
        expect(callback).toHaveBeenCalledWith(null);
    });

    test('does not replace an inaccessible destination', async () => {
        const denied = Object.assign(new Error('Permission denied'), { code: 'EACCES' });
        fs.renameSync.mockImplementationOnce(() => { throw denied; });
        await install(callback);
        expect(callback).toHaveBeenCalledWith(denied);
        expect(fs.renameSync).toHaveBeenCalledTimes(1);
        expect(fs.rmSync).toHaveBeenCalledWith('/stage', cleanupOptions);
    });

    test('warns without undoing a successful install if cleanup fails', async () => {
        const warning = jest.spyOn(console, 'warn').mockImplementation(() => {});
        fs.rmSync.mockImplementation(target => {
            if (target === '/stage') throw new Error('Locked');
        });
        await install(callback);
        expect(warning).toHaveBeenCalledWith(expect.stringContaining('/stage: Locked'));
        expect(callback).toHaveBeenCalledWith(null);
    });

    test('propagates uninstall errors to the command callback', async () => {
        jest.spyOn(console, 'log').mockImplementation(() => {});
        const locked = new Error('Binary is in use');
        fs.rmSync.mockImplementation(() => { throw locked; });
        const report = jest.spyOn(console, 'error').mockImplementation(() => {});
        await runCommand(['node', 'postinstall.js', 'uninstall'], callback);
        expect(report).toHaveBeenCalledWith(locked);
        expect(callback).toHaveBeenCalledTimes(1);
        expect(callback).toHaveBeenCalledWith(1);
        expect(console.info).not.toHaveBeenCalledWith('Uninstalled cli successfully');
    });

    test('uninstall removes only the CLI installation', async () => {
        await uninstall(callback);
        expect(fs.rmSync).toHaveBeenCalledTimes(1);
        expect(fs.rmSync).toHaveBeenCalledWith(path.resolve(__dirname, '../..', '.bin', 'cmf-cli'), cleanupOptions);
        expect(callback).toHaveBeenCalledWith(null);
    });
});
