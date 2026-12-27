// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

using IronPython.Benchmarks;

using Perfolizer.Horology;

// [CallerFilePath] is the absolute path of this source file, regardless of where the output is placed.
static string ProjectDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

if (args.Length == 1 && args[0] == "--check") {
    return SelfCheck.Run();
}

// Short iterations in several processes: with operations this small, the layout of code
// and memory differs more between processes than the time does between iterations.
Job job = Job.Default
    .WithLaunchCount(3)
    .WithWarmupCount(5)
    .WithIterationCount(8)
    .WithIterationTime(TimeInterval.FromMilliseconds(100));
#if NETFRAMEWORK
job = job.WithPlatform(Platform.X64); // or else objects larger than 2 GB might not be available
#endif

ManualConfig config = ManualConfig.Create(DefaultConfig.Instance)
    .AddDiagnoser(MemoryDiagnoser.Default)
    .AddColumn(StatisticColumn.Min)
    .AddExporter(JsonExporter.Brief)
    .WithArtifactsPath(Path.Combine(ProjectDirectory(), "artifacts"));

// A job given on the command line would be run in addition to the one in the configuration.
if (!args.Contains("--job")) config.AddJob(job);

Console.WriteLine($"// Design variant: {VariantAdapter.Name}");
SelfCheck.AnnounceVariant();
var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
