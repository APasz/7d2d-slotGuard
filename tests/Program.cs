using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Expected game directory and runtime Harmony directory.");
        string managed = Path.Combine(args[0], "7DaysToDie_Data", "Managed");
        string[] searchDirectories = { managed, args[1] };
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            var name = new AssemblyName(request.Name);
            string? path = searchDirectories.Select(directory => Path.Combine(directory, name.Name + ".dll")).FirstOrDefault(File.Exists);
            return path == null ? null : Assembly.LoadFrom(path);
        };
        try
        {
            InventoryChecks.Run();
            Console.WriteLine($"All checks passed against {args[0]}.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
