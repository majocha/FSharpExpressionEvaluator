# Immediate window colors

The VSIX assembly colors F# input in the Immediate window. Roslyn does not color C# there, so this
is more than C# has. The assembly is a `MefComponent` asset in `source.extension.vsixmanifest`.

| File | Contents |
|---|---|
| `InputColors.fs` | The colored parts of one line, from the private compiler's `FSharpSourceTokenizer`. No Visual Studio types, so the compiler tests link it (`InputColorsTests.fs`). |
| `ImmediateWindow.fs` | `CurrentFrame` (is the frame F#?), `ImmediateClassifier`, and `ImmediateColorsFromEditor` (theme colors). |

## How the window behaves

These facts come from VS 2026 (18.x). They are not documented.

- The content type is `Command`, and the view role is `COMMANDVIEW`. The Command Window has the
  same ones. A line that starts with `>` is a VS command and gets no colors.
- When a C# frame is current, Roslyn changes the content type to `CSharp`. In an F# frame, it is
  `Command` again. The F# lines have no colors while it is `CSharp`.
- Input and output are in one buffer. The debugger writes output only above the last line.
  Input (typed, or recalled with the Up key) goes on the last line.
- Edit tags do not identify input. The debugger's output, the Enter key and the Up key all have
  the tag `rtfDefault`.

## Rules to keep

- An edit that puts text on the last line in an F# frame makes an input line. The line keeps its
  colors when the frame changes later.
- Colors are lexical: keywords, strings, numbers, comments and operators. Each line is tokenized
  alone, so a string or a comment over more than one line has wrong colors.
- The window has its own Fonts and Colors category, with light-theme defaults for code. Without
  `ImmediateColorsFromEditor`, numbers are black on a dark background.
- Read the frame's language from DTE only after a debugger event, not for each character.
- When the F# EE is off (`Settings.enabled ()`), C# evaluates the input, so new lines get no colors.

## Verification

`FSHARP_EE_LOG_VERBOSE=1` logs each line with its colors and the time (`[IW]`). The first line takes
about 30 ms, and the next ones less than 1 ms. `eng/Test-Debugger.ps1` does not type in the window,
so it does not check the colors. Look at them in the Exp instance.
