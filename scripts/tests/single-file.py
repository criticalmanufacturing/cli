#!/usr/bin/env python3
"""Exercise a relocated single-file publish without SDK/npm/git on PATH."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("binary", type=Path)
parser.add_argument("--expected-version")
parser.add_argument("--validate-business", action="store_true",
                    help="Also test business validation with an installed .NET SDK (Linux).")
args = parser.parse_args()
binary = args.binary.resolve(strict=True)
assert list(binary.parent.iterdir()) == [binary], "Publish directory must contain only the executable"
sdk = subprocess.check_output(["dotnet", "--version"], text=True).strip() if args.validate_business else None
temp_base = "/tmp/opencode" if Path("/tmp/opencode").is_dir() else None
with tempfile.TemporaryDirectory(prefix="cmf-single-file-business-", dir=temp_base) as temp:
    root = Path(temp)
    home, project, extract, tools, distribution = (
        root / name for name in ("home", "project", "extract", "tools", "distribution")
    )
    for directory in (home, project, extract, tools, distribution):
        directory.mkdir(mode=0o700)
    executable = distribution / ("cmf.exe" if os.name == "nt" else "cmf")
    shutil.copy2(binary, executable)
    env = os.environ.copy()
    for variable in list(env):
        if variable.upper().startswith(("DOTNET_", "MSBUILD")):
            env.pop(variable)
    env.update({
        "HOME": str(home), "DOTNET_CLI_HOME": str(home),
        "USERPROFILE": str(home), "APPDATA": str(home), "LOCALAPPDATA": str(home),
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(extract),
        "cmf_cli_skip_version_check": "true", "cmf_cli_enable_telemetry": "false",
        "DOTNET_ROOT": str(root / "no-dotnet"), "PATH": str(tools),
    })

    def run(arguments, environment=env):
        result = subprocess.run([str(executable), *arguments], cwd=project, env=environment,
                                capture_output=True, text=True, timeout=120)
        if result.returncode:
            raise RuntimeError(f"cmf {arguments} failed ({result.returncode}):\n"
                               f"{result.stdout}\n{result.stderr}")
        return result.stdout + result.stderr

    version = run(["--version"])
    if args.expected_version:
        assert version.strip() == args.expected_version, f"Unexpected version: {version}"
    assert "Critical Manufacturing" in run(["--help"])
    run(["init", "SingleFileSmoke", "Cmf.Custom.Package", str(project), "--tenant", "cmf",
         "--deploymentDir", str(root / "deployments"), "--MESVersion", "12.0.0",
         "--ngxSchematicsVersion", "12.0.0", "--DevTasksVersion", "8.1.0",
         "--HTMLStarterVersion", "8.0.0", "--yoGeneratorVersion", "8.1.0"])
    run(["new", "business", "--version", "1.2.3"])
    assert (project / "Cmf.Custom.Business" / "Business.sln").is_file()
    assert len(list(distribution.iterdir())) == 1
    assert list(extract.rglob("Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.dll"))
    if not args.validate_business:
        print("PASS: one file; version/help/init/new without SDK/npm/git on PATH; extracted BuildHost.")
        sys.exit(0)
    no_sdk = subprocess.run(
        [str(executable), "build", "business", "validateStartAndEndMethods",
         "Cmf.Custom.Business/Business.sln"],
        cwd=project, env=env, capture_output=True, text=True, timeout=120)
    assert no_sdk.returncode != 0
    assert "Path to dotnet executable is not set" in no_sdk.stdout + no_sdk.stderr

    # The generated SDK pin may be newer than the SDK used by this test.
    # Override only this disposable project's pin to exercise the installed SDK.
    global_json = project / "global.json"
    config = json.loads(global_json.read_text())
    generated_sdk = config["sdk"]["version"]
    config["sdk"]["version"] = sdk
    global_json.write_text(json.dumps(config))
    source = project / "Cmf.Custom.Business/Cmf.Custom.Orchestration/cmfOrchestration.cs"
    text = source.read_text()
    marker = 'private const string OBJECT_TYPE_NAME ='
    assert marker in text
    text = text.replace(marker, 'public void Probe(ProbeInput input) { '
                        'StartMethod("wrong class", "wrong method"); }\n        ' + marker, 1)
    source.write_text(text)

    business_env = env.copy()
    business_env["PATH"] = os.environ["PATH"]
    if "DOTNET_ROOT" in os.environ:
        business_env["DOTNET_ROOT"] = os.environ["DOTNET_ROOT"]
    else:
        business_env.pop("DOTNET_ROOT", None)
    output = run(["build", "business", "validateStartAndEndMethods",
                  "Cmf.Custom.Business/Business.sln"], business_env)
    for expected in ("Incorrect method name", "Incorrect number of parameters", "Missing parameter"):
        assert expected in output, f"Validator did not report {expected}:\n{output}"
    print(f"PASS: one file; init/new without SDK on PATH; extracted BuildHost; "
          f"business validator detected three errors using SDK {sdk} "
          f"(generated project requested {generated_sdk}).")
