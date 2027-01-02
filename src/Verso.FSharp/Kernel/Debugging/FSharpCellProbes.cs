using System.Collections.Concurrent;
using System.ComponentModel;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// The calls an F# cell makes while it runs with debugging on. The kernel writes them into the
/// cell's code before running it: one ahead of each statement, asking whether the cell should stop
/// there, and one at the start of each function body, numbering the call.
/// </summary>
/// <remarks>
/// <para>
/// Public only because code compiled by F# Interactive has to reach it. Nothing here is meant to be
/// called by hand, and none of it is a stable interface.
/// </para>
/// <para>
/// Every check the cell makes is guarded by <see cref="Armed"/>, which is true only while a
/// debugged run is in progress. A function compiled for debugging keeps its checks until its cell
/// is run again, and with nothing being debugged each one costs a single read.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FSharpCellProbes
{
    private static readonly object RegisterLock = new();

    // Indexed by the handle written into a cell's code. A handle is never reused, because code
    // compiled against it can outlive the kernel that compiled it. Slots are only ever filled and
    // the array only ever replaced by a longer copy, so a running cell reads it without a lock.
    private static FSharpDebugUnit[] _units = new FSharpDebugUnit[64];
    private static int _count;

    // How many debugged runs are in progress, across every F# kernel in the process.
    private static int _armed;

    // Every call into a function compiled for debugging takes the next number. A callee is always
    // entered after its caller, so its number is always the larger, and nothing has to happen when
    // a function returns. That is what lets a tail call stay a tail call.
    private static long _nextFrame;

    // Two kernels can each be waiting on a token of their own at the same moment.
    private static readonly ConcurrentDictionary<string, bool> Acknowledged = new();

    /// <summary>
    /// Whether any debugged run is in progress. The cell asks this before anything else, so code
    /// compiled for debugging costs one read when nothing is being debugged.
    /// </summary>
    public static bool Armed => Volatile.Read(ref _armed) != 0;

    /// <summary>
    /// Numbers a call to a function compiled for debugging.
    /// </summary>
    public static long Enter() => Interlocked.Increment(ref _nextFrame);

    /// <summary>
    /// Whether the cell should stop before a statement.
    /// </summary>
    /// <param name="unit">The handle of the compiled cell the statement belongs to.</param>
    /// <param name="probe">The statement's index in that cell.</param>
    /// <param name="frame">The number of the call the statement runs in, or 0 for code outside any function.</param>
    public static bool Hit(int unit, int probe, long frame)
        => Volatile.Read(ref _units)[unit].Hit(probe, frame);

    /// <summary>
    /// Stops the cell before a statement until the user lets it carry on.
    /// </summary>
    /// <param name="unit">The handle of the compiled cell the statement belongs to.</param>
    /// <param name="probe">The statement's index in that cell.</param>
    /// <param name="frame">The number of the call the statement runs in, or 0 for code outside any function.</param>
    /// <param name="values">The values of the variables in scope, in the order the cell's description lists them.</param>
    public static void Pause(int unit, int probe, long frame, object[] values)
    {
        var target = Volatile.Read(ref _units)[unit];
        target.Controller.Pause(target, probe, frame, values);
    }

    /// <summary>
    /// Called once by F# Interactive when the kernel first references this assembly, so the kernel
    /// can tell whether the code F# Interactive compiles reaches this copy of the class. A host
    /// that loads the kernel in a context of its own can leave F# Interactive with a second copy,
    /// whose checks would never reach this kernel.
    /// </summary>
    public static void Acknowledge(string token) => Acknowledged[token] = true;

    internal static bool WasAcknowledged(string token) => Acknowledged.TryRemove(token, out _);

    internal static long NextFrame() => Interlocked.Increment(ref _nextFrame);

    /// <summary>The number given to the call entered most recently.</summary>
    internal static long LastFrame => Interlocked.Read(ref _nextFrame);

    internal static void Arm() => Interlocked.Increment(ref _armed);

    internal static void Disarm() => Interlocked.Decrement(ref _armed);

    internal static int Register(FSharpDebugUnit unit)
    {
        lock (RegisterLock)
        {
            var units = _units;
            if (_count == units.Length)
            {
                var grown = new FSharpDebugUnit[units.Length * 2];
                Array.Copy(units, grown, units.Length);
                units = grown;
            }

            units[_count] = unit;

            // Published after the slot is filled, so code that learns the handle finds the unit.
            Volatile.Write(ref _units, units);
            return _count++;
        }
    }
}
