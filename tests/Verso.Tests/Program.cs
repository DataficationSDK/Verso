using Verso.Tests.Debugging;

namespace Verso.Tests;

/// <summary>
/// What runs when this assembly is started as a program rather than loaded by the test runner.
/// A test does that when the thing it checks would take the test run down with it on failure.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Run these tests with dotnet test.");
            return 1;
        }

        await StoppedThreadTests.RunScenarioAsync(args);
        return 0;
    }
}
