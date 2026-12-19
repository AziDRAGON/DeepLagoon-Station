"""Run all integration tests in bounded processes with disjoint CI shards."""
import argparse
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET

# StationPowerTests is an existing [Explicit] manual fixture. Never create an
# all-explicit batch: adapter 5.2 can rebuild its empty selection as run-all.
MANUAL_FIXTURE = "Tests.Power.StationPowerTests."
MANUAL_TESTS = (
    "Tests._DeepLagoon.MarkingColorPersistenceTests.SavedAppearanceMatchesPreviewAfterStationSpawn",
    "Tests._DeepLagoon.PathfindingBreadcrumbTests.CarrierBreadcrumbBenchmark",
)
BASE_FILTER = "FullyQualifiedName!~ShipyardTest"
BASE_FILTER += "&FullyQualifiedName!~" + MANUAL_FIXTURE
BASE_FILTER += "".join("&FullyQualifiedName!~" + name for name in MANUAL_TESTS)
GROUPS = {
    "prototype-client": ("ClientPrototypeSaveLoadSaveTest", "TestAllClientPrototypesAreSerializable"),
    "prototype-server": ("ServerPrototypeSaveLoadSaveTest", "TestAllServerPrototypesAreSerializable"),
    "prototype-spawn": ("PrototypeSaveTest",),
    "maps": ("PostMapInitTest",),
    "entities": ("Tests.EntityTest.",),
    "fork-content": ("Tests._",),
    "interactions": ("Tests.Interaction.", "Tests.Construction.", "Tests.Movement.", "Tests.Chemistry."),
}
FIXTURE_GROUPS = {*GROUPS, "remaining"}


def filters():
    result = {name: BASE_FILTER + "&(" + "|".join("FullyQualifiedName~" + term for term in terms) + ")"
              for name, terms in GROUPS.items()}
    result["remaining"] = BASE_FILTER + "".join("&FullyQualifiedName!~" + term
                                                for terms in GROUPS.values() for term in terms)
    return result


def fixture_prefix(full_name):
    """Find the fixture separator without treating dots inside arguments as separators."""
    depth = 0
    separator = -1
    quote = None
    escaped = False
    for index, char in enumerate(full_name):
        if quote:
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == quote:
                quote = None
            continue
        if char in "\"'":
            quote = char
        elif char in "([<":
            depth += 1
        elif char in ")]>":
            depth -= 1
        elif char == "." and depth == 0:
            separator = index
    fixture = full_name[:separator]
    arguments = [fixture.index(delimiter) for delimiter in "([<" if delimiter in fixture]
    if arguments:
        return fixture[:min(arguments)]
    return fixture + "."


def group_for(full_name):
    for group, terms in GROUPS.items():
        if any(term in full_name for term in terms):
            return group
    return "remaining"


def discover_fixtures(output):
    names = [line.strip() for line in output.splitlines()
             if line.strip().startswith("Content.IntegrationTests.") and "ShipyardTest" not in line
             and MANUAL_FIXTURE not in line and not any(name in line for name in MANUAL_TESTS)]
    if not names:
        raise RuntimeError("Integration test discovery returned no fully qualified test names")
    fixtures = {group: {} for group in FIXTURE_GROUPS}
    for full_name in names:
        group = group_for(full_name)
        if group not in FIXTURE_GROUPS:
            continue
        # Release fresh client/server worlds between methods, including FTL and
        # interaction fixtures, while keeping each method's parameterized cases together.
        fixture = fixture_prefix(full_name)
        prefix = full_name.split("(", 1)[0] if fixture.endswith(".") else fixture
        fixtures[group].setdefault(prefix, {prefix})
    # Generic or parameterized fixtures can share a prefix. Merge overlapping selections
    # so each discovered case still runs in exactly one process.
    for full_name in names:
        group = group_for(full_name)
        if group not in FIXTURE_GROUPS:
            continue
        matches = [key for key, prefixes in fixtures[group].items()
                   if any(prefix in full_name for prefix in prefixes)]
        if len(matches) > 1:
            for key in matches[1:]:
                fixtures[group][matches[0]].update(fixtures[group].pop(key))
    return fixtures


def automated_cases(root):
    """NUnit stores Explicit on the fixture, parameterized method or individual case."""
    if root.get("runstate") == "Explicit":
        return
    if root.tag == "test-case":
        # Keep ignored and invalid cases in the report. NUnit owns their outcome.
        yield root.attrib["fullname"]
    for child in root:
        yield from automated_cases(child)


