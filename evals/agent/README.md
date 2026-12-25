# Agent eval

Replays tasks on which coding agents repeatedly failed in this repository, and scores them against a version of `AGENTS.md`, `CLAUDE.md` and `.opencode`. Use it before and after a change to these files.

Each trial is one OpenCode session in its own small copy of the repository. A stand-in `dotnet` command checks arguments and line endings but does not build, so a pass does not prove that the generated code compiles.

| Case | What it checks |
| --- | --- |
| `build-configuration` | finds the build files under `src/` and names the current target frameworks |
| `new-class` | follows the code, test and formatting rules in a new class |
| `single-test` | runs exactly one test class, with options that the test runner accepts |

## Run

1. Create the copies. Use a new `--work` directory for each run, and the same `--code`, agent, model and number of trials for the runs you compare.

   ```bash
   python3 -B evals/agent/run.py prepare --instructions origin/main --agent build --trials 10 --work /tmp/agent-eval/before
   python3 -B evals/agent/run.py prepare --instructions worktree --agent build --trials 10 --work /tmp/agent-eval/after
   ```

2. For each entry that `prepare` prints, start one session on your OpenCode server in `directory`, with the text of `promptFile` and the agent that you gave to `prepare`. Wait until the sessions finish.
3. Score them. The OpenCode database is opened read-only.

   ```bash
   python3 -B evals/agent/run.py grade --work /tmp/agent-eval/before
   python3 -B evals/agent/run.py grade --work /tmp/agent-eval/after
   ```

`grade` prints each failed check, the pass rate of each check, and writes one JSON file per trial with the tool calls and the diff. A few trials vary by chance: compare at least 10 per case before you trust a difference.

The generated `opencode.jsonc` limits the session to file tools and the shell in its copy. It denies commands that reach live services, but it is not a security boundary: run only prompts that you trust.

## Change a case

Edit `cases.py`. A case is a prompt and a function that returns `(check name, passed, detail)` for each check. Keep a case only if an agent has really failed that way.
