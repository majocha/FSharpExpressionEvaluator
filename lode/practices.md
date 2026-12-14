# Practices

## Code

- Write idiomatic, modern F#. Prefer small pure functions, pattern matching and pipelines. Do not
  split a function only to lower a complexity metric. A long `match` that reads top to bottom is
  acceptable.
- Keep the RP free of the F# compiler. It runs in msvsmon, where only FSharp.Core is next to it.
  Keep its FSharp.Core use small: no `printf` family, no `Async`.
- Never let an exception leave a Concord entry point. Catch it, log it with `Log.exn`, and chain
  to C#. Empty catches in `Log.fs` and `WorkLists.fs` are intentional: logging and cleanup must
  not throw.
- Run calls to other Concord components to completion with `WorkLists.complete` or
  `WorkLists.runToCompletion`. A call left pending on the caller's work list can hang VS when a
  window drops its request.
- Check `Settings.enabled ()` at each entry point. When it is false, chain everything.
- `Evaluation.fs` has a signature file, `Evaluation.fsi`. A new public member needs it there too.
- Shared code is linked as source, not referenced: `src/Shared/*.fs` into every assembly, and
  `Model.fs` and `FSharpTypes.fs` of the RP into the expression compiler and the tests.

## Comments and text

- Write comments, documents and commit messages in Simplified Technical English (the
  `simplified-technical-english` skill). Project terms take priority over its word list.
- A doc comment says why the code exists and which rule it keeps. It does not repeat the code.
- Refer to the lode or to `docs/DESIGN.md` sections where the reason is longer than a comment.

## Commits

- The user is the only author. Do not add a `Co-Authored-By` line for Claude.
- Subject: one line, what changed, in plain words (`seq frames: scopes and names of hoisted
  variables, as in a task`).
- Body: the problem, then the change as a bullet per file or area, then `Tests:` with the tests
  added and which suites and live checks passed (net11.0, net48).
- Commit only when the user asks.

## Verification

- Add a unit test for each behavior change. The compiler tests compile fixtures from
  `tests/FSharp.ExpressionEvaluator.ExpressionCompiler.Tests` (`Fixtures.fs`, `SweepFixtures.fs`).
  The RP tests use live values (`Samples.fs`).
- For a change that the debugger sees, also run the live checks (`eng/Test-Debugger.ps1`, see
  [build-and-test/live-debugger.md](build-and-test/live-debugger.md)) for net11.0 and net48 when
  you can. If you cannot, say that they were not run.