def discover_cases(args, env):
    target = Path(args.target).resolve()
    if target.suffix == ".csproj":
        target = Path(subprocess.check_output(
            ["dotnet", "msbuild", args.target, "-getProperty:TargetPath", "-nologo",
             f"-p:Configuration={args.configuration}"], env=env, text=True, encoding="utf-8-sig").strip())
    dump = target.parent / "Dump" / f"D_{target.name}.dump"
    dump.unlink(missing_ok=True)
    subprocess.run(["dotnet", "test", args.target, "--no-build", "--configuration", args.configuration,
                    "--list-tests", "--", "NUnit.DisplayName=FullName", "NUnit.DumpXmlTestDiscovery=true"],
                   env=env, stdout=subprocess.DEVNULL, check=True)
    # Fail closed on missing discovery data. Running an all-Explicit selection
    # can cause the adapter to start the entire assembly in one process.
    return "\n".join(sorted(automated_cases(ET.parse(dump).getroot())))


def test_batches(args, env):
    selected = {name: expression for name, expression in filters().items()
                if not args.group or args.group == name}
    discovered = discover_cases(args, env)
    fixtures = discover_fixtures(discovered)
    names = list(dict.fromkeys(line.strip() for line in discovered.splitlines()
                              if line.strip().startswith("Content.IntegrationTests.")
                              and "ShipyardTest" not in line and MANUAL_FIXTURE not in line
                              and not any(name in line for name in MANUAL_TESTS)))
    for group, expression in selected.items():
        for fixture, prefixes in sorted(fixtures[group].items()):
            cases = [name for name in names if group_for(name) == group
                     and any(prefix in name for prefix in prefixes)]
            limit = 1 if group in {"maps", "entities", "prototype-client", "prototype-server", "prototype-spawn", "fork-content"} else 4
            # These map checks recycle the same clean default pair. Full stations
            # use Dirty worlds and remain isolated one per process.
            if fixture == "Content.IntegrationTests.Tests.PostMapInitTest.NoSavedPostMapInitTest":
                limit = 32
            elif fixture == "Content.IntegrationTests.Tests.PostMapInitTest.ShuttlesLoadableTest":
                limit = 8
            elif "DeviceLinkingTest." in fixture:
                limit = 128
            for start in range(0, len(cases), limit):
                batch = cases[start:start + limit]
                identifier = hashlib.sha256("\n".join(batch).encode()).hexdigest()[:12]
                selection = " or ".join("test == '" + name.replace("\\", "\\\\").replace("'", "\\'") + "'"
                                        for name in batch)
                yield f"{group}-{identifier}", selection, fixture


def results_reported(path):
    try:
        return bool(ET.parse(path).findall(".//{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}UnitTestResult"))
    except (OSError, ET.ParseError):
        return False


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--target", default="Content.IntegrationTests/Content.IntegrationTests.csproj")
    parser.add_argument("--configuration", default="DebugOpt")
    parser.add_argument("--results", default="test_results")
    parser.add_argument("--group", choices=filters())
    parser.add_argument("--shard-index", type=int, default=0)
    parser.add_argument("--shard-count", type=int, default=1)
    args = parser.parse_args()
    if args.shard_count < 1 or not 0 <= args.shard_index < args.shard_count:
        parser.error("Shard index must be in [0, shard count)")
    # Leave room for native textures, JIT code and the test runner on small workers.
    env = dict(os.environ, DOTNET_gcServer="0", DOTNET_GCHeapHardLimit="0x140000000",
               DOTNET_GCConserveMemory="9", DEEPLAGOON_HEADLESS_TESTS="1")
    env.setdefault("SS14_MERGE_TEST_PYTHON", sys.executable)
    failed = []
    for index, (name, test_filter, label) in enumerate(test_batches(args, env)):
        if index % args.shard_count != args.shard_index:
            continue
        output = (Path(args.results) / name).resolve()
        output.mkdir(parents=True, exist_ok=True)
        report = output / "results.trx"
        report.unlink(missing_ok=True)
        print(f"::group::Integration tests: {label}", flush=True)
        exact_cases = test_filter.startswith("test == ")
        selection = [] if exact_cases else ["--filter", test_filter]
        command = ["dotnet", "test", args.target, "--no-build", "--configuration", args.configuration,
                   *selection, "--logger", "trx;LogFileName=results.trx",
                   "--results-directory", str(output), "--", "NUnit.NumberOfTestWorkers=1",
                   "NUnit.ConsoleOut=0", "NUnit.MapWarningTo=Failed", "NUnit.ExplicitMode=None", "NUnit.TestOutputXml=logs",
                   f"NUnit.WorkDirectory={output}"]
        if exact_cases:
            command.append("NUnit.Where=" + test_filter)
        if subprocess.run(command, env=env, check=False).returncode or not results_reported(report):
            print(f"::error::Integration group failed or reported no tests: {label}", flush=True)
            failed.append(label)
        print("::endgroup::", flush=True)
    if failed:
        print("Failed integration groups: " + ", ".join(failed), flush=True)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
