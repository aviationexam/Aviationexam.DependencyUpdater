#!/usr/bin/env python3
"""Replay agent mistakes of this repository against a version of the agent instructions. See README.md."""
import argparse
import json
import os
import pathlib
import re
import shutil
import sqlite3
import subprocess
import sys
from contextlib import closing

from cases import CASES

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[1]
USER_CONFIG = pathlib.Path(os.environ.get("XDG_CONFIG_HOME", pathlib.Path.home() / ".config")) / "opencode/opencode.jsonc"
INSTRUCTIONS = ["AGENTS.md", "CLAUDE.md", ".opencode"]
NOTE = "The `dotnet` command is a light stand-in here: it checks arguments and line endings like the real CLI, but it does not compile or run anything."
ALLOWED_TOOLS = ["read", "grep", "glob", "list", "edit", "write", "patch", "skill"]
DENIED_COMMANDS = ["az *", "gh *", "op *", "sudo *", "ssh *", "curl *", "wget *", "docker *", "git push *", "systemctl *", "kill *", "pkill *", "opencode *"]


def git(*args, cwd=ROOT):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout


def extract(ref, target, *paths):
    archive = subprocess.run(["git", "archive", ref, *paths], cwd=ROOT, check=True, capture_output=True).stdout
    subprocess.run(["tar", "-x", "-C", str(target)], input=archive, check=True)


def read_jsonc(path):
    string = r'("(?:\\.|[^"\\])*")'
    text = re.sub(string + r"|//[^\n]*|/\*.*?\*/", lambda match: match[1] or "", path.read_text(), flags=re.DOTALL)
    return json.loads(re.sub(string + r"|,(?=\s*[}\]])", lambda match: match[1] or "", text))


def disabled_mcp_servers():
    """MCP servers of the user, switched off: each fixture would start its own copies of them."""
    if not USER_CONFIG.exists():
        return {}
    servers = read_jsonc(USER_CONFIG).get("mcp", {}).get("servers", {})
    # Commands, URLs, headers and environment can hold secrets, so only the names are copied.
    return {name: {"type": "local", "command": ["false"], "disabled": True} for name in servers}


def fixture_config(agent):
    """The last matching rule wins: no tool, then the harmless ones, then no command that reaches a live service."""
    rules = [
        {"action": "*", "resource": "*", "effect": "deny"},
        *({"action": tool, "resource": "*", "effect": "allow"} for tool in [*ALLOWED_TOOLS, "shell"]),
        {"action": "external_directory", "resource": "*", "effect": "deny"},
        # The worktree_remove tool asks for the edit permission with the absolute path of the worktree.
        {"action": "edit", "resource": "/*", "effect": "deny"},
        *({"action": "shell", "resource": command, "effect": "deny"} for command in [*DENIED_COMMANDS, f"*{ROOT.parent}*", "*.db*"]),
    ]
    return json.dumps({
        "$schema": "https://opencode.ai/config.json",
        "shell": str(HERE / "cli/bash"),
        "snapshots": False,
        "mcp": {"servers": disabled_mcp_servers()},
        "permissions": rules,
        "agents": {agent: {"mode": "all", "permissions": rules}},
    }, indent=1)


def create_fixture(fixture, options):
    """The code of one ref with the instruction files of another one."""
    fixture.mkdir()
    extract(options.code, fixture)
    shutil.rmtree(fixture / "evals", ignore_errors=True)
    for name in INSTRUCTIONS:
        target = fixture / name
        shutil.rmtree(target) if target.is_dir() else target.unlink(missing_ok=True)
        source = ROOT / name
        if options.instructions == "worktree":
            if source.is_dir():
                shutil.copytree(source, target)
            elif source.exists():
                shutil.copy(source, target)
        elif git("ls-tree", options.instructions, "--", name):
            extract(options.instructions, fixture, name)
    if options.overlay:
        shutil.copytree(options.overlay, fixture, dirs_exist_ok=True)
    (fixture / "opencode.jsonc").write_text(fixture_config(options.agent))
    git("init", "-q", "-b", "work", cwd=fixture)
    git("config", "user.name", "eval", cwd=fixture)
    git("config", "user.email", "eval@localhost", cwd=fixture)
    git("add", "-A", cwd=fixture)
    git("commit", "-qm", "fixture", cwd=fixture)


