const { spawn } = require('child_process');
const path = require('path');
const { EventEmitter } = require('events');
const { parsePackageJson } = require('./utils');

jest.mock('child_process', () => ({ spawn: jest.fn() }));
jest.mock('./utils', () => ({ parsePackageJson: jest.fn() }));

describe('npm CLI launcher', () => {
    const originalArgv = process.argv;
    const originalExitCode = process.exitCode;
    let child;

    beforeEach(() => {
        jest.clearAllMocks();
        child = new EventEmitter();
        spawn.mockReturnValue(child);
    });

    afterEach(() => {
        process.argv = originalArgv;
        process.exitCode = originalExitCode;
    });

    it.each(['cmf', 'cmf.exe'])('finds %s in the owning node_modules and forwards arguments verbatim', binName => {
        const args = ['build', 'directory with spaces', '--', '', 'literal&argument'];
        process.argv = ['node', 'run.js', ...args];
        parsePackageJson.mockReturnValue({ binName });

        jest.isolateModules(() => require('./run'));

        expect(parsePackageJson).toHaveBeenCalledWith(__dirname);
        expect(spawn).toHaveBeenCalledTimes(1);
        expect(spawn).toHaveBeenCalledWith(
            path.join(__dirname, '..', '..', '.bin', 'cmf-cli', binName),
            args,
            { stdio: 'inherit' }
        );
    });

    it.each([0, 37])('propagates the native CLI exit code %d', code => {
        process.argv = ['node', 'run.js'];
        parsePackageJson.mockReturnValue({ binName: 'cmf' });

        jest.isolateModules(() => require('./run'));
        child.emit('close', code);

        expect(spawn).toHaveBeenCalledWith(expect.any(String), [], { stdio: 'inherit' });
        expect(process.exitCode).toBe(code);
    });
});
