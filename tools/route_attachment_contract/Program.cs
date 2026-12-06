using System.Reflection;

namespace SimsOnline.DedicatedServer.Tests;

// Run the same source-linked tests on the rig without shipping engine inputs or building the
// controller. No native type, installed game, saved world or private oracle is needed.
internal static partial class Program
{
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class TestAttribute(string name) : Attribute
    {
        public string Name { get; } = name;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static int Main()
    {
        var cases = typeof(Program).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Select(method => (Method: method, Test: method.GetCustomAttribute<TestAttribute>()))
            .Where(item => item.Test != null).OrderBy(item => item.Test.Name, StringComparer.Ordinal).ToArray();
        if (cases.Length == 0) throw new InvalidOperationException("No source-linked contract tests found.");
        var failed = 0;
        foreach (var item in cases)
        {
            try { item.Method.Invoke(null, null); Console.WriteLine("PASS " + item.Test.Name); }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine("FAIL " + item.Test.Name + ": " + (error.InnerException ?? error));
            }
        }
        Console.WriteLine($"{cases.Length - failed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }
}
