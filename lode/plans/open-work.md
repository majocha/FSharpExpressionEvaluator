# Open work

Remove an item when it is done. Its record is then the commit message.

## M4: performance

- **Cold start.** The first session of a devenv process is ready 3.1–3.6 s after the first break.
  The target is 2 s. The rest is the JIT of `FSharp.ExpressionEvaluator.Compiler.dll`. NGen
  (the VSIX asset's `Ngen` attributes, for a per-machine install) can remove most of it. Not
  measured: it needs admin rights and a per-machine install.
- **Warm Locals query of a large frame.** About 55 ms for 44 variables. The target is 50 ms.

## M6: PDB records in `dotnet/fsharp`

Each one replaces a heuristic ([../expression-compiler/frame-variables.md](../expression-compiler/frame-variables.md)).
When the compiler writes them, the EE should use them and keep the heuristics as a fallback.

1. `StateMachineHoistedLocalScopes` for `task`, `seq` and resumable code. A smaller step:
   `GenStructStateMachine` could mark the builder's fields `CompilerGenerated`, as closures do.
2. An F# local-info record for each method: the F# type of each local and parameter, and flags
   for "mutable captured in a ref cell", "compiler temporary" and "self identifier".
3. A closure capture map: captured field to source variable name and scope.
4. The source name of the self identifier (`x`, `__`). The PDB does not record it now.

## Later

- `[DebuggerDisplay]` strings in F# syntax (try F#, then chain to C#).
- A function breakpoint resolver for F# names (`GetBindableFrameName`).
- VS Code and vsdbg. The RP is portable and the core has no Concord types, but nothing ships.
- An out-of-process compiler on modern .NET.
- An arm64 installation target in `source.extension.vsixmanifest`.
- Upstream the core into `dotnet/fsharp` (`src/Compiler/Debugging/`), then use an official FCS.

## Known gaps

- A C# child under an F# value has a C# full name, which F# cannot parse. Add Watch is then
  disabled for it.
- A closure's captured values have no full name outside the closure's own frame.
- The on/off option reaches the marker file only when the VSIX package loads. A change made while
  VS is closed can arrive after the first break. Exp and the main instance share the marker.
- Format specifiers other than `raw`, `results` and `dynamic` have no F# syntax. If they become
  necessary, the preferred option is a `$` pseudo-function (`xs |> $hex`).

- `Test-Debugger.ps1`, run "frame shapes", fails at break 4. The Locals rows show `System.Span<int>`
  and `System.ReadOnlySpan<char>`, and the checks expect `Span<int>` and `ReadOnlySpan<char>`. On
  net48, `span[0]` also does not evaluate.
- A session needs FSharp.Core. Before the program loads it, a remote debuggee, a single-file app or
  a `--standalone` program gets a message instead of values for expressions.

## Decisions to confirm with the user

These are open questions of `docs/DESIGN.md` §12 that the code already answers one way:

- Union case fields in full names use a `match` expression, not a new syntax.
- Assignment to immutable values is allowed without a confirmation.
- The value column has no integer suffix. Previews have it.
- Full names index lists and maps (O(n), O(log n) through func-eval).

## Out of date in `docs/DESIGN.md`

Correct these when you next edit those sections, or move the current facts into the lode:

- §1.2 describes the old C# VSIX shell, which M0 removed.
- §5.3 and §10 name `src/Shared/FSharpDisplay.fs`, `FSharpNames.fs` and `FSharpTypeNames.fs`.
  These files do not exist. The shared code is `src/Shared/Log.fs`, `Settings.fs`, `WorkLists.fs`
  and the RP's `Model.fs` and `FSharpTypes.fs`, linked as source.
- §10 names `eng/build-fcs.ps1`. It is `eng/Build-Compiler.ps1`.
- §6.10 describes a setting that appends "(evaluated as C#)". The code has no such text or setting.
- §8.3 mentions an `x, fsi` specifier. The code does not accept it (§6.7).
