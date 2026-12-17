module.exports = {
    testEnvironment: 'node',
    testMatch: ['**/*.test.js'],
    collectCoverageFrom: [
        'postinstall.js',
        'utils.js',
        'run.js',
        '!**/node_modules/**',
        '!**/dist/**'
    ],
    coverageDirectory: 'coverage',
    coverageReporters: ['text', 'text-summary', 'lcov', 'html'],
    coverageThreshold: {
        './postinstall.js': { lines: 85, branches: 55 },
        './run.js': { statements: 100, functions: 100 }
    },
    verbose: true,
    testTimeout: 10000,
    modulePathIgnorePatterns: [
        '<rootDir>/dist/',
        '<rootDir>/node_modules/'
    ],
    testPathIgnorePatterns: [
        '/node_modules/',
        '/dist/'
    ]
};
