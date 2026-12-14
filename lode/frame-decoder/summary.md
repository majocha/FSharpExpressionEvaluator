# Frame and instruction decoder

`FrameDecoder.fs` implements `IDkmLanguageFrameDecoder` (call stack names and return types) and
`IDkmLanguageInstructionDecoder` (breakpoint locations). It is in the ExpressionCompiler assembly.
It does not need the F# compiler: names come from module metadata through
System.Reflection.Metadata (`MethodNames.fs`, `MetadataTypes.fs`).

## Names

| Compiled | Shown |
|---|---|
| curried `M.add(Int32 x, Int32 y)`, `CompilationArgumentCounts [1;1]` | `M.add (x: int) (y: int)` |
| tupled member `T.M(Int32 a, String b)` | `T.M (a: int, b: string)` |
| tuple parameter of a curried function (`pair_0`, `pair_1`) | `(pair: int * string)` |
| `Program.f@66.Invoke(Int32 x)` | `Program.f@66 (x: int)` |
| task `MoveNext()` / `async` closure / `seq` `GenerateNext` | `work@24 (state machine)` / `fetch@69-2 (async)` / `numbers@12 (seq)` |
| `get_Name()`, `op_Addition`, `.ctor`, `.cctor` | `Name (get) ()`, `(+)`, `new`, `(static initializer)` |
| `PersonModule` (ModuleSuffix), `[<CompiledName>]` | `Person`, the source name |
| generic frame | the actual type arguments: `Box<int>.Map<string>` |

Names in double backticks keep them. `MethodNameTests.fs` has a test for each row.

## F# types in names

Type names come from `FSharpTypes.typeName` (linked from the RP) over signature types
(`MetadataTypes.SigIType`). When the AppDomain's session exists, `Debuggee.signatureTypeNames`
gives the parameter and return types from the F# signature instead (`float<m>`, `Ids`). Before the
session exists, the frame shows the IL types. The decoder never waits for the session.

## Other duties

- Each F# frame name request calls `Debuggee.warmUp`, which starts the session build at the first
  break ([../expression-compiler/sessions-and-performance.md](../expression-compiler/sessions-and-performance.md)).
- If a name fails, the decoder logs the error and asks C# for its name (`csharpName`). It runs
  that call to completion before it returns (`WorkLists.complete`).
- Argument values in names come from the debugger (`withArgumentValues`), formatted by the
  argument flags.
- `GetBindableFrameName` is not implemented. Function breakpoints bind C#'s `Type.Method` form.
