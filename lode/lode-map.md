# Lode map

Read [summary.md](summary.md) and [terminology.md](terminology.md) first. Then use this map to
find the file for a topic before you search the code.

## Core

- [summary.md](summary.md): what the project is, its components and status.
- [terminology.md](terminology.md): project terms (Concord, chaining, F# shape, query, placeholder…).
- [practices.md](practices.md): code rules, comments, commits and verification.

## Areas

- [build-and-test/summary.md](build-and-test/summary.md): the private compiler and fsc, build and
  test commands, test projects, versions, CI.
- [build-and-test/live-debugger.md](build-and-test/live-debugger.md): deploy to the Exp instance,
  `Test-Debugger.ps1`, TestDebuggee breaks, logs and environment variables.
- [result-provider/summary.md](result-provider/summary.md): value display, shapes, children, full
  names, Raw View, sequences.
- [expression-compiler/summary.md](expression-compiler/summary.md): files, the flow of a query,
  errors and C# fallback.
- [expression-compiler/query-assembly.md](expression-compiler/query-assembly.md): `<>x.<>m0`, frame
  values as arguments, placeholders, IL rewrites.
- [expression-compiler/frame-variables.md](expression-compiler/frame-variables.md): name scopes,
  closures, state machines, ref cells, byrefs, shadowed variables, temporaries.
- [expression-compiler/sessions-and-performance.md](expression-compiler/sessions-and-performance.md):
  session lifetime, timeouts, warm-ups, measured times.
- [immediate-window/summary.md](immediate-window/summary.md): syntax colors of F# input in the
  Immediate window.
- [frame-decoder/summary.md](frame-decoder/summary.md): call stack and breakpoint names.

## Plans

- [plans/open-work.md](plans/open-work.md): open work, known gaps, decisions to confirm, and
  the parts of `docs/DESIGN.md` that are out of date.

## Session notes

- `tmp/`: not in git. `tmp/handover.md` is the state that the last session left, if any.

## Outside the lode

| Topic | Where |
|---|---|
| Why the design is as it is, and the milestone history | `docs/DESIGN.md` (§1–12 design, §13–19 log) |
| Compiler internals that the evaluator uses | `docs/FCS-INTERNALS.md` (generated) |
| Features as the user sees them, script options | `README.md` |
| Concord registration of each component | `src/*/*.vsdconfigxml` |
| The on/off option | `src/Shared/Settings.fs`, `src/FSharp.ExpressionEvaluator.Vsix/Package.fs` |
