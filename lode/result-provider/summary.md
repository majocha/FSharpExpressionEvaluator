# Result provider

`src/FSharp.ExpressionEvaluator.ResultProvider` (`netstandard2.0`, Concord level 63000, filtered
to F# frames). It implements `IDkmClrResultProvider`. It renders F# shapes from memory and chains
all other values to Roslyn's C# provider.

## Files, in compile order

| File | Job |
|---|---|
| `Model.fs` | `IType`, `IValue`, `AttributeData`, and `CompilationMapping` flags. The F# logic uses only these. |
| `FSharpTypes.fs` | `shape` (which F# shape a type is), union cases, record fields, F# type names (`typeName`), identifiers in backticks (`fsharpIdent`), and the custom type info codec (`TypeInfo`). |
| `FSharpValues.fs` | Previews (`tryPreview`), primitive columns, children (`tryChildPages`), `hasChildren`, and full names (`FullNames`). |
| `LmrAdapters.fs` | `IType` over LMR (cached per type), `IValue` over `DkmClrValue` (`ConcordValue`). |
| `ResultProvider.fs` | The Concord entry points, the data items that mark F# results, Raw View, sequences, the `[compiler generated]` row. |

`Model.fs` and `FSharpTypes.fs` are also linked into the expression compiler. The frame decoder
uses `FSharpTypes.typeName` to name signature types (see `MetadataTypes.SigIType`). Keep both
files free of Concord types.

## Flow

```mermaid
flowchart TD
    GR[GetResult] --> S{F# shape?}
    S -- yes --> FR[F# row + FSharpResultData]
    S -- no --> CS[chain to C#] --> RT[retype: F# names in Type column, seq preview]
    GC[GetChildren] --> D{our data item?}
    D -- FSharpResultData --> RW[rows: F# children, then Raw View]
    D -- RetypedData of a seq --> SQ[C# Results View, then Raw View]
    D -- none --> CC[chain to C#]
    RW --> ER[evaluateRows: each child through Concord again]
```

- A child of an F# value goes through Concord again (`evaluateRows`). So each child lands with the
  provider that owns its shape. An F# value inside a C# object also comes back to this provider.
- `ResultKind.Of` tells the results of this provider from C# results by the `DkmDataItem` on them.
- Rows are made when `GetItems` asks for them (`Paged`). An array can have millions of elements.
- The Raw View row asks C# for the children with `ShowValueRaw`. With that flag, `GetResult`
  chains at once.

## Rules to keep

- No func-eval for F# shapes. Read fields and array elements only. This is why values show in
  dumps and with func-eval off.
- The walkers of FSharp.Core types (list, `Map`/`Set` trees, `Lazy`, `bigint`) read private fields
  by name. A missing field gives an error value or null, and the walk stops there. It does not
  throw. A change of layout in a new FSharp.Core therefore shows as missing items, not as a crash.
- Primitives are F# literals at the top level and under F# values (`2.0`, `'q'`, `1.5M`). The value
  column has no integer suffix. Hexadecimal Display makes integers hex (`Options.Hex`).
- A full name must be F# that the expression compiler can parse and evaluate to the same value.
  See `FullNames`. Union case fields use a `match` with a positional pattern. A row with no F#
  expression gets no full name, which disables Add Watch for it.
- A row is editable only when F# can assign to its full name: record fields, array elements and
  fields of a reference anonymous record.
- The expression compiler sends the F# type of a result as custom type info
  (`FSharpTypes.TypeInfo`). The RP uses it for the Type column (`float<m>`, abbreviations).
- It sends the F# type only when that type says more than the CLR type. Other types show their full
  path, also when the frame opens the namespace: `System.Span<int>`, not `Span<int>`.

## Tests

`tests/FSharp.ExpressionEvaluator.ResultProvider.Tests`: `PreviewTests`, `TypeNameTests`,
`ChildrenTests`, `TypeCacheTests` and `LogTests`, over live values from `Samples.fs`. They use
`ReflectionAdapter.fs`, so they test the F# logic, not the Concord glue. The live checks cover the
glue ([../build-and-test/live-debugger.md](../build-and-test/live-debugger.md)).
