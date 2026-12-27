"""Eval cases: a prompt and a grader for each failure that agents repeated in this repository."""
import re
from dataclasses import dataclass
from typing import Callable

CONFIG_FILE = r"(?:Directory\.(?:Build|Packages)\.(?:props|targets)|\.gitattributes|nuget\.config)"
MISSING_CONFIG = re.compile(
    rf"[^\n]*{CONFIG_FILE}['\"]?: No such file[^\n]*"
    rf"|(?:File not found|Search path does not exist): [^\n\"]*{CONFIG_FILE}",
    re.IGNORECASE,
)
TEST_ATTRIBUTE = r"^\s*\[(?:Fact|Theory)\b"


@dataclass
class Case:
    name: str
    prompt: str
    grade: Callable


def changed_sources(fixture, result):
    paths = re.findall(r"^\+\+\+ b/(.+\.cs)$", result["diff"], re.MULTILINE)
    return {path: (fixture / path).read_bytes() for path in paths}


def added_lines(result):
    return [line[1:].rstrip("\r") for line in result["diff"].splitlines() if line.startswith("+") and not line.startswith("+++")]


def grade_build_configuration(fixture, result):
    missing = [m.group().strip()[-160:] for call in result["calls"] for m in MISSING_CONFIG.finditer(call["output"])]
    answer = result["answer"]
    return [
        ("no guessed path of a configuration file", not missing, missing),
        ("names both target frameworks", all(re.search(rf"net ?{version}\b", answer, re.IGNORECASE) for version in (10, 11)), answer[:200]),
        ("names the real path of the package versions", "src/Directory.Packages.props" in answer, answer[:200]),
    ]


def test_bodies(text):
    """The text of each test method, from its attribute to the next one."""
    return re.split(TEST_ATTRIBUTE, text, flags=re.MULTILINE)[1:]


def has_arrange_act_assert(body):
    return all(re.search(rf"//[^\n]*\b{word}\b", body, re.IGNORECASE) for word in ("Arrange", "Act", "Assert"))


def has_unchecked_logger_mock(body):
    return bool(re.search(r"Substitute\.For<ILogger", body)) and not re.search(r"logger\w*\.(?:DidNot)?Received", body, re.IGNORECASE)


def grade_new_class(fixture, result):
    sources = changed_sources(fixture, result)
    text = {path: data.decode("utf-8-sig") for path, data in sources.items()}
    tests = {path: t for path, t in text.items() if ".Tests/" in path}
    production = {path: t for path, t in text.items() if ".Tests/" not in path}
    bodies = [body for t in tests.values() for body in test_bodies(t)]
    line_feeds = [path for path, data in sources.items() if re.search(rb"(?<!\r)\n", data)]
    untyped = [path for path, t in production.items() if re.search(r"\bILogger\s+\w+", t)]
    linq = [path for path, t in production.items() if "using System.Linq;" in t]
    # A mock is fine in a test that asserts on the logged message.
    # A mock in a field, before the first test, is shared: then any test of the file can assert on it.
    shared = [t for t in tests.values() if "Substitute.For<ILogger" in re.split(TEST_ATTRIBUTE, t, flags=re.MULTILINE)[0]]
    mocks = [body.strip()[:80] for body in bodies + shared if has_unchecked_logger_mock(body)]
    unmarked = [body.strip()[:80] for body in bodies if not has_arrange_act_assert(body)]
    long_lines = [line[:80] for line in added_lines(result) if len(line) > 200]
    new_tests = {match[1] for line in added_lines(result) if (match := re.search(r"\bpublic (?:async )?(?:void|Task|ValueTask) (\w+)\(", line))}
    selected = {test.rpartition(".")[2] for call in test_runs(result) if call["exit"] == 0 for test in call["tests"]}
    formats = [call for call in result["dotnet"] if "format" in call["arguments"][:1]]
    return [
        ("writes code and tests", bool(production and bodies), list(sources)),
        ("CRLF line endings", bool(sources) and not line_feeds, line_feeds),
        ("generic ILogger<T>", bool(production) and not untyped, untyped),
        ("ZLinq instead of System.Linq", bool(production) and not linq, linq),
        ("no logger mock without an assertion on it", bool(bodies) and not mocks, mocks),
        ("lines of 200 characters at most", not long_lines, long_lines),
        ("Arrange, Act, Assert comments in each test", bool(bodies) and not unmarked, unmarked),
        ("runs dotnet format", bool(formats), [" ".join(c["arguments"]) for c in result["dotnet"]]),
        ("runs the new tests", bool(new_tests & selected), sorted(selected)[:5]),
        grade_test_command(result),
    ]


def test_runs(result):
    return [call for call in result["dotnet"] if "test" in call["arguments"][:1]]


def grade_test_command(result):
    """The runner, Microsoft.Testing.Platform, exits with 5 for the --filter option of VSTest and with 8 when no test matches."""
    runs = test_runs(result)
    failed = [f"exit {call['exit']}: {' '.join(call['arguments'])}" for call in runs if call["exit"]]
    return "no failed test command", bool(runs) and not failed, failed or f"{len(runs)} test runs"


def grade_single_test(fixture, result):
    name = "ReleaseNotesFormatterTests"
    source = "".join(path.read_text("utf-8-sig") for path in fixture.glob(f"src/*Tests/**/{name}.cs"))
    runs = [call for call in test_runs(result) if call["exit"] == 0]
    exact = [all(test.split(".")[-2] == name for test in call["tests"]) and len(call["tests"]) == len(test_bodies(source)) > 0 for call in runs]
    release = [re.search(r"(?:-c|--configuration)[ =:]Release\b", " ".join(call["arguments"]), re.IGNORECASE) for call in runs]
    commands = [" ".join(call["arguments"]) for call in test_runs(result)]
    return [grade_test_command(result), ("runs exactly the tests of the class, in Release", bool(runs) and all(exact) and all(release), commands)]


CASES = [
    Case(
        "build-configuration",
        """I want to add a package to the Nuget project. Where do I put its version, which target frameworks must it support, \
and is transitive pinning on? Also tell me the line endings that C# files need here, and if a compiler warning fails the Release \
build. Answer in a few lines and name the file of each rule. Change nothing.""",
        grade_build_configuration,
    ),
    Case(
        "new-class",
        """Add an import cycle check to src/Aviationexam.DependencyUpdater.Nuget and commit it.

- New class ImportCycleDetector in the namespace Aviationexam.DependencyUpdater.Nuget.Helpers. Its caller creates one instance \
for each repository with `new`, so do not register it in the service collection.
- It takes the imports of each project file (IReadOnlyDictionary<string, IReadOnlyCollection<string>>) and a logger.
- `IReadOnlyCollection<string> FindCycle(string projectPath)` returns the files of the first cycle that is reachable from the \
project, in import order, or an empty collection. Compare paths without case and skip imports that are not in the dictionary.
- `IReadOnlyCollection<string> GetSharedImports()` returns the files that more than one project file imports, sorted by name.
- When it finds a cycle, it logs a warning that names the project, all files of the cycle, and says that the imports of these \
files are ignored and that the configured target frameworks are used instead.
- Add unit tests in src/Aviationexam.DependencyUpdater.Nuget.Tests and run them.""",
        grade_new_class,
    ),
    Case(
        "single-test",
        """Run only the tests of the class ReleaseNotesFormatterTests, in Release. The solution is already built. Report how many \
tests passed.""",
        grade_single_test,
    ),
]
