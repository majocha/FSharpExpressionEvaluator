/// The colors of F# input in the Immediate window (InputColors.fs of the VSIX).
module FSharp.ExpressionEvaluator.Tests.InputColorsTests

open Xunit
open FSharp.ExpressionEvaluator

/// The colored parts of a line, as (text, classification type).
let private colors (line: string) =
    InputColors.ofLine line
    |> List.map (fun struct (start, length, name) -> line.Substring(start, length), name)

let private withColor name line =
    colors line |> List.filter (fun (_, n) -> n = name) |> List.map fst

[<Fact>]
let ``a declaration has the colors of the F# editor`` () =
    let line = "let x = if count > 1 then 2.5 else 42"
    Assert.Equal<string list>([ "let"; "if"; "then"; "else" ], withColor "keyword" line)
    Assert.Equal<string list>([ "1"; "2.5"; "42" ], withColor "number" line)
    Assert.Equal<string list>([ "x"; "count" ], withColor "identifier" line)

[<Fact>]
let ``a string has the string color`` () =
    Assert.Equal("\"a b\"", withColor "string" "f \"a b\" 1" |> String.concat "")

[<Fact>]
let ``the code in an interpolated string has its own colors`` () =
    let line = "$\"n = {count + 1}\""
    Assert.Equal<string list>([ "count" ], withColor "identifier" line)
    Assert.Equal<string list>([ "1" ], withColor "number" line)

[<Fact>]
let ``a comment has the comment color`` () =
    Assert.Equal("// note", withColor "comment" "x // note" |> String.concat "")

[<Fact>]
let ``the text after a question mark is F# code, at its own columns`` () =
    Assert.Equal<string list>([ "xs"; "1" ], colors "  ? xs 1" |> List.map fst)

[<Theory>]
[<InlineData("")>]
[<InlineData("   ")>]
[<InlineData("?")>]
[<InlineData(">Debug.Start let")>]
[<InlineData("  >let x = 1")>]
let ``a blank line and a Visual Studio command have no colors`` (line: string) = Assert.Empty(colors line)

[<Theory>]
[<InlineData("\"not closed")>]
[<InlineData("(* not closed")>]
[<InlineData("$\"{x")>]
[<InlineData("``a b")>]
[<InlineData("'")>]
[<InlineData("#if X")>]
let ``text that is not complete gives colors in the line`` (line: string) =
    for struct (start, length, _) in InputColors.ofLine line do
        Assert.InRange(start, 0, line.Length - 1)
        Assert.InRange(start + length, 1, line.Length)
