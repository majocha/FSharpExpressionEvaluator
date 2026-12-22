/// The colors of an F# input line of the Immediate window. This module has no Visual Studio types, so
/// that the unit tests can use it.
module internal FSharp.ExpressionEvaluator.InputColors

open System
open FSharp.Compiler.Tokenization

/// The editor's classification type of a token, as in the F# editor. None for text without a color.
let private classification kind =
    match kind with
    | FSharpTokenColorKind.Keyword -> Some "keyword"
    | FSharpTokenColorKind.PreprocessorKeyword -> Some "preprocessor keyword"
    | FSharpTokenColorKind.Comment -> Some "comment"
    | FSharpTokenColorKind.String -> Some "string"
    | FSharpTokenColorKind.Number -> Some "number"
    | FSharpTokenColorKind.Operator -> Some "operator"
    | FSharpTokenColorKind.Punctuation -> Some "punctuation"
    | FSharpTokenColorKind.Identifier
    | FSharpTokenColorKind.UpperIdentifier -> Some "identifier"
    | _ -> None

/// All classification types that `ofLine` can give.
let classifications =
    [ for kind in Enum.GetValues typeof<FSharpTokenColorKind> |> Seq.cast<FSharpTokenColorKind> do
          yield! Option.toList (classification kind) ]
    |> List.distinct

let private tokenizer = lazy FSharpSourceTokenizer([], Some "immediate.fsx", None)

/// The start, the length and the classification type of each colored part of `line`.
///
/// A line that starts with `>` is a Visual Studio command (the Command Window has the same content
/// type), so it has no colors. A `?` at the start means "print": the expression comes after it.
let ofLine (line: string) =
    let start = line.Length - line.TrimStart().Length

    if start = line.Length || line[start] = '>' then
        []
    else
        // A space in place of the `?` keeps the columns.
        let text =
            if line[start] = '?' then
                String(' ', start + 1) + line.Substring(start + 1)
            else
                line

        let tokens = tokenizer.Value.CreateLineTokenizer text

        FSharpTokenizerLexState.Initial
        |> List.unfold (fun state ->
            match tokens.ScanToken state with
            | Some token, next -> Some(token, next)
            | None, _ -> None)
        |> List.choose (fun token ->
            classification token.ColorClass
            |> Option.map (fun name -> struct (token.LeftColumn, token.RightColumn - token.LeftColumn + 1, name)))
