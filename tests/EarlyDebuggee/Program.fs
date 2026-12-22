/// Stops before the runtime has loaded FSharp.Core. Nothing here may need FSharp.Core before the last
/// break: no F# lists, options, `printfn`, F# functions as values, or `=` on anything but primitives.
module EarlyDebuggee.Program

open System
open System.Diagnostics
open System.Threading

let early (x: int) (name: string) =
    let doubled = x * 2
    // Break 1: FSharp.Core is only referenced.
    Debugger.Break()
    doubled + name.Length

/// A function of its own: the JIT loads FSharp.Core when it compiles a method that uses a list.
let late first =
    let numbers = [ first; 1 ]
    // Break 2: FSharp.Core is loaded.
    Debugger.Break()
    numbers.Length

[<EntryPoint>]
let main _ =
    Console.WriteLine("PID {0}", Process.GetCurrentProcess().Id)

    while not Debugger.IsAttached do
        Thread.Sleep 100

    // A lambda as a delegate, called from .NET code: an ordinary callback from a C# library.
    let results = Array.ConvertAll([| 21 |], Converter(fun x -> early x "abc"))
    late results[0] |> ignore
    0
