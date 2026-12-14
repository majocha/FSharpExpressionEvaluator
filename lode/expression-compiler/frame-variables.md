# Frame variables

What an expression can name in a frame, and what the Locals window shows. All of it is in
`EvaluationSession.Compile` (`Evaluation.fs`). The F# compiler records almost nothing about
closures and state machines in the PDB, so most of this works from naming conventions and IL.
Each rule here replaces a PDB record that F# does not write (`lode/plans/open-work.md`, M6).

## Name scopes

From outermost to innermost. An inner name shadows an outer one:

1. Module values, through the opens: the enclosing namespace and modules, then the PDB's imports.
2. Static fields of the type (`static let`). They are also in scope in closures inside it.
3. Fields of `this`: class `let` fields, closure captures, hoisted variables.
4. `this` and the parameters.
5. Locals in scope at the IL offset (from the PDB's local scopes).
6. The debugger's aliases and Immediate-window variables.

## Generated frames

A frame is generated when its class is not in the assembly's F# signature: a closure, a `seq`,
or a `task` state machine (`isGeneratedFrame`).

- Its own `this` is hidden. A hoisted `this` field becomes `this`, and brings the fields of the
  original `this`.
- Its fields are variables of the frame, and Locals flattens them to the top level.
- In a state machine (`task`, a struct) and a `seq` (`GeneratedSequenceBase<T>`), a hoisted
  variable is in scope from its first store to its last store in `MoveNext` or `GenerateNext`
  (`hoistedStores`, `fieldStart`). The compiler clears the field where the scope ends. A field
  that the method never stores is in scope from the start: a captured value.
- `Debuggee.fs` reads the IL of `MoveNext` and `GenerateNext` from debuggee memory for this.
- When two hoisted variables have the same name, the compiler adds a number: `squared`,
  `squared0`. The number is removed for the name (`withoutDigits`).
- Plumbing is hidden: resumable code fields, `pc`, `current`, the `<>next` parameter, and the
  enumerators of a `seq`'s loops (`enum`, `enum0`…).
- The builder's variables (awaiters, enumerators, parts of `while`, `use`, `try`) go under
  `[compiler generated]`. FSharp.Core's are found by name and type (`isBuilderVariable`).

## Special variables

- **Captured `let mutable`**: the compiler makes it a ref cell (local and closure field). It
  reads and writes as its contents (`contentsTypeOf`). `let x = ref …` looks the same in IL. So
  if the expression does not type-check, it is compiled again with ref cells as they are.
- **Byrefs** (`x: byref<T>`, `let x = &a[0]`, a struct's `this`): they read and write as the value
  that they point to (`byrefContents`). An `inref` cannot be assigned.
- **Shadowed variables**: an outer variable with the same name as an inner one gets a Locals row
  `x (shadowed)`. Expressions name it in double backticks, which is also its full name.
- **Compiler temporaries** (`isHiddenLocalName`: names with `@`, `_arg…`, `matchValue`,
  `copyOfStruct`…): one `[compiler generated]` row lists them. Expressions can name them.
- **Tuple parameter pieces** (`pair_0`, `pair_1`) are hidden when the tuple is a local (`pair`).
- **Locals with no F# type** (a type that cannot be imported) are left out.

## Types

IL types of locals are imported and normalized (`FSharpFunc` to `->`, tuples, `unit`).
Parameters and the return type get their F# types (units of measure, abbreviations) from the
frame's F# value in the signature. Locals other than parameters keep the CLR type, because the
PDB records only IL types. Anonymous record classes become `{| … |}` types again
(`tryAnonRecdInfo`).

## Tests

`EvaluationTests.fs` has a test for each case above, with fixtures in `SweepFixtures.fs` (a sweep
of frame shapes). TestDebuggee's `--frames` and `--shapes` breaks check them live.
