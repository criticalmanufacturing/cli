using Cmf.CLI.Core.Objects;
using Cmf.CLI.Utilities;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Cmf.CLI.Commands;

internal static class UpgradeNpm
{
    private const int ErrorScanLimit = 8192;

    internal static void Run(IDirectoryInfo directory, string command, params string[] arguments) =>
        Execute(directory, command, arguments, capture: false);

    internal static string Capture(IDirectoryInfo directory, string command, params string[] arguments) =>
        Execute(directory, command, arguments, capture: true);

    private static string Execute(IDirectoryInfo directory, string command, string[] arguments, bool capture)
    {
        var registry = ExecutionContext.Instance.ProjectConfig?.NPMRegistry;
        var start = CreateStartInfo(directory, command, arguments, registry);
        int exitCode;
        string result = "";
        string code = null;
        try
        {
            using var process = Process.Start(start);
            // The workflow migrator can report errors on stderr even when npx exits successfully.
            var captureDiagnostics = capture && command == "npx";
            var errors = captureDiagnostics
                ? process.StandardError.ReadToEndAsync()
                : ReadErrorCodeAsync(process.StandardError.BaseStream);
            if (capture)
                result = process.StandardOutput.ReadToEnd();
            else
                process.StandardOutput.BaseStream.CopyTo(Stream.Null);
            process.WaitForExit();
            var diagnostic = errors.GetAwaiter().GetResult();
            exitCode = process.ExitCode;
            if (exitCode != 0)
                code = captureDiagnostics ? GetErrorCode(diagnostic) : diagnostic;
            else if (captureDiagnostics && diagnostic.Length > 0)
                result = result.Length == 0 ? diagnostic : result + Environment.NewLine + diagnostic;
        }
        catch (Win32Exception ex)
        {
            exitCode = ex.NativeErrorCode;
        }
        if (exitCode != 0)
            throw new Failure(command, directory.Name, exitCode, code);
        return result;
    }

    // Scan complete lines in the first 8 KiB and drain the rest. Never relay npm URLs or free-form messages.
    internal static async Task<string> ReadErrorCodeAsync(Stream error)
    {
        var buffer = new byte[ErrorScanLimit];
        var count = await error.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false).ConfigureAwait(false);
        await error.CopyToAsync(Stream.Null).ConfigureAwait(false);
        return GetErrorCode(Encoding.ASCII.GetString(buffer, 0, count));
    }

    private static string GetErrorCode(string diagnostic)
    {
        if (diagnostic.Length >= ErrorScanLimit)
            diagnostic = diagnostic[..(diagnostic.LastIndexOf('\n', ErrorScanLimit - 1) + 1)];
        var match = Regex.Match(diagnostic,
            @"(?m)^npm (?:ERR!|error) code (E401|E403|E404|E429|E500|E502|E503|E504|ERESOLVE|ETARGET|ENEEDAUTH|" +
            @"EBADENGINE|EINTEGRITY|ENOTFOUND|EAI_AGAIN|ECONNREFUSED|ECONNRESET|ETIMEDOUT|ENOENT|EACCES|ENOSPC|" +
            @"UNABLE_TO_VERIFY_LEAF_SIGNATURE|SELF_SIGNED_CERT_IN_CHAIN|CERT_HAS_EXPIRED)(?=\s|$)");
        return match.Success ? match.Groups[1].Value : null;
    }

    internal sealed class Failure(string command, string directory, int exitCode, string code)
        : CliException(string.Format(CliMessages.UpgradeNpmFailed, command, directory,
            code == null ? exitCode.ToString() : $"{exitCode}, {code}"))
    {
    }

    internal static ProcessStartInfo CreateStartInfo(IDirectoryInfo directory, string command, string[] arguments, Uri registry)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = directory.FullName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // npm and npx are batch shims on Windows. Use the JS entry points to avoid shell parsing.
        if (OperatingSystem.IsWindows() && command is "npm" or "npx")
        {
            var fs = directory.FileSystem;
            var script = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Select(path => fs.Path.Combine(path.Trim('"'), "node_modules", "npm", "bin", command + "-cli.js"))
                .FirstOrDefault(fs.File.Exists);
            if (script == null)
                throw new CliException(string.Format(CliMessages.UpgradeNpmFailed, command, directory.Name, 2));
            start.FileName = "node";
            start.ArgumentList.Add(script);
        }
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["CI"] = "true";
        start.Environment["NG_CLI_ANALYTICS"] = "false";
        start.Environment["NG_DISABLE_VERSION_CHECK"] = "1";
        if (registry != null)
        {
            ValidateRegistry(registry);
            start.Environment["npm_config_registry"] = registry.AbsoluteUri;
        }
        return start;
    }

    internal static void ValidateRegistry(Uri registry)
    {
        if (registry is not { IsAbsoluteUri: true, Scheme: "https" or "http", UserInfo: "", Query: "", Fragment: "" })
            throw new CliException(CliMessages.UpgradeRegistry);
    }
}
