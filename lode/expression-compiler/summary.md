# Expression compiler

`src/FSharp.ExpressionEvaluator.ExpressionCompiler` (`net48`, devenv only, Concord level 9 991 500,
`Synchronized`, filtered to F# frames). It implements `IDkmClrExpressionCompiler` (and `…1714`):
expressions, Immediate-window statements, assignments and the Locals query. The same assembly has
the frame decoder ([../frame-decoder/summary.md](../frame-decoder/summary.md)).

## Files, in compile order

| File | Job |
|---|---|
| `PeImage.fs` | Reads CLI resources and method IL from a PE image in small ranges. No Concord. |
| `MetadataTypes.fs` | Signature types from System.Reflection.Metadata, adapted to `IType` for F# type names. |
| `MethodNames.fs` | Call stack names (frame decoder). |
| `ReturnValues.fs` | Leaves FSharp.Core's return values out of Locals. |
| `Phases.fs` | Phase times for the log. |
| `Evaluation.fsi` / `Evaluation.fs` | The core. `EvaluationSession`: imports of one AppDomain, and `CompileExpression`, `CompileStatement`, `CompileAssignment`, `CompileLocals`. No Concord types. About 3,800 lines. |
| `ReferencedModules.fs` | The modules that the debuggee references but has not loaded, FSharp.Core included. No Concord. |
| `SessionBuild.fs` | The state of a session build that a query waits for, with a timeout. |
| `Debuggee.fs` | Concord to core: reads the AppDomain's modules from debuggee memory, keeps one session per AppDomain (`SessionItem`, a `DkmDataItem`), and makes the `FrameContext`. |
| `FrameDecoder.fs`, `CompilerWarmUp.fs`, `ExpressionCompiler.fs` | Concord entry points. |

## Flow of one expression

```mermaid
sequenceDiagram
    participant VS as Concord
    participant EC as ExpressionCompiler.fs
    participant D as Debuggee.fs
    participant E as EvaluationSession
    VS->>EC: CompileExpression(text, address)
    EC->>D: session(timeout) and frame(address)
    D-->>EC: session (built at first break) + FrameContext
    EC->>E: CompileExpression / CompileStatement
    E-->>EC: Ok PE bytes + result properties, or Error diagnostics
    EC-->>VS: DkmCompiledClrInspectionQuery or error text
    Note over EC,VS: internal compiler failure: chain to C#
```

`EvaluationSession.Compile` is the shared core of all four requests (`QueryRequest`). Its steps:

1. Find the frame's F# entities, opens (enclosing namespace and modules, then the PDB's imports)
   and type parameters.
2. Make the frame's variables: `this`, parameters, fields of `this` (closure captures, class `let`
   fields, hoisted variables), static fields, locals from the frame's local signature, and the
   debugger's aliases. See [frame-variables.md](frame-variables.md).
3. Parse and type-check the text against an environment with those variables. The frame's module
   and assembly grant private and internal access.
4. Optimize (only mandatory inlining), generate IL, rewrite it into the query assembly, and write
   it. See [query-assembly.md](query-assembly.md).

## Errors and fallback

- A user error (FS0039, FS0001…) goes back as `error FSnnnn: message`. It is never sent to C#.
- An internal compiler failure, or a session that failed to build, chains to C#. One exception: if
  the debuggee's FSharp.Core is not available, an expression gets an F# message
  ([sessions-and-performance.md](sessions-and-performance.md)).
- If the PDB's opens name namespaces that the debuggee has not loaded, the request runs again
  without the opens.
- A Locals query that fails lists the variables that compile alone, and logs the others.
- While the session is still being built, an expression waits 3 s and the Locals query waits 10 s
  (`ExpressionCompiler.fs`). Then an expression gets "still loading", and Locals chains to C#.
  See [sessions-and-performance.md](sessions-and-performance.md).

## Rules to keep

- `Evaluation.fs` must not use Concord types, so the tests can run it in-process.
- Do not use `FSharpChecker`. The session uses the compiler's internals (`TcImports`, `TcGlobals`,
  the typed tree, IlxGen). `docs/FCS-INTERNALS.md` lists them.
- The debuggee's own FSharp.Core is the reference for queries, never devenv's copy.
- The C# debugger's format specifiers are not accepted (`x, h` is a tuple). Only `raw`, `results`
  and `dynamic` are split off, because the debugger writes them into full names itself.
- An Immediate-window `let` declares a debugger variable (`CreateVariable`). A value whose type
  the statement itself defines is declared as `obj`.
- An assignment can store to an immutable field or local, because the debugger lets users edit
  any value. The checker reports FS0005 as recoverable and still builds the store.