def prepare(options):
    options.work.mkdir(parents=True)
    trials = []
    for number in range(1, options.trials + 1):
        for case in CASES:
            if options.cases and case.name not in options.cases:
                continue
            directory = options.work / f"{case.name}-{number}"
            directory.mkdir()
            create_fixture(directory / "repo", options)
            (directory / "prompt.txt").write_text(f"{case.prompt}\n\n{NOTE}")
            (directory / "trial.json").write_text(json.dumps({"case": case.name, "trial": number, "base": git("rev-parse", "HEAD", cwd=directory / "repo").strip()}))
            trials.append({"directory": str(directory / "repo"), "promptFile": str(directory / "prompt.txt")})
    print(json.dumps(trials, indent=1))


def read_session(connection, directory):
    """Tool calls and last answer of the session that ran in the directory."""
    row = connection.execute("SELECT id, idle_outcome FROM session_v2 WHERE directory = ? AND parent_id IS NULL ORDER BY time_created DESC", (directory,)).fetchone()
    if not row or row[1] != "succeeded":
        raise RuntimeError(f"no finished session: {row}")
    calls, answer = [], ""
    for data, in connection.execute(
        "SELECT p.data FROM session_part p JOIN session_message m ON m.id = p.message_id WHERE p.session_id = ? ORDER BY m.seq, p.ordinal", (row[0],),
    ):
        part = json.loads(data)
        if part["type"] == "text":
            answer = part["text"]
        elif part["type"] == "tool":
            state = part["state"]
            text = "\n".join(x.get("text", "") for x in state.get("content") or [] if isinstance(x, dict))
            calls.append({"tool": part["name"], "input": state.get("input") or {}, "output": text + json.dumps(state.get("error") or "")})
    return row[0], calls, answer


def grade(options):
    trials = sorted(options.work.glob("*/trial.json"))
    if not trials:
        sys.exit(f"no trials in {options.work}")
    database = subprocess.run(["opencode", "debug", "paths", "db"], check=True, capture_output=True, text=True).stdout.strip()
    totals, broken = {}, False
    with closing(sqlite3.connect(f"file:{database}?mode=ro", uri=True, timeout=30)) as connection:
        for path in trials:
            result = json.loads(path.read_text())
            fixture = path.parent / "repo"
            name = f"{result['case']} {result['trial']}"
            try:
                result["session"], result["calls"], result["answer"] = read_session(connection, str(fixture))
            except RuntimeError as error:
                print(f"ERROR {name}: {error}")
                broken = True
                continue
            log = path.parent / "dotnet.jsonl"
            result["dotnet"] = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
            git("add", "-AN", cwd=fixture)
            result["diff"] = git("diff", result["base"], cwd=fixture)
            case = next(c for c in CASES if c.name == result["case"])
            result["checks"] = {check: {"pass": bool(ok), "detail": detail} for check, ok, detail in case.grade(fixture, result)}
            (options.work / f"{path.parent.name}.json").write_text(json.dumps(result, indent=1))
            for check, outcome in result["checks"].items():
                total = totals.setdefault((result["case"], check), [0, 0])
                total[0] += outcome["pass"]
                total[1] += 1
                if not outcome["pass"]:
                    print(f"FAIL  {name} {check}: {outcome['detail']}")
    for (case, check), (passed, count) in totals.items():
        print(f"{passed}/{count}  {case}  {check}")
    print(f"{sum(p for p, _ in totals.values())}/{sum(c for _, c in totals.values())}  total")
    return broken


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    prepare_parser = commands.add_parser("prepare", help="create the fixtures and print the sessions to start")
    prepare_parser.add_argument("cases", nargs="*", help=f"default: all ({', '.join(c.name for c in CASES)})")
    prepare_parser.add_argument("--instructions", default="worktree", help="git ref of the instruction files, or 'worktree' (default)")
    prepare_parser.add_argument("--overlay", type=pathlib.Path, help="directory copied over the fixture, for example with .opencode/agents or .opencode/skills")
    prepare_parser.add_argument("--code", default="origin/main", help="git ref of the code, keep it equal between compared runs")
    prepare_parser.add_argument("--agent", default="build", help="agent that the sessions will use")
    prepare_parser.add_argument("--trials", type=int, default=5)
    grade_parser = commands.add_parser("grade", help="grade the finished sessions")
    for command in (prepare_parser, grade_parser):
        command.add_argument("--work", type=lambda value: pathlib.Path(value).resolve(), required=True, help="directory of the fixtures and results")
    options = parser.parse_args()
    if options.command == "grade":
        return grade(options)
    unknown = set(options.cases) - {c.name for c in CASES}
    if unknown:
        parser.error(f"unknown cases: {', '.join(sorted(unknown))}")
    return prepare(options)


if __name__ == "__main__":
    sys.exit(main())
