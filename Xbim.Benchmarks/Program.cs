using System;
using System.IO;
using System.Linq;
using BenchmarkDotNet.Running;

namespace Xbim.Benchmarks;

public static class Program
{
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("These benchmarks require Windows because ESENT is Windows-only.");
            return 1;
        }
        if (args.Length == 3 && args[0] == "prepare")
        {
            Dataset.Prepare(args[1], args[2]);
            return 0;
        }
        if (args.Length == 3 && args[0] == "resume")
        {
            Dataset.Resume(args[1], args[2]);
            return 0;
        }
        if (args.Length == 2 && args[0] == "verify")
        {
            Dataset.Load(args[1], true).Verify();
            return 0;
        }
        if (args.Length >= 2 && args[0] == "run")
        {
            var directory = Path.GetFullPath(args[1]);
            Dataset.Load(directory, true).Verify();
            Environment.SetEnvironmentVariable(Dataset.EnvironmentVariable, directory);
            var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args.Skip(2).ToArray());
            return summaries.Any(summary => summary.Reports.Any(report => !report.Success)) ? 1 : 0;
        }
        Console.Error.WriteLine("Usage: prepare|resume <source.ifc|source.ifczip> <dataset-directory> | verify <dataset-directory> | run <dataset-directory> [BenchmarkDotNet options]");
        return 1;
    }
}
