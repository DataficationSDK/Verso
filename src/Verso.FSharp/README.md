# Verso.FSharp

F# Interactive language kernel extension for [Verso](https://github.com/DataficationSDK/Verso) notebooks.

## Overview

Full F# scripting powered by FSharp.Compiler.Service. Latest F# language version, persistent state across cells, IntelliSense, diagnostics, hover info, and NuGet package references.

### Features

- **F# Interactive session** with configurable warning level, language version, and default opens
- **IntelliSense** with dot-completion, error diagnostics, and hover info (type signatures and documentation)
- **Semantic highlighting**: modules, types, functions, values and union cases colored by what the compiler resolves them to
- **NuGet references** via `#r "nuget: PackageName"` with dual-path resolution (FSI built-in or Verso fallback)
- **Script directives** (`#r`, `#load`, `#I`, `#nowarn`, and `#time`)
- **Bidirectional variable sharing** between F# and other kernels
- **Rich data formatting** for discriminated unions, records, options, results, maps, sets, tuples, and collections
- **Configurable settings** for warning level, language version, private binding visibility, and collection display limits
- **Polyglot Notebooks migration** with automatic conversion of `#!fsharp`/`#!f#`, `#!set`, and `#!share` patterns during `.ipynb` and `.dib` import
- **Cell debugging**: breakpoints, stepping into functions defined in other cells, the call stack, and the variables in scope

### Debugging

With debugging turned on in the notebook, an F# cell can stop at a breakpoint and be stepped through. The kernel prepares the cell by adding a check before each statement, keeping every line and column of the code where it was, and confirms that the prepared cell compiles with the same warnings and reads the same as the cell before running it. A cell it cannot prepare, including one that uses `#r`, `#load`, `#I`, `#i` or any other directive except `#nowarn`, says so in its output and runs as written. A call to a member that may take a lambda as a quotation or a LINQ expression tree, such as `AsQueryable().Where(...)`, gets no stops inside it, while the rest of the cell stops as usual. Generic values are not listed among a stop's variables. Stops happen in the cell's statements and in the bodies of functions, methods, multi-line lambdas, match arms, branches, loops, `try` blocks, and `task`, `async` and `seq` bodies. `inline` functions, quotations, constructors, properties, object expressions, one-line lambdas and other computation expressions run without stopping. With debugging off, cells run exactly as before. See the [debugging guide](https://github.com/DataficationSDK/Verso/blob/main/docs/guides/debugging-cells.md#f-cells) for the details.

## Installation

```shell
dotnet add package Verso.FSharp
```

This package depends on [Verso.Abstractions](https://www.nuget.org/packages/Verso.Abstractions) and `FSharp.Compiler.Service`.

## Quick Start

```fsharp
#r "nuget: Newtonsoft.Json"
open Newtonsoft.Json

let data = {| Name = "Verso"; Version = 1 |}
JsonConvert.SerializeObject(data, Formatting.Indented)
```
