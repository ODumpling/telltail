using BenchmarkDotNet.Running;

// dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*' [--job short]
var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

// A benchmark that throws only shows as NA, and a filter matching nothing (or a bad job) runs nothing; fail so CI
// notices. Informational commands legitimately run nothing.
var informational = args.Any(a => a is "--list" or "--help" or "-h" or "--info" or "--version");
return !informational && (!summaries.Any() || summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)))
    ? 1
    : 0;
