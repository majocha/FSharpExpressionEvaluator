# The query assembly

The debugger runs a query in its IL interpreter (or by func-eval). It calls the query method with
the frame's values as arguments. So the IL must match the frame exactly.

## Shape

- Class `<>x` (`QueryTypeName`), static method `<>m0` (`QueryMethodName`). The Locals query has
  one method per row: `<>m0`, `<>m1`…
- The parameters of `<>m0` are the frame's `this`, parameters and locals, in that order, as one
  group of tupled arguments (`bindFrameValues`). Curried arguments made the optimizer's
  `LowerLocalMutables` pass cost N² per method.
- `parametersToFrameLocals` then moves the frame's locals from trailing parameters to the
  method's leading locals, in the frame's exact local signature (pinned slots, byrefs,
  modifiers). It retargets `ldarg`/`starg` to `ldloc`/`stloc`.
- In a generic frame, `<>m0` is generic over the frame's type parameters. After code generation,
  the class type parameters move from `<>m0` to `<>x`, because the debugger instantiates the
  query class as it does the frame's class.
- A generic result type becomes `obj`, because the debugger does not choose type arguments.
- The module also contains `IgnoresAccessChecksToAttribute` for the frame's assembly. The
  interpreter ignores accessibility, but CoreCLR checks it when the query runs as ordinary code
  (func-eval of a lambda, the tests).
- Closures and lambdas of the expression are nested types of `<>x`.

## Placeholders

The typed tree cannot contain some instructions that the query needs: F# would try to import
types that are not in any F# signature. A placeholder call stands for each one while F# checks,
optimizes and generates code. After code generation, one pass over all methods and nested types
(`mapILInstrs`) replaces them:

| Placeholder | Becomes | Why it is necessary |
|---|---|---|
| `<>x::<>ldfld{n}`, `<>x::<>stfld{n}` (`fieldPlaceholderName`) | `ldfld`/`stfld` on a compiler-generated class (closure, state machine) | The class is not in the assembly's F# signature, so the accessibility check cannot import it. |
| `Operators.<>GetVariableAddress` | a call to the debugger's intrinsic `GetVariableAddress<T>` | The intrinsics assembly is not in the session. In a generic frame the checks run again and import the declaring type of a generic IL call (FS1108). |
| `Operators.<>StoreAnonymousField:<name>` | `stfld` on the anonymous record's class | The optimizer imports the declaring type of each field access, and that class is not an F# entity (FS0193). |

Functions: `replaceFieldPlaceholder`, `replaceVariableAddress`, `replaceAnonymousFieldStore`.

## Other rewrites

- After optimization, `Seq.toList` and `Seq.toArray` become `List.ofSeq` and `Array.ofSeq`. IlxGen
  lowers the first two to collector structs, which the IL interpreter cannot run.
- `mayHaveSideEffects` decides the `PotentialSideEffect` flag. Field reads, property getters and a
  list of pure FSharp.Core functions do not set it.

## When you change this

Check the IL with a test that compiles and runs the query (`EvaluationTests.fs`). Then run the
live checks for net11.0 and net48. The interpreter does not run all IL that the CLR runs (collector
structs, for example), so the unit tests are not enough.
