# Debugging Cells

Verso can stop a running cell at a line you choose, show you what its variables hold at that moment, and let you walk through it one line at a time. It works in C#, F# and Python cells, in VS Code and in `verso serve`, and needs nothing installed beyond Verso itself.

![A C# cell stopped at a breakpoint, with the Debug panel showing the call stack and the variables in scope](debugging-cells.png)

## Turning debugging on

Open the **Debug** panel from the panel toggles at the right of the toolbar and press **Turn on debugging**. Cells whose language can be debugged gain a margin beside their line numbers, and the toggle keeps a dot for as long as debugging is on, whether or not the panel is open.

Debugging is a mode of the notebook rather than of one run. Leave it on and every cell you run stops at its breakpoints; turn it off and cells run exactly as they did before. Nothing about it is written into the notebook file.

## Setting a breakpoint

Click in the margin beside a line number. A red dot marks the line, and the cell will stop just before that line runs. Click the dot again to remove it. With the cursor on a line, **F9** does the same from the keyboard.

A breakpoint belongs to its code, not to a line number. Type a new line above one and it moves down with the statement it was set on, and undoing an edit puts the breakpoints back where they were before it. The same goes while debugging is off: the breakpoints are hidden rather than forgotten, and they follow your edits until you turn debugging back on. When the whole of a cell's text is replaced at once, as when you paste over all of it, nothing says where each statement went, so its breakpoints stay on the same line numbers.

The Debug panel lists every breakpoint in the notebook, in the order the cells appear. Click one to go to its cell, or remove it from there.

A breakpoint on a line that holds no statement of its own, such as a blank line, a comment, or a lone brace, stops at the next statement after it.

## When a cell stops

Run the cell as usual. When it reaches a breakpoint, the line is highlighted, the Debug panel opens, and the cell waits. The panel shows:

- **Where it stopped**, as a cell number and a line.
- **Call stack**: the chain of calls that led there, innermost first. Code that sits outside any function is listed as its cell. Click an entry to go to its cell, where the line it is waiting on is marked in grey.
- **Variables**: the names in scope and their values at that moment. A value is shown as it stands before the highlighted line runs. In Python, clicking an outer entry in the call stack shows that call's variables instead.

From there, the buttons at the top of the panel decide what happens next:

| Button | What it does |
|---|---|
| **Continue** | Runs on to the next breakpoint, or to the end of the cell. |
| **Step over** | Runs the highlighted line, including anything it calls, and stops at the next one. |
| **Step into** | Goes into the function the highlighted line calls and stops at its first line. |
| **Step out** | Runs to the end of the current function and stops back in its caller. |
| **Stop** | Ends the cell where it is, the same as the cell's own stop button. |

You can set and remove breakpoints while a cell is stopped, and they take effect in the same run. Turning debugging off while a cell is stopped lets the cell run on to its end.

## Stepping across cells

A function defined in one cell and called from another can be stepped into: the highlight moves to the cell that defines it, and the call stack shows both. A breakpoint set inside that function stops any cell that calls it.

In Python this works whenever the defining cell has been run. In C# and F#, the defining cell has to have been run while debugging was on, because that is when a cell in those languages is prepared for stopping. If you turn debugging on partway through a session, run the cells that define what you want to step into once more.

Code that lives outside the notebook, such as a library or a NuGet or pip package, is never stepped into. A step into a line that calls only library code behaves like a step over.

## What to expect

- **Speed.** With debugging off, nothing changes. With it on, a C# or F# cell does a small check before each statement, and Python 3.12 or newer costs nothing measurable away from a breakpoint. On Python 3.8 to 3.11 every line of cell code is reported to the debugger, so a tight loop written in a cell runs noticeably slower while debugging is on. Library code runs at full speed everywhere.
- **Variables.** In C#, the list holds the variables that are definitely assigned at the stopped line, including those earlier cells declared. Inside a function declared in a cell, it holds that function's own parameters and locals. A lambda or local function also lists those of the function around it, apart from any `ref`, `out` or `in` parameter and any `ref` local, which C# does not let it read. C# reports variables for the call the cell is stopped in only, so an outer entry in the call stack shows where it is waiting but not what it holds. In Python, every call in the stack has its variables, and the cell's own namespace is listed without the modules, functions, and classes it holds, so that the values you are working with are not buried.
- **Values.** A row of the Variables list shows the first lines of its value. Rest the pointer on a row to see the whole value, along with the whole of a type too long for its column, or use the arrow beside a long value to open it in place, where it can be selected and copied. An opened value stays open while you step.
- **What a value holds.** A collection is shown as its size and its first 20 items, and a value longer than 1,000 characters is cut there. A sequence that would have to be run to be shown, such as a LINQ query, is named rather than enumerated, so looking at it cannot change what the cell does next. For the same reason a C# collection type that the cell or a package defines is shown by its size alone, since reading its items would run its code.
- **Output.** Whatever the cell has printed so far is in its output each time it stops.
- **One at a time.** One cell is stopped at a time, and a stopped cell counts as a running one. Other cells cannot be run until it finishes or is stopped, and in VS Code anything else that waits its turn behind a running cell, saving the notebook included, waits behind a stopped one too.
- **A C# cell that cannot be stopped.** A few C# constructs cannot be prepared for stopping. Such a cell says so in its output and runs normally.
- **F# cells.** See [F# cells](#f-cells) below for what an F# cell can stop in and what it runs past.
- **Runs from a dashboard tile.** A cell run from a dashboard tile's Run button, or by an extension through the notebook's own operations, runs to its end without stopping, even with breakpoints set and debugging on. Run it from the notebook to stop in it. A function such a run defines can still be stopped in when a cell you run from the notebook calls it.
- **Restarting the kernel** ends the cells running on it first, whether one is stopped at a breakpoint or still running, then restarts. Breakpoints and the debugging mode survive the restart.

## F# cells

An F# cell is prepared for stopping the way a C# cell is: when you run it with debugging on, each statement is given a check first. Before the cell runs, Verso confirms that the prepared cell compiles with exactly the warnings of the cell you wrote and reads the same, construct for construct, at the same lines. A cell that fails that check runs exactly as you wrote it.

F# can also turn code into data: a quotation, or a lambda handed to a query provider as an expression tree. A check written into such code would become part of that data, so the checks are kept out of it, and they are written in a form F# refuses to compile inside it. Should one land there all the same, the prepared cell does not compile, nothing of it has run, and the cell runs as you wrote it with a line in its output saying it could not be prepared.

**Where an F# cell can stop:**

- the cell's own statements and declarations of values, and its last line
- the body of a function, a method of a type the cell declares, and a lambda whose body starts a line of its own
- a body written on the same line as its `=`, such as `let square x = x * x`, which stops once each time the function is called
- each arm of a `match` or `function`, each branch of an `if`, `elif` or `else`, and the bodies of loops and of `try`, `with` and `finally`
- the bodies of `task`, `backgroundTask`, `async` and `seq` written on lines of their own, and list or array comprehensions that start with a loop

A value F# makes generic, such as `let empty =` followed by `[]` on the next line, stops before its `let` but not inside its right-hand side: a check there would stop F# making the value generic, and a later cell that used it at another type would no longer compile.

**What an F# cell runs past without stopping:**

| What | What you see |
|---|---|
| A cell with `#r`, `#load`, `#I` or `#i` | A line in its output saying it cannot be prepared yet. It runs normally, and a function from another debugged cell can still stop it. |
| Code inside a script brought in with `#load` | It is never stepped into; a step into it acts as a step over, as for library code. |
| `inline` functions, quotations, `[<ReflectedDefinition>]` and `[<Literal>]` values | No stops inside them. A step into one passes over it. |
| Constructors, properties, class `let` and `do` bindings, interface implementations, and object expressions | No stops inside them. A breakpoint there stops at the next statement below, as on a blank line. |
| A lambda or a computation expression written on one line, and an arm or branch whose body shares its line with more code | No stop of its own; a step passes over it. |
| `query` and other computation expressions from libraries or your own builders | No stops inside their bodies. |
| A cell using `;;`, `#if`, line directives of its own, or any directive other than `#nowarn` (such as `#time`) | A line in its output saying it could not be prepared. It runs normally. |
| A call to a method, constructor or indexer that may take a lambda as a quotation or a LINQ expression tree rather than as code, such as `AsQueryable().Where(fun x -> ...)`: any member with a parameter typed as an F# quotation, a LINQ expression, or a type parameter, and a named argument or `<-` that sets a property or field of such a type | No stops anywhere inside the call. The statement holding it still stops, and so does the rest of the cell. |
| A cell that cannot be prepared for some other reason | A line in its output saying so. It runs normally. |
| A cell whose variables cannot be read at a stop | A line in its output saying so. It still stops, with the Variables list empty. |

**Variables.** At a stop you see the parameters and the values declared so far in the function you are in, the names bound by the pattern of a `match` arm or a loop, the self identifier of a method (other than a struct's), and the values from earlier cells that the declaration around the stop uses. A name shadowed by a later binding shows the one the code would read. Some names are left out because F# does not allow them to be read there: spans, and a `let mutable` or a `byref` declared outside the lambda, `async` or `seq` body you are stopped in. Others are left out by choice: functions, generic values (such as `let empty = []`, or a value declared with type parameters, which would run again if read), values marked obsolete, which would add a warning to the cell, and a function's own `byref` values. F# does let a function read those, but one can refer to nothing, and reading it to show it would then fail in the middle of your code. A value declared by a `let rec` group is not shown inside the group's own bodies, where it may not be ready yet, and a name that an `open` later in the cell gives another meaning is left out where it means something else. Types are shown as F# writes them, such as `int list` or `'T`, and `None` and `()` are shown as such.

A stop shows at most 96 variables, those declared nearest the stop first. In a cell with a great many statements each stop shows fewer, so that preparing and running the cell stays quick.

A value is shown by calling its `ToString` (or, for a .NET collection, by reading its `Count`), so a value whose `ToString` does something does it at every stop it is shown at. What an F# list, array, map, set, record, union or tuple holds is shown without running anything of its items: an item that would need its own `ToString` is shown by its type name.

**The call stack** shows the functions that led to the stop, each at its own line, in the cells that were run with debugging on. A function that calls itself is listed once for each call. The stack shows at most 100 calls, the innermost first. Two other things are missing from it: a call F# made as a tail call, whose caller is no longer on the stack, and anything before an `await` in a `task` or `async` body, because the code after the await is carried on by a different thread with nothing of the cell beneath it.

**Stepping.** Step over runs the rest of the current line, including anything it calls, and stops at the next line of the same function or of its caller once it returns. If a line calls two functions, step over from the last line of the first goes back to the caller, past the second. Step over from a `do!` or `let!` in a `task` or `async` body stops at the next line of that body once the awaited work is done. A recursive call is run to its end.

**Other things to know about F#:**

- A function compiled while debugging was on keeps its checks until its cell is run again. With debugging off they cost almost nothing, but a very small function that F# would otherwise fold into its callers is no longer folded, so a tight loop calling one runs a little slower.
- A runtime error in a debugged cell can show a few more lines in its stack trace than an ordinary run does, for the same reason: functions that are no longer folded into their callers show up as frames of their own.
- F# names the classes it makes for closures, object expressions and the temporaries of a pattern such as `let a, b = ...` after the line they start on. A debugged cell's lines are laid out differently, so those generated names (seen in a value's default `ToString`, in a stack trace, or as a `patternInput@` variable) carry different numbers than in an ordinary run. They already change from one run of a cell to the next.
- After a cell's code has run, F# Interactive shows each value the cell bound. A breakpoint in a `ToString` the cell defines does not stop while that happens; it stops when the cell's own code calls it.
- F# Interactive does not notice the Stop button while a cell's code is running, so an ordinary F# cell in an endless loop runs on. With debugging on, a prepared cell checks at every line it reaches, so Stop ends it there, and a cell that catches the error that ends it is ended at its next line. Three things can still run on: a loop with no line of its own to check, such as one written on a single line; code on a thread the cell started, which Stop leaves alone; and the rest of a `task` or `async` body that has waited at a `let!` or `do!`, or is waiting at one when you press Stop, because a different thread carries it on from there. A cell that is itself waiting for such a body, with `.Wait()` or `Async.RunSynchronously`, keeps running until the body ends.

## Other languages

A cell can be debugged when its kernel is able to pause itself. C#, F# and Python are the ones that ship with Verso. A kernel from an extension gains the margin, the panel, and stepping by implementing one interface; see [IDebuggableKernel](../extensions/extension-interfaces.md#idebuggablekernel).

## See also

- [Language Kernels](language-kernels.md)
- [Comparing Notebooks](comparing-notebooks.md)
